using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using UIA = System.Windows.Automation;

// The overlay is a display-only process managed by LockScreenMuteService.
// The service spawns it when the screen locks and pushes live mute updates over IPC.

Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
Application.EnableVisualStyles();
Application.SetCompatibleTextRenderingDefault(false);

bool isMuted = args.Contains("--muted", StringComparer.OrdinalIgnoreCase);
bool isClickToToggleEnabled = !args.Contains("--non-clickable", StringComparer.OrdinalIgnoreCase);

using var overlay = new OverlayWindow(isMuted, isClickToToggleEnabled);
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
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int GWL_EXSTYLE = -20;

    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;

    private const int BaseIconSizeDip = 40;
    private const float BaseCornerRadiusDip = 6f;
    private const int BaseGapDip = 6;

    private Rectangle _screenBounds;
    private uint _currentDpi;
    private int _size;
    private Point _lockCurtainLocation;
    private Point _windowsHelloLocation;
    private readonly System.Windows.Forms.Timer _screenTimer;
    private IntPtr _lastForegroundHwnd = new(-1);
    private uint _lastForegroundPid;
    private string? _lastForegroundProcessName;
    private Point? _uiaAnchorLocation;
    private int _uiaProbeRunning;
    private long _lastUiaProbeTick;

    private GlyphBitmaps _mutedBitmaps;
    private GlyphBitmaps _unmutedBitmaps;
    private bool _isMuted;
    private bool _clickToToggleEnabled;
    private bool _isHovered;
    private bool _isPressed;
    private int _desiredMuted;
    private int _desiredClickToToggle;
    private int _updateQueued;
    private Rectangle _iconBounds;

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (!_clickToToggleEnabled)
            return;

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

        if (!_clickToToggleEnabled || e.Button != MouseButtons.Left || !_iconBounds.Contains(e.Location))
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

        if (!_clickToToggleEnabled || e.Button != MouseButtons.Left)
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
        _clickToToggleEnabled = Volatile.Read(ref _desiredClickToToggle) == 1;
        UpdateClickThroughStyle();
    }

    public void SetMuted(bool isMuted)
    {
        Volatile.Write(ref _desiredMuted, isMuted ? 1 : 0);

        if (IsDisposed || !IsHandleCreated)
            return;

        ScheduleApply();
    }

    public void SetClickToToggleEnabled(bool enabled)
    {
        Volatile.Write(ref _desiredClickToToggle, enabled ? 1 : 0);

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
            BeginInvoke(ApplyPendingState);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _updateQueued, 0);
        }
    }

    private void ApplyPendingState()
    {
        Interlocked.Exchange(ref _updateQueued, 0);
        if (IsDisposed || !IsHandleCreated)
            return;

        bool needsRender = false;
        bool targetMuted = Volatile.Read(ref _desiredMuted) == 1;
        if (_isMuted != targetMuted)
        {
            _isMuted = targetMuted;
            needsRender = true;
        }

        bool targetClickToToggle = Volatile.Read(ref _desiredClickToToggle) == 1;
        if (_clickToToggleEnabled != targetClickToToggle)
        {
            _clickToToggleEnabled = targetClickToToggle;
            if (!_clickToToggleEnabled)
            {
                if (_isHovered || _isPressed)
                {
                    _isHovered = false;
                    _isPressed = false;
                    needsRender = true;
                }
                if (Capture)
                {
                    Capture = false;
                }
            }
            UpdateClickThroughStyle();
        }

        if (needsRender)
        {
            RenderIcon();
        }

        // Re-check in case another IPC update arrived right before _updateQueued was cleared
        if ((Volatile.Read(ref _desiredMuted) == 1) != _isMuted ||
            (Volatile.Read(ref _desiredClickToToggle) == 1) != _clickToToggleEnabled)
        {
            ScheduleApply();
        }
    }

    private void UpdateClickThroughStyle()
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        nint exStyle = NativeMethods.GetWindowLongPtr(Handle, GWL_EXSTYLE);
        nint newStyle = _clickToToggleEnabled
            ? exStyle & ~WS_EX_TRANSPARENT
            : exStyle | WS_EX_TRANSPARENT;

        if (newStyle != exStyle)
        {
            NativeMethods.SetWindowLongPtr(Handle, GWL_EXSTYLE, newStyle);
            NativeMethods.SetWindowPos(
                Handle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER |
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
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
    public OverlayWindow(bool initialMuted, bool initialClickToToggleEnabled)
    {
        _screenBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        _currentDpi = NativeMethods.GetMonitorDpi(IntPtr.Zero);
        _size = ScaleDip(BaseIconSizeDip, _currentDpi);
        _iconBounds = new Rectangle(0, 0, _size, _size);
        _isMuted = initialMuted;
        _desiredMuted = initialMuted ? 1 : 0;
        _clickToToggleEnabled = initialClickToToggleEnabled;
        _desiredClickToToggle = initialClickToToggleEnabled ? 1 : 0;

        float cornerRadius = ScaleDip(BaseCornerRadiusDip, _currentDpi);
        _mutedBitmaps = CreateGlyphBitmaps("\uE74F", _size, cornerRadius);
        _unmutedBitmaps = CreateGlyphBitmaps("\uE767", _size, cornerRadius);
        (_lockCurtainLocation, _windowsHelloLocation) = ComputeFallbackLocations(_screenBounds, _size, _currentDpi);

        _screenTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _screenTimer.Tick += (_, _) => UpdateScreenPosition();

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = _lockCurtainLocation;
        Size = new Size(_size, _size);
    }

    private static int ScaleDip(int dip, uint dpi) =>
        Math.Max(1, (int)Math.Round(dip * (dpi / 96.0)));

    private static float ScaleDip(float dip, uint dpi) =>
        Math.Max(1f, dip * (dpi / 96f));

    private static (Point lockCurtain, Point windowsHello) ComputeFallbackLocations(Rectangle bounds, int iconSize, uint dpi)
    {
        Point lockCurtain = CalculateBottomLeftFallback(bounds, iconSize, dpi, leftOffsetDip: 80, bottomMarginDip: 8);
        Point windowsHello = CalculateBottomLeftFallback(bounds, iconSize, dpi, leftOffsetDip: 220, bottomMarginDip: 21);
        return (lockCurtain, windowsHello);
    }

    private static Point CalculateBottomLeftFallback(Rectangle bounds, int iconSize, uint dpi, int leftOffsetDip, int bottomMarginDip)
    {
        int x = Math.Clamp(bounds.Left + ScaleDip(leftOffsetDip, dpi), bounds.Left, bounds.Right - iconSize);
        int y = Math.Clamp(bounds.Bottom - iconSize - ScaleDip(bottomMarginDip, dpi), bounds.Top, bounds.Bottom - iconSize);
        return new Point(x, y);
    }

    private static GlyphBitmaps CreateGlyphBitmaps(string glyph, int size, float cornerRadius)
    {
        Color hoverBg = Color.FromArgb(22, 255, 255, 255);
        Color pressedBg = Color.FromArgb(14, 255, 255, 255);

        // Bitmap.GetHbitmap(Color.FromArgb(0)) already premultiplies Format32bppArgb pixels;
        // do not call PremultiplyAlpha beforehand or semi-transparent pixels get premultiplied twice and turn dark.
        Bitmap normal = Helper.CreateFluentGlyphBitmap(glyph, size, Color.White, fontScale: 0.52f);
        Bitmap hover = Helper.CreateFluentGlyphBitmap(glyph, size, Color.White, fontScale: 0.52f, hoverBg, cornerRadius: cornerRadius);
        Bitmap pressed = Helper.CreateFluentGlyphBitmap(glyph, size, Color.White, fontScale: 0.52f, pressedBg, cornerRadius: cornerRadius);

        return new GlyphBitmaps(normal, hover, pressed);
    }

    private bool EnsureMetricsForTarget(IntPtr hwnd)
    {
        Rectangle targetBounds = hwnd != IntPtr.Zero
            ? Screen.FromHandle(hwnd).Bounds
            : (Screen.PrimaryScreen?.Bounds ?? _screenBounds);
        uint targetDpi = NativeMethods.GetMonitorDpi(hwnd != IntPtr.Zero ? hwnd : Handle);

        if (targetBounds == _screenBounds && targetDpi == _currentDpi)
            return false;

        _screenBounds = targetBounds;
        _uiaAnchorLocation = null;
        _lastUiaProbeTick = 0;

        if (targetDpi != _currentDpi)
        {
            _currentDpi = targetDpi;
            _size = ScaleDip(BaseIconSizeDip, targetDpi);
            _iconBounds = new Rectangle(0, 0, _size, _size);
            Size = new Size(_size, _size);

            float cornerRadius = ScaleDip(BaseCornerRadiusDip, targetDpi);
            GlyphBitmaps oldMuted = _mutedBitmaps;
            GlyphBitmaps oldUnmuted = _unmutedBitmaps;
            _mutedBitmaps = CreateGlyphBitmaps("\uE74F", _size, cornerRadius);
            _unmutedBitmaps = CreateGlyphBitmaps("\uE767", _size, cornerRadius);
            oldMuted.Dispose();
            oldUnmuted.Dispose();
        }

        (_lockCurtainLocation, _windowsHelloLocation) = ComputeFallbackLocations(_screenBounds, _size, _currentDpi);
        return true;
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
        bool metricsChanged = EnsureMetricsForTarget(hwnd);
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

        if (forceRender || moved || metricsChanged)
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
        uint dpi = _currentDpi;
        int iconSize = _size;
        double gap = ScaleDip(BaseGapDip, dpi);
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
                    gap,
                    isLockApp,
                    lockCurtainFallback,
                    windowsHelloFallback);
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() => ApplyUiaProbeResult(hwnd, screenBounds, dpi, anchorLocation));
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

    private void ApplyUiaProbeResult(IntPtr probedHwnd, Rectangle probedBounds, uint probedDpi, Point? anchorLocation)
    {
        if (IsDisposed || !IsHandleCreated || probedHwnd != _lastForegroundHwnd ||
            probedBounds != _screenBounds || probedDpi != _currentDpi)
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
        double gap,
        bool isLockApp,
        Point lockCurtainFallback,
        Point windowsHelloFallback)
    {
        UIA.AutomationElement root = UIA.AutomationElement.FromHandle(hwnd);
        if (root is null)
            return null;

        var walker = UIA.TreeWalker.ControlViewWalker;
        var queue = new Queue<(UIA.AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));

        var helloButtons = new List<AnchorRect>();
        var curtainButtons = new List<AnchorRect>();
        bool hasCurtainMarker = false;
        bool hasHelloMarker = false;
        int visited = 0;

        while (queue.Count > 0 && visited < 150)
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
                        bool hasValidRect = !rect.IsEmpty
                            && double.IsFinite(rect.Left) && double.IsFinite(rect.Top)
                            && double.IsFinite(rect.Width) && double.IsFinite(rect.Height)
                            && rect.Width > 0 && rect.Height > 0
                            && rect.Right > screenBounds.Left && rect.Left < screenBounds.Right
                            && rect.Bottom > screenBounds.Top && rect.Top < screenBounds.Bottom;
                        if (hasValidRect)
                        {
                            var anchorRect = new AnchorRect(rect.Left, rect.Top, rect.Width, rect.Height);

                            if (autoId is "InputIndicatorButton" or "NetworkStatusButton" or "AccessibilityButton" or "PowerOptionsButton")
                            {
                                helloButtons.Add(anchorRect);
                            }
                            else if (autoId is "NetworkStatusIcon" or "NetworkIcon")
                            {
                                curtainButtons.Add(anchorRect);
                            }
                        }
                    }
                }
                catch
                {
                    // Element may disappear mid-walk
                }
            }

            if (depth >= 8)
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
            anchorLocation = PlaceNextToRow(curtainButtons, screenBounds, iconSize, gap)
                          ?? PlaceNextToRow(helloButtons, screenBounds, iconSize, gap)
                          ?? lockCurtainFallback;
        }
        else if (helloButtons.Count > 0)
        {
            anchorLocation = PlaceNextToRow(helloButtons, screenBounds, iconSize, gap) ?? windowsHelloFallback;
        }
        else if (hasHelloMarker)
        {
            anchorLocation = windowsHelloFallback;
        }
        else if (curtainButtons.Count > 0)
        {
            anchorLocation = PlaceNextToRow(curtainButtons, screenBounds, iconSize, gap) ?? lockCurtainFallback;
        }
        else if (hasCurtainMarker)
        {
            anchorLocation = lockCurtainFallback;
        }

        return anchorLocation;
    }

    private static Point? PlaceNextToRow(List<AnchorRect> anchors, Rectangle screenBounds, int iconSize, double gap)
    {
        if (anchors.Count == 0)
            return null;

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
            if (!_clickToToggleEnabled)
            {
                cp.ExStyle |= WS_EX_TRANSPARENT;
            }
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void RenderIcon()
    {
        if (!IsHandleCreated || IsDisposed) return;
        GlyphBitmaps activeSet = _isMuted ? _mutedBitmaps : _unmutedBitmaps;
        Bitmap activeBitmap = activeSet.Select(_clickToToggleEnabled && _isHovered, _clickToToggleEnabled && _isPressed);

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

    internal const uint SWP_NOSIZE = 0x0001;
    internal const uint SWP_NOMOVE = 0x0002;
    internal const uint SWP_NOZORDER = 0x0004;
    internal const uint SWP_NOACTIVATE = 0x0010;
    internal const uint SWP_FRAMECHANGED = 0x0020;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    internal static partial nint GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    internal static partial int GetWindowLong32(IntPtr hWnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    internal static partial nint SetWindowLongPtr64(IntPtr hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    internal static partial int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    internal static nint GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    internal static nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, (int)dwNewLong);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const int MDT_EFFECTIVE_DPI = 0;

    [LibraryImport("user32.dll")]
    internal static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [LibraryImport("user32.dll")]
    internal static partial IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForSystem();

    [LibraryImport("shcore.dll")]
    internal static partial int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    internal static uint GetMonitorDpi(IntPtr hwnd)
    {
        IntPtr monitor = hwnd != IntPtr.Zero
            ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTOPRIMARY)
            : MonitorFromPoint(new POINT { x = 0, y = 0 }, MONITOR_DEFAULTTOPRIMARY);

        if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
        {
            return dpiX;
        }

        uint sysDpi = GetDpiForSystem();
        return sysDpi > 0 ? sysDpi : 96;
    }
}
