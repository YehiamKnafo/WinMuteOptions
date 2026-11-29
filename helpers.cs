using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
internal static class Helper
{
    internal static Bitmap CreateFluentGlyphBitmap(
        string glyph,
        int size,
        Color color,
        float fontScale = 0.65f)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Transparent);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        float fontSize = Math.Max(10f, size * fontScale);
        using var font = new Font("Segoe Fluent Icons", fontSize, GraphicsUnit.Pixel);

        SizeF textSize = g.MeasureString(glyph, font, new SizeF(size, size), StringFormat.GenericTypographic);
        float x = (size - textSize.Width) / 2f;
        float y = (size - textSize.Height) / 2f;

        using var brush = new SolidBrush(color);
        g.DrawString(glyph, font, brush, x, y, StringFormat.GenericTypographic);

        return bitmap;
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
                    PipeDirection.In,
                    PipeOptions.Asynchronous);

                await client.ConnectAsync(token);
                using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);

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
}