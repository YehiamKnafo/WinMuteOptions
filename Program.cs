using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using UIA = System.Windows.Automation;

// The overlay is a display-only process managed by LockScreenMuteService.
// The service spawns it when the screen locks and pushes live mute updates over IPC.

Application.EnableVisualStyles();
Application.SetCompatibleTextRenderingDefault(false);

int iconSize = 40;
Rectangle screenBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

static Point CalculatePosition(Rectangle bounds, int iconSize, int offsetX, int offsetY)
{
    int posX = bounds.Left + ((bounds.Width - iconSize) / 2) - offsetX;
    int posY = bounds.Top + (int)((bounds.Height * 0.48) + offsetY);
    return new Point(posX, posY);
}

// Time & Widgets curtain (LockApp) vs. Windows Hello / credential screen (LogonUI)
Point lockCurtainLocation = CalculatePosition(screenBounds, iconSize, offsetX: 860, offsetY: 514);
Point windowsHelloLocation = CalculatePosition(screenBounds, iconSize, offsetX: 720, offsetY: 501);

bool isMuted = args.Contains("--muted", StringComparer.OrdinalIgnoreCase);

static GlyphBitmaps CreateGlyphBitmaps(string glyph, int size)
{
    Color hoverBg = Color.FromArgb(22, 255, 255, 255);
    Color pressedBg = Color.FromArgb(14, 255, 255, 255);

    // Bitmap.GetHbitmap(Color.FromArgb(0)) already premultiplies Format32bppArgb pixels;
    // do not call PremultiplyAlpha beforehand or semi-transparent pixels get premultiplied twice and turn dark.
    Bitmap normal = Helper.CreateFluentGlyphBitmap(glyph, size, Color.White, fontScale: 0.52f);
    Bitmap hover = Helper.CreateFluentGlyphBitmap(glyph, size, Color.White, fontScale: 0.52f, hoverBg, cornerRadius: 6f);
    Bitmap pressed = Helper.CreateFluentGlyphBitmap(glyph, size, Color.White, fontScale: 0.52f, pressedBg, cornerRadius: 6f);

    return new GlyphBitmaps(normal, hover, pressed);
}

using var mutedBitmaps = CreateGlyphBitmaps("\uE74F", iconSize);
using var unmutedBitmaps = CreateGlyphBitmaps("\uE767", iconSize);

using var overlay = new OverlayWindow(iconSize, screenBounds, lockCurtainLocation, windowsHelloLocation, isMuted, mutedBitmaps, unmutedBitmaps);
using var cts = new CancellationTokenSource();
overlay.FormClosed += (_, _) => cts.Cancel();
overlay.Load += (_, _) =>
{
    overlay.SyncInitialMuteState();
    overlay.StartScreenTracking();
    _ = Task.Run(() => Helper.ListenForMuteUpdatesAsync(overlay, cts.Token), cts.Token);
};

Application.Run(overlay);





internal sealed class GlyphBitmaps(Bitmap normal, Bitmap hover, Bitmap pressed) : IDisposable
{
    public Bitmap Normal { get; } = normal;
    public Bitmap Hover { get; } = hover;
    public Bitmap Pressed { get; } = pressed;

    public Bitmap Select(bool isHovered, bool isPressed) =>
        isPressed ? Pressed : (isHovered ? Hover : Normal);

    public void Dispose()
    {
        Normal.Dispose();
        Hover.Dispose();
        Pressed.Dispose();
    }
}

internal sealed class OverlayWindow : Form
{
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;

    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;

    private readonly Rectangle _screenBounds;
    private readonly Point _lockCurtainLocation;
    private readonly Point _windowsHelloLocation;
    private readonly System.Windows.Forms.Timer _screenTimer;
    private IntPtr _lastForegroundHwnd = new(-1);
    private uint _lastForegroundPid;
    private string? _lastForegroundProcessName;
    private Point? _uiaAnchorLocation;
    private int _uiaProbeRunning;
    private long _lastUiaProbeTick;

    private readonly int _size;

