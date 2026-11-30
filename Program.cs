using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// The overlay is a display-only process managed by LockScreenMuteService.
// The service spawns it when the screen locks and pushes live mute updates over IPC.

Application.EnableVisualStyles();
Application.SetCompatibleTextRenderingDefault(false);

int iconSize = 40;
//**for winlogon**
// int offsetY = 501;
// int offsetX = 720;
//     *end*
// **for default**
// int offsetY = 514;
// int offsetX = 860;
//     *end*
bool isWinlogon = args.Length > 1 &&
string.Equals(args[1], "winlogon", StringComparison.OrdinalIgnoreCase);

int offsetX;
int offsetY;

if (isWinlogon)
{
    offsetY = 501;
    offsetX = 720;
}
else
{
    offsetY = 514;
    offsetX = 860;
}
// int offsetY = 514;
// int offsetX = 860;
Rectangle screenBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
int posX = screenBounds.Left + ((screenBounds.Width - iconSize) / 2) - offsetX;
int posY = screenBounds.Top + (int)((screenBounds.Height * 0.48) + offsetY);
bool isMuted = args.Contains("--muted", StringComparer.OrdinalIgnoreCase);

Bitmap mutedBitmap = Helper.CreateFluentGlyphBitmap(
    glyph: "\uE74F",
    size: iconSize,
    color: Color.White,
    fontScale: 0.52f);
Helper.PremultiplyAlpha(mutedBitmap);

Bitmap unmutedBitmap = Helper.CreateFluentGlyphBitmap(
    glyph: "\uE767",
    size: iconSize,
    color: Color.White,
    fontScale: 0.52f);
Helper.PremultiplyAlpha(unmutedBitmap);

using var overlay = new OverlayWindow(iconSize, posX, posY, isMuted, mutedBitmap, unmutedBitmap);
using var cts = new CancellationTokenSource();
overlay.FormClosed += (_, _) => cts.Cancel();
overlay.Load += (_, _) =>
{
    overlay.SyncInitialMuteState();
    overlay.RenderIcon();
    _ = Task.Run(() => Helper.ListenForMuteUpdatesAsync(overlay, cts.Token), cts.Token);
};

Application.Run(overlay);





internal sealed class OverlayWindow : Form
{
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;

    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;

    private readonly int _size;

    private readonly Bitmap? _mutedBitmap;
    private readonly Bitmap? _unmutedBitmap;
    private bool _isMuted;
    private int _desiredMuted;
    private int _updateQueued;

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
            _mutedBitmap?.Dispose();
            _unmutedBitmap?.Dispose();
        }

        base.Dispose(disposing);
    }
    public OverlayWindow(int size, int x, int y,bool initialMuted, Bitmap? mutedBitmap, Bitmap? unmutedBitmap)
    {
        _size = size;
        _isMuted = initialMuted;
        _desiredMuted = initialMuted ? 1 : 0;
        _mutedBitmap = mutedBitmap;
        _unmutedBitmap = unmutedBitmap;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(x, y);
        Size = new Size(size, size);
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
        Bitmap? activeBitmap = _isMuted ? _mutedBitmap : _unmutedBitmap;
        if (!IsHandleCreated || IsDisposed || activeBitmap == null) return;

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
}
