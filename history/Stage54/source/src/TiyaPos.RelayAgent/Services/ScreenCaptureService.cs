using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TiyaPos.RelayAgent.Services;

/// <summary>Captures a bounded JPEG preview of the primary Windows display.</summary>
internal static class ScreenCaptureService
{
    public static (byte[] Jpeg, int Width, int Height) CapturePrimary(int maxWidth = 1280, int maxHeight = 720)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Screen capture is available only on Windows.");
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
            ?? throw new InvalidOperationException("Primary display is unavailable.");
        if (bounds.Width <= 0 || bounds.Height <= 0 || (long)bounds.Width * bounds.Height > 40_000_000)
            throw new InvalidOperationException("Primary display dimensions are invalid or exceed the safe capture limit.");
        var scale = Math.Min(1d, Math.Min((double)maxWidth / bounds.Width, (double)maxHeight / bounds.Height));
        var width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        using var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var sourceGraphics = Graphics.FromImage(source))
            sourceGraphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CompositingQuality = CompositingQuality.HighSpeed;
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.SmoothingMode = SmoothingMode.HighSpeed;
            graphics.DrawImage(source, new Rectangle(0, 0, width, height));
        }
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Jpeg);
        if (output.Length > 1_500_000) throw new InvalidOperationException("Captured preview exceeds the 1.5 MB frame limit.");
        return (output.ToArray(), width, height);
    }
}