    private readonly GlyphBitmaps _mutedBitmaps;
    private readonly GlyphBitmaps _unmutedBitmaps;
    private bool _isMuted;
    private bool _isHovered;
    private bool _isPressed;
    private int _desiredMuted;
    private int _updateQueued;
    private Rectangle _iconBounds;

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (!_isHovered)
        {
            _isHovered = true;
            RenderIcon();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_isHovered || _isPressed)
        {
            _isHovered = false;
            _isPressed = false;
            RenderIcon();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (e.Button != MouseButtons.Left || !_iconBounds.Contains(e.Location))
        {
            return;
        }

        if (!_isPressed)
        {
            _isPressed = true;
            RenderIcon();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        bool wasPressed = _isPressed;
        if (_isPressed)
        {
            _isPressed = false;
            RenderIcon();
        }

        if (wasPressed && _iconBounds.Contains(e.Location))
        {
            _ = Helper.SendToggleMuteAsync();
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && _isPressed)
        {
            _isPressed = false;
            RenderIcon();
        }
    }
    public void SyncInitialMuteState()
    {
        _isMuted = Volatile.Read(ref _desiredMuted) == 1;
    }

    public void SetMuted(bool isMuted)
    {
        Volatile.Write(ref _desiredMuted, isMuted ? 1 : 0);

        if (IsDisposed || !IsHandleCreated)
            return;

        ScheduleApply();
    }

    private void ScheduleApply()
    {
        if (Interlocked.CompareExchange(ref _updateQueued, 1, 0) != 0)
            return;

        try
        {
            BeginInvoke(ApplyPendingMuteState);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _updateQueued, 0);
        }
    }

    private void ApplyPendingMuteState()
    {
        Interlocked.Exchange(ref _updateQueued, 0);
        if (IsDisposed || !IsHandleCreated)
            return;

        bool targetMuted = Volatile.Read(ref _desiredMuted) == 1;
        if (_isMuted != targetMuted)
        {
            _isMuted = targetMuted;
            RenderIcon();
        }

        // Re-check in case another IPC update arrived right before _updateQueued was cleared
        if ((Volatile.Read(ref _desiredMuted) == 1) != _isMuted)
        {
            ScheduleApply();
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _screenTimer.Dispose();
            _mutedBitmaps.Dispose();
            _unmutedBitmaps.Dispose();
        }

        base.Dispose(disposing);
    }
    public OverlayWindow(int size, Rectangle screenBounds, Point lockCurtainLocation, Point windowsHelloLocation, bool initialMuted, GlyphBitmaps mutedBitmaps, GlyphBitmaps unmutedBitmaps)
    {
        _size = size;
        _screenBounds = screenBounds;
        _iconBounds = new Rectangle(0,0,size,size);
        _isMuted = initialMuted;
        _desiredMuted = initialMuted ? 1 : 0;
        _mutedBitmaps = mutedBitmaps;
        _unmutedBitmaps = unmutedBitmaps;
        _lockCurtainLocation = lockCurtainLocation;
        _windowsHelloLocation = windowsHelloLocation;

        _screenTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _screenTimer.Tick += (_, _) => UpdateScreenPosition();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = lockCurtainLocation;
        Size = new Size(size, size);
    }

    public void StartScreenTracking()
    {
        UpdateScreenPosition(forceRender: true);
        _screenTimer.Start();
    }

    private void UpdateScreenPosition(bool forceRender = false)
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        string? foregroundProcess = GetForegroundProcessName(out IntPtr hwnd);
        Point? targetLocation = null;

        if (string.Equals(foregroundProcess, "LockApp", StringComparison.OrdinalIgnoreCase))
        {
            ScheduleUiaProbe(hwnd, isLockApp: true);
            targetLocation = _uiaAnchorLocation ?? _lockCurtainLocation;
        }
        else if (string.Equals(foregroundProcess, "LogonUI", StringComparison.OrdinalIgnoreCase))
        {
            ScheduleUiaProbe(hwnd, isLockApp: false);
            targetLocation = _uiaAnchorLocation;
        }

        bool moved = false;
        if (targetLocation.HasValue && targetLocation.Value != Location)
        {
            Location = targetLocation.Value;
            moved = true;
        }

