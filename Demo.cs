using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

/// <summary>Künstliche Testbilder für den Selbsttest.</summary>
static class Demo
{
    public static void WriteJpeg(string path, int seed, DateTime taken, ushort orientation = 1, int w = 900, int h = 600)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var meta = new BitmapMetadata("jpg");
        meta.SetQuery("/app1/ifd/{ushort=274}", orientation);
        meta.SetQuery("/app1/ifd/{ushort=272}", "Testkamera");
        meta.SetQuery("/app1/ifd/exif/{ushort=36867}", $"{taken:yyyy:MM:dd HH:mm:ss}");
        var enc = new JpegBitmapEncoder { QualityLevel = 90 };
        enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(Paint(seed, w, h), PixelFormats.Bgr24, null, 0), null, meta, null));
        using var f = File.Create(path);
        enc.Save(f);
    }

    public static BitmapSource Paint(int seed, double w, double h)
    {
        var rnd = new Random(seed * 97 + 5);
        (string Top, string Low, string Land)[] moods =
        [
            ("#2F7FD0", "#CFE8F7", "#3F7D3A"), ("#2B3A6B", "#F59A4A", "#2D2A3A"),
            ("#5AA6DC", "#F3EBD2", "#A8763F"), ("#6B8FA8", "#E3E9EC", "#4C6B57"),
        ];
        var m = moods[(seed / 7 + seed) % 4];
        static Color C(string s) => (Color)ColorConverter.ConvertFromString(s);

        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(C(m.Top), C(m.Low), 90), null, new Rect(0, 0, w, h));
            dc.DrawEllipse(Brushes.LightYellow, null, new Point(w * (0.15 + rnd.NextDouble() * 0.7), h * (0.15 + rnd.NextDouble() * 0.25)), 34, 34);
            for (int layer = 0; layer < 4; layer++)
            {
                double y = h * (0.45 + layer * 0.12), phase = rnd.NextDouble() * 6, amp = h * (0.11 - layer * 0.018);
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(new Point(0, h), true, true);
                    for (double x = 0; x <= w + 6; x += 6)
                        c.LineTo(new Point(x, y - amp * Math.Sin(x / w * (4 + layer * 2) + phase) - amp * 0.35 * Math.Sin(x / 37 + phase * 3)), true, false);
                    c.LineTo(new Point(w + 6, h), true, false);
                }
                var land = C(m.Land) * (float)(1.45 - layer * 0.28);
                land.A = 255;
                dc.DrawGeometry(new SolidColorBrush(land), null, g);
            }
        }
        var bmp = new RenderTargetBitmap((int)w, (int)h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }
}
