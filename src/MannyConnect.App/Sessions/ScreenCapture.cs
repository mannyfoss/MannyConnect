using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace MannyConnect.App.Sessions;

/// <summary>
/// Screenshots of a tab's content. Tabs that MannyConnect draws itself (terminal, VNC) are rendered directly;
/// tabs that show another program's window (RDP, web pages) are copied from the screen area they cover.
/// </summary>
internal static class ScreenCapture
{
    public static Bitmap? Render(Control control)
    {
        var scale = TopLevel.GetTopLevel(control)?.RenderScaling ?? 1.0;
        var size = new PixelSize(Math.Max(1, (int)(control.Bounds.Width * scale)), Math.Max(1, (int)(control.Bounds.Height * scale)));
        var bitmap = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        bitmap.Render(control);
        return bitmap;
    }

    public static async Task<Bitmap?> FromScreenAsync(Control control)
    {
        var top = TopLevel.GetTopLevel(control);
        if (top is null || control.Bounds.Width < 1 || control.Bounds.Height < 1) return null;
        var scale = top.RenderScaling;
        var origin = control.PointToScreen(new Point(0, 0));
        var w = (int)(control.Bounds.Width * scale);
        var h = (int)(control.Bounds.Height * scale);

#if WINDOWS
        using var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(origin.X, origin.Y, 0, 0, new System.Drawing.Size(w, h));
        var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        await Task.CompletedTask;
        return new Bitmap(ms);
#else
        if (OperatingSystem.IsLinux())
        {
            var pixels = X11.CaptureScreen(origin.X, origin.Y, w, h, out var stride);
            if (pixels is null) return null;
            var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96 * scale, 96 * scale), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using (var fb = wb.Lock())
                for (var y = 0; y < h; y++)
                    System.Runtime.InteropServices.Marshal.Copy(pixels, y * stride, fb.Address + y * fb.RowBytes, Math.Min(stride, fb.RowBytes));
            return wb;
        }
        if (OperatingSystem.IsMacOS())
        {
            // macOS's own screenshot tool, in points. The first time, macOS asks to allow Screen Recording.
            var file = Path.Combine(Path.GetTempPath(), $"mannyconnect-shot-{Guid.NewGuid():N}.png");
            try
            {
                var psi = new ProcessStartInfo("/usr/sbin/screencapture")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("-x");
                psi.ArgumentList.Add($"-R{origin.X / scale:0},{origin.Y / scale:0},{w / scale:0},{h / scale:0}");
                psi.ArgumentList.Add(file);
                using var p = Process.Start(psi);
                if (p is null) return null;
                await p.WaitForExitAsync();
                if (!File.Exists(file)) return null;
                await using var stream = File.OpenRead(file);
                return new Bitmap(stream);
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { }
            }
        }
        return null;
#endif
    }
}