        if (forceRender || moved)
        {
            RenderIcon();
        }
    }

    private string? GetForegroundProcessName(out IntPtr hwnd)
    {
        hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            if (_lastForegroundHwnd != IntPtr.Zero)
            {
                _lastForegroundHwnd = IntPtr.Zero;
                _lastForegroundPid = 0;
                _lastForegroundProcessName = null;
           
                _uiaAnchorLocation = null;
                _lastUiaProbeTick = 0;
            }
            return null;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
            return null;

        if (hwnd == _lastForegroundHwnd && pid == _lastForegroundPid)
            return _lastForegroundProcessName;

        string? procName = null;
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
        }
        catch
        {
            // Process may have exited between GetWindowThreadProcessId and GetProcessById
        }
        _lastForegroundHwnd = hwnd;
        _lastForegroundPid = pid;
        _lastForegroundProcessName = procName;
        _uiaAnchorLocation = null;
        _lastUiaProbeTick = 0;

        return procName;
    }

    private void ScheduleUiaProbe(IntPtr hwnd, bool isLockApp)
    {
        long now = Environment.TickCount64;
        if (now - _lastUiaProbeTick < 100)
            return;

        if (Interlocked.CompareExchange(ref _uiaProbeRunning, 1, 0) != 0)
            return;

        _lastUiaProbeTick = now;
        Rectangle screenBounds = _screenBounds;
        int iconSize = _size;
        Point lockCurtainFallback = _lockCurtainLocation;
        Point windowsHelloFallback = _windowsHelloLocation;

        _ = Task.Run(() =>
        {
            try
            {
                Point? anchorLocation = InspectUiTree(
                    hwnd,
                    screenBounds,
                    iconSize,
                    isLockApp,
                    lockCurtainFallback,
                    windowsHelloFallback);
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() => ApplyUiaProbeResult(hwnd, anchorLocation));
                }
            }
            catch
            {
                // Ignore transient UIA exceptions during desktop/window teardown
            }
            finally
            {
                Interlocked.Exchange(ref _uiaProbeRunning, 0);
            }
        });
    }

    private void ApplyUiaProbeResult(IntPtr probedHwnd, Point? anchorLocation)
    {
        if (IsDisposed || !IsHandleCreated || probedHwnd != _lastForegroundHwnd)
            return;

 

        if (anchorLocation.HasValue)
        {
            _uiaAnchorLocation = anchorLocation;
            if (Location != anchorLocation.Value)
            {
                Location = anchorLocation.Value;
                RenderIcon();
            }
        }
    }

    private static Point? InspectUiTree(
        IntPtr hwnd,
        Rectangle screenBounds,
        int iconSize,
        bool isLockApp,
        Point lockCurtainFallback,
        Point windowsHelloFallback)
    {
        UIA.AutomationElement root = UIA.AutomationElement.FromHandle(hwnd);
        if (root is null)
            return null;

        System.Windows.Rect rootRect;
        try
        {
            rootRect = root.Current.BoundingRectangle;
        }
        catch
        {
            rootRect = new System.Windows.Rect(screenBounds.Left, screenBounds.Top, screenBounds.Width, screenBounds.Height);
        }

        double scaleX = !rootRect.IsEmpty && rootRect.Width > 0 ? screenBounds.Width / rootRect.Width : 1.0;
        double scaleY = !rootRect.IsEmpty && rootRect.Height > 0 ? screenBounds.Height / rootRect.Height : 1.0;
        double originX = !rootRect.IsEmpty ? rootRect.Left : screenBounds.Left;
        double originY = !rootRect.IsEmpty ? rootRect.Top : screenBounds.Top;

        var walker = UIA.TreeWalker.ControlViewWalker;
        var queue = new Queue<(UIA.AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));

        var helloButtons = new List<AnchorRect>();
        var curtainButtons = new List<AnchorRect>();
        bool hasCurtainMarker = false;
        bool hasHelloMarker = false;
        int visited = 0;

        while (queue.Count > 0 && visited < 80)
        {
            (UIA.AutomationElement current, int depth) = queue.Dequeue();
            visited++;

            if (depth > 0)
            {
                try
                {
                    var info = current.Current;
                    if (!info.IsOffscreen)
                    {
                        string autoId = info.AutomationId ?? "";
                        bool isEdit = info.ControlType == UIA.ControlType.Edit;

                        if (isEdit || info.IsPassword ||
                            autoId is "InputIndicatorButton" or "NetworkStatusButton" or "AccessibilityButton" or "PowerOptionsButton" or "SignInOptionsLink")
                        {
                            hasHelloMarker = true;
                        }

                        if (autoId is "ClockTimeText" or "DayofWeekText" or "NetworkStatusIcon")
                        {
                            hasCurtainMarker = true;
                        }

                        System.Windows.Rect rect = info.BoundingRectangle;
                        bool hasValidRect = !rect.IsEmpty && rect.Width > 0 && rect.Height > 0;
                        if (hasValidRect)
                        {
                            var mapped = new AnchorRect(
                                screenBounds.Left + (rect.Left - originX) * scaleX,
                                screenBounds.Top + (rect.Top - originY) * scaleY,
                                rect.Width * scaleX,
                                rect.Height * scaleY);

                            if (autoId is "InputIndicatorButton" or "NetworkStatusButton" or "AccessibilityButton" or "PowerOptionsButton")
                            {
                                helloButtons.Add(mapped);
                            }
                            else if (autoId is "NetworkStatusIcon" or "NetworkIcon")
                            {
                                curtainButtons.Add(mapped);
                            }
                        }

                 
                    }
                }
                catch
                {
                    // Element may disappear mid-walk
                }
            }

            if (depth >= 7)
                continue;

            try
            {
                UIA.AutomationElement? child = walker.GetFirstChild(current);
                while (child is not null)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            }
            catch
            {
                // Tree may mutate mid-walk
            }
        }

        Point? anchorLocation = null;
        if (isLockApp)
        {
            anchorLocation = PlaceNextToRow(curtainButtons, screenBounds, iconSize)
                          ?? PlaceNextToRow(helloButtons, screenBounds, iconSize)
                          ?? lockCurtainFallback;
        }
        else if (helloButtons.Count > 0)
        {
            anchorLocation = PlaceNextToRow(helloButtons, screenBounds, iconSize) ?? windowsHelloFallback;
        }
        else if (hasHelloMarker)
        {
            anchorLocation = windowsHelloFallback;
        }
        else if (curtainButtons.Count > 0)
        {
            anchorLocation = PlaceNextToRow(curtainButtons, screenBounds, iconSize) ?? lockCurtainFallback;
        }
        else if (hasCurtainMarker)
        {
            anchorLocation = lockCurtainFallback;
        }

        return anchorLocation;
    }

    private static Point? PlaceNextToRow(List<AnchorRect> anchors, Rectangle screenBounds, int iconSize)
    {
        if (anchors.Count == 0)
            return null;

        const double gap = 6.0;
        double screenMidX = screenBounds.Left + screenBounds.Width / 2.0;

        double avgCenterX = anchors.Average(a => a.Left + a.Width / 2.0);
        bool isLeftCluster = avgCenterX < screenMidX;

        AnchorRect edgeAnchor = isLeftCluster
            ? anchors.OrderByDescending(a => a.Right).First()
            : anchors.OrderBy(a => a.Left).First();

        int rawX = isLeftCluster
            ? (int)Math.Round(edgeAnchor.Right + gap)
            : (int)Math.Round(edgeAnchor.Left - gap - iconSize);
        int rawY = (int)Math.Round(edgeAnchor.Top + (edgeAnchor.Height - iconSize) / 2.0);

        int x = Math.Clamp(rawX, screenBounds.Left, screenBounds.Right - iconSize);
        int y = Math.Clamp(rawY, screenBounds.Top, screenBounds.Bottom - iconSize);
        return new Point(x, y);
    }

    private readonly record struct AnchorRect(double Left, double Top, double Width, double Height)
    {
        public double Right => Left + Width;
    }




    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void RenderIcon()
    {
        if (!IsHandleCreated || IsDisposed) return;
        GlyphBitmaps activeSet = _isMuted ? _mutedBitmaps : _unmutedBitmaps;
        Bitmap activeBitmap = activeSet.Select(_isHovered, _isPressed);

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = activeBitmap.GetHbitmap(Color.FromArgb(0));
        IntPtr oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);

        try
        {
            var size = new NativeMethods.SIZE { cx = _size, cy = _size };
            var ptSrc = new NativeMethods.POINT { x = 0, y = 0 };
            var ptDst = new NativeMethods.POINT { x = Location.X, y = Location.Y };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            NativeMethods.UpdateLayeredWindow(
                Handle,
                screenDc,
                ref ptDst,
                ref size,
                memDc,
                ref ptSrc,
                0,
                ref blend,
                ULW_ALPHA);
        }
        finally
        {
            NativeMethods.SelectObject(memDc, oldBitmap);
            NativeMethods.DeleteObject(hBitmap);
            NativeMethods.DeleteDC(memDc);
            int released = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            if (released == 0)
            {
                // Optional: log or handle failed DC release
            }
        }
    }
}

internal static partial class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [LibraryImport("user32.dll")]
    internal static partial IntPtr GetDC(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    internal static partial int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    internal static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteDC(IntPtr hdc);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    internal static partial IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteObject(IntPtr hObject);

    [LibraryImport("user32.dll")]
    internal static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    internal static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);


}
