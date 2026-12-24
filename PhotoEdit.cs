using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

/// <summary>
/// Einstellungen von "Optimieren". Alle Orte sind Anteile von 0 bis 1, deshalb liefern
/// kleine Vorschau und volle Auflösung dasselbe Ergebnis.
/// </summary>
public class PhotoEdit
{
    public double Brightness, Contrast, Saturation, Angle;
    /// <summary>Ausschnitt innerhalb des begradigten Bildes.</summary>
    public Rect Crop = new(0, 0, 1, 1);
    /// <summary>Rote Augen: Mitte und Radius bezogen auf das Ausgangsbild (Radius als Anteil der Breite).</summary>
    public List<(Point Center, double Radius)> RedEyes = [];

    public bool IsEmpty => Brightness == 0 && Contrast == 0 && Saturation == 0 && Angle == 0 && Crop == new Rect(0, 0, 1, 1) && RedEyes.Count == 0;

    // Größtes Rechteck im gleichen Seitenverhältnis, das nach dem Drehen keine leeren Ecken hat.
    static double Fit(double w, double h, double rad)
    {
        double c = Math.Cos(rad), s = Math.Abs(Math.Sin(rad));
        return Math.Min(w / (w * c + h * s), h / (w * s + h * c));
    }

    /// <summary>Rechnet einen Punkt im Ergebnis zurück auf das Ausgangsbild (Pixel).</summary>
    Point ToSource(double u, double v, double w, double h)
    {
        double rad = Angle * Math.PI / 180, k = Fit(w, h, rad);
        double x = (Crop.X + u * Crop.Width - 0.5) * w * k, y = (Crop.Y + v * Crop.Height - 0.5) * h * k;
        double c = Math.Cos(rad), s = Math.Sin(rad);
        return new(x * c + y * s + w / 2, -x * s + y * c + h / 2);
    }

    public void AddRedEye(Point shown, double radius, double aspect)
    {
        var p = ToSource(shown.X, shown.Y, aspect, 1);
        RedEyes.Add((new(p.X / aspect, p.Y), radius * Crop.Width * Fit(aspect, 1, Angle * Math.PI / 180)));
    }

    public void AddCrop(Rect r) => Crop = new(Crop.X + r.X * Crop.Width, Crop.Y + r.Y * Crop.Height, r.Width * Crop.Width, r.Height * Crop.Height);

    public BitmapSource Apply(BitmapSource src)
    {
        var img = RedEyes.Count > 0 ? FixRedEyes(src) : src;
        if (Brightness != 0 || Contrast != 0 || Saturation != 0) img = Effects.Adjust(img, Brightness, Contrast, Saturation);
        if (Angle != 0 || Crop != new Rect(0, 0, 1, 1)) img = Resample(img);
        return img;
    }

    BitmapSource FixRedEyes(BitmapSource src)
    {
        var (d, stride) = Effects.Read(src);
        int w = src.PixelWidth, h = src.PixelHeight;
        foreach (var (center, radius) in RedEyes)
        {
            double cx = center.X * w, cy = center.Y * h, r = Math.Max(2, radius * w);
            for (int y = Math.Max(0, (int)(cy - r)); y <= Math.Min(h - 1, (int)(cy + r)); y++)
                for (int x = Math.Max(0, (int)(cx - r)); x <= Math.Min(w - 1, (int)(cx + r)); x++)
                {
                    if ((x - cx) * (x - cx) + (y - cy) * (y - cy) > r * r) continue;
                    int i = y * stride + x * 4;
                    double gb = (d[i] + d[i + 1]) / 2.0;
                    if (d[i + 2] > 60 && d[i + 2] > gb * 1.5) d[i + 2] = (byte)gb; // nur deutlich rote Pixel
                }
        }
        return Effects.Write(src.PixelWidth, src.PixelHeight, d, stride);
    }

    BitmapSource Resample(BitmapSource src)
    {
        var (d, stride) = Effects.Read(src);
        int w = src.PixelWidth, h = src.PixelHeight;
        double k = Fit(w, h, Angle * Math.PI / 180);
        int ow = Math.Max(1, (int)Math.Round(w * k * Crop.Width)), oh = Math.Max(1, (int)Math.Round(h * k * Crop.Height)), os = ow * 4;
        var o = new byte[os * oh];
        Parallel.For(0, oh, y =>
        {
            for (int x = 0; x < ow; x++)
            {
                var p = ToSource((x + 0.5) / ow, (y + 0.5) / oh, w, h);
                double fx = Math.Clamp(p.X - 0.5, 0, w - 1), fy = Math.Clamp(p.Y - 0.5, 0, h - 1);
                int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
                double ax = fx - x0, ay = fy - y0;
                int a = y0 * stride + x0 * 4, b = y0 * stride + x1 * 4, c = y1 * stride + x0 * 4, e = y1 * stride + x1 * 4, t = y * os + x * 4;
                for (int ch = 0; ch < 4; ch++)
                    o[t + ch] = (byte)((d[a + ch] * (1 - ax) + d[b + ch] * ax) * (1 - ay) + (d[c + ch] * (1 - ax) + d[e + ch] * ax) * ay + 0.5);
            }
        });
        return Effects.Write(ow, oh, o, os);
    }

    /// <summary>Bestimmt Helligkeit und Kontrast aus der Helligkeitsverteilung des Bildes.</summary>
    public void Auto(BitmapSource src)
    {
        var (d, _) = Effects.Read(src);
        var hist = new int[256];
        for (int i = 0; i < d.Length; i += 4) hist[(d[i + 2] * 299 + d[i + 1] * 587 + d[i] * 114) / 1000]++;
        int total = d.Length / 4, lo = 0, hi = 255;
        for (int sum = 0; lo < 255 && (sum += hist[lo]) < total * 0.005; lo++) { }
        for (int sum = 0; hi > 0 && (sum += hist[hi]) < total * 0.005; hi--) { }
        double c = Math.Clamp(255.0 / Math.Max(1, hi - lo), 1, 1.5);
        Contrast = Math.Round((c - 1) * 100);
        Brightness = Math.Round(Math.Clamp((128 - (lo + hi) / 2.0) * c / 1.2, -35, 35));
        Saturation = 10;
    }
}
