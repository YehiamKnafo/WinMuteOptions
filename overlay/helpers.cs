using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
internal static class Helper
{
    private static readonly SemaphoreSlim PipeWriteLock = new(1, 1);
    private static StreamWriter? _activeWriter;

    internal static Bitmap CreateFluentGlyphBitmap(
        string glyph,
        int size,
        Color color,
        float fontScale = 0.65f,
        Color? backgroundFill = null,
        Color? borderColor = null,
        float cornerRadius = 6f)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        // UpdateLayeredWindow treats alpha == 0 pixels as click-through (HTTRANSPARENT);
        // alpha = 1 keeps the full icon bounds hit-testable while remaining visually transparent.
        g.Clear(Color.FromArgb(1, 255, 255, 255));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        if (backgroundFill.HasValue)
        {
            using GraphicsPath path = CreateRoundedRectPath(
                new RectangleF(0.5f, 0.5f, size - 1f, size - 1f),
                cornerRadius);
            using var bgBrush = new SolidBrush(backgroundFill.Value);
            g.FillPath(bgBrush, path);

            if (borderColor.HasValue)
            {
                using var borderPen = new Pen(borderColor.Value, 1f);
                g.DrawPath(borderPen, path);
            }
        }

        float fontSize = Math.Max(10f, size * fontScale);
        using var font = new Font("Segoe Fluent Icons", fontSize, GraphicsUnit.Pixel);

        SizeF textSize = g.MeasureString(glyph, font, new SizeF(size, size), StringFormat.GenericTypographic);
        float x = (size - textSize.Width) / 2f;
        float y = (size - textSize.Height) / 2f;

        using var brush = new SolidBrush(color);
        g.DrawString(glyph, font, brush, x, y, StringFormat.GenericTypographic);

        return bitmap;
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF bounds, float radius)
    {
        float diameter = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
    internal static void PremultiplyAlpha(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        BitmapData bmpData = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int totalBytes = Math.Abs(bmpData.Stride) * bitmap.Height;
            byte[] pixels = new byte[totalBytes];
            Marshal.Copy(bmpData.Scan0, pixels, 0, totalBytes);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte a = pixels[i + 3];
                pixels[i]     = (byte)(pixels[i]     * a / 255);
                pixels[i + 1] = (byte)(pixels[i + 1] * a / 255);
                pixels[i + 2] = (byte)(pixels[i + 2] * a / 255);
            }
            Marshal.Copy(pixels, 0, bmpData.Scan0, pixels.Length);
        }
        finally
        {
            bitmap.UnlockBits(bmpData);
        }
    }

    public static async Task ListenForMuteUpdatesAsync(OverlayWindow overlay, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var client = new NamedPipeClientStream(
                    ".",
                    "LockScreenMuteIpc",
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                await client.ConnectAsync(token);
                using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(
                    client,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    leaveOpen: true)
                {
                    AutoFlush = true
                };

                await PipeWriteLock.WaitAsync(token);
                try
                {
                    _activeWriter = writer;
                    await writer.WriteLineAsync("GET_LOCK_CLICK_TOGGLE".AsMemory(), token);
                }
                finally
                {
                    PipeWriteLock.Release();
                }

                try
                {
                    while (!token.IsCancellationRequested && client.IsConnected)
                    {
                        string? line = await reader.ReadLineAsync(token);
                        if (line is null)
                            break;

                        string trimmed = line.Trim();
                        if (string.Equals(trimmed, "MUTED", StringComparison.OrdinalIgnoreCase))
                            overlay.SetMuted(true);
                        else if (string.Equals(trimmed, "UNMUTED", StringComparison.OrdinalIgnoreCase))
                            overlay.SetMuted(false);
                        else if (string.Equals(trimmed, "LOCK_CLICK_TOGGLE:TRUE", StringComparison.OrdinalIgnoreCase))
                            overlay.SetClickToToggleEnabled(true);
                        else if (string.Equals(trimmed, "LOCK_CLICK_TOGGLE:FALSE", StringComparison.OrdinalIgnoreCase))
                            overlay.SetClickToToggleEnabled(false);
                    }
                }
                finally
                {
                    await PipeWriteLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        if (ReferenceEquals(_activeWriter, writer))
                            _activeWriter = null;
                    }
                    finally
                    {
                        PipeWriteLock.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(100, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
    public static async Task SendToggleMuteAsync(CancellationToken token = default)
    {
        try
        {
            await PipeWriteLock.WaitAsync(token);
            try
            {
                if (_activeWriter is not null)
                {
                    await _activeWriter.WriteLineAsync("TOGGLE_MUTE".AsMemory(), token);
                    return;
                }
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                _activeWriter = null;
            }
            finally
            {
                PipeWriteLock.Release();
            }

            await using var client = new NamedPipeClientStream(
                ".",
                "LockScreenMuteIpc",
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(500, token);
            await using var writer = new StreamWriter(
                client,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync("TOGGLE_MUTE".AsMemory(), token);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during shutdown
        }
        catch
        {
            // Ignore transient pipe errors if service is busy or restarting
        }
    }
}