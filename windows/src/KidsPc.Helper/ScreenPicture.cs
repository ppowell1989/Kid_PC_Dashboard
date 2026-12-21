using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace KidsPc.Helper;

/// <summary>"KidsPcHelper.exe screen": one JPEG of every monitor, written to standard output. The service has no screen of
/// its own, so <see cref="Troubleshooter"/> starts this in the kid's session, as him. A game in true full screen may come out black.</summary>
public static class ScreenPicture
{
    private const int MaxWidth = 1920;

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    public static int Run()
    {
        try
        {
            SetProcessDpiAwarenessContext(-4);   // per monitor v2: real pixels, not Windows' scaled ones
            int x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);   // all monitors together
            using var full = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(full)) g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
            var scale = Math.Min(1.0, (double)MaxWidth / w);
            using var small = new Bitmap(Math.Max(1, (int)(w * scale)), Math.Max(1, (int)(h * scale)), PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(full, 0, 0, small.Width, small.Height);
            }
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
            using var ms = new MemoryStream();
            small.Save(ms, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), quality);
            using var stdout = Console.OpenStandardOutput();
            ms.WriteTo(stdout);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Write($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
