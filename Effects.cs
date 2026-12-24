using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

public record Effect(string Name, Func<BitmapSource, BitmapSource> Apply);

/// <summary>Reine Bildfunktionen: Eingabe bleibt unverändert, Ergebnis ist immer ein neues Bild.</summary>
public static class Effects
{
    delegate (double R, double G, double B) Pixel(double r, double g, double b);

    static double Luma(double r, double g, double b) => 0.299 * r + 0.587 * g + 0.114 * b;

    public static readonly Effect[] All =
    [
        new("Schwarzweiß", s => Map(s, (r, g, b) => { var l = Luma(r, g, b); return (l, l, l); })),
        new("Sepia", s => Map(s, (r, g, b) => { var l = Luma(r, g, b); return (l * 1.08 + 18, l * 0.92 + 8, l * 0.70); })),
        new("Negativ", s => Map(s, (r, g, b) => (255 - r, 255 - g, 255 - b))),
        new("Farbton", s => Map(s, (r, g, b) => (g, b, r))),
        new("Wärmer", s => Map(s, (r, g, b) => (r * 1.12, g * 1.02, b * 0.85))),
        new("Kühler", s => Map(s, (r, g, b) => (r * 0.86, g * 1.0, b * 1.14))),
        new("Kräftige Farben", s => Adjust(s, 0, 0, 60)),
        new("Mehr Kontrast", s => Adjust(s, 0, 40, 0)),
        new("Poster", s => Map(s, (r, g, b) => (Math.Round(r / 64) * 64, Math.Round(g / 64) * 64, Math.Round(b / 64) * 64))),
        new("Weichzeichnen", s => Blur(s, Math.Max(1, s.PixelWidth / 150))),
    ];

    /// <summary>Werte jeweils von -100 bis 100.</summary>
    public static BitmapSource Adjust(BitmapSource src, double brightness, double contrast, double saturation)
    {
        double add = brightness * 1.2, c = 1 + contrast / 100, s = 1 + saturation / 100;
        return Map(src, (r, g, b) =>
        {
            r = (r - 128) * c + 128 + add; g = (g - 128) * c + 128 + add; b = (b - 128) * c + 128 + add;
            var l = Luma(r, g, b);
            return (l + (r - l) * s, l + (g - l) * s, l + (b - l) * s);
        });
    }

    static byte Clamp(double v) => (byte)Math.Clamp(v, 0, 255);

    internal static (byte[] Data, int Stride) Read(BitmapSource src)
    {
        var c = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int stride = c.PixelWidth * 4;
        var d = new byte[stride * c.PixelHeight];
        c.CopyPixels(d, stride, 0);
        return (d, stride);
    }

    internal static BitmapSource Write(int w, int h, byte[] d, int stride)
    {
        var r = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, d, stride);
        r.Freeze();
        return r;
    }

    static BitmapSource Map(BitmapSource src, Pixel f)
    {
        var (d, stride) = Read(src);
        Parallel.For(0, src.PixelHeight, y =>
        {
            for (int i = y * stride, end = i + stride; i < end; i += 4)
            {
                var (r, g, b) = f(d[i + 2], d[i + 1], d[i]);
                d[i] = Clamp(b); d[i + 1] = Clamp(g); d[i + 2] = Clamp(r);
            }
        });
        return Write(src.PixelWidth, src.PixelHeight, d, stride);
    }

    /// <summary>amount von -100 (weicher) bis 100 (schärfer).</summary>
    public static BitmapSource Sharpen(BitmapSource src, double amount)
    {
        var (d, stride) = Read(src);
        var (soft, _) = Read(Blur(src, Math.Max(1, src.PixelWidth / 900)));
        double k = amount / 100 * (amount > 0 ? 1.5 : 1);
        Parallel.For(0, src.PixelHeight, y =>
        {
            for (int i = y * stride, end = i + stride; i < end; i += 4)
                for (int c = i; c < i + 3; c++) d[c] = Clamp(d[c] + (d[c] - soft[c]) * k + 0.5);
        });
        return Write(src.PixelWidth, src.PixelHeight, d, stride);
    }

    static BitmapSource Blur(BitmapSource src, int rad)
    {
        var (d, stride) = Read(src);
        int w = src.PixelWidth, h = src.PixelHeight;
        for (int pass = 0; pass < 2; pass++)
        {
            d = Box(d, w, h, stride, rad, 4, stride);
            d = Box(d, h, w, stride, rad, stride, 4);
        }
        return Write(src.PixelWidth, src.PixelHeight, d, stride);
    }

    // Gleitender Mittelwert entlang einer Richtung (step); lines läuft quer dazu.
    static byte[] Box(byte[] s, int len, int lines, int stride, int rad, int step, int lineStep)
    {
        var o = new byte[s.Length];
        Parallel.For(0, lines, line =>
        {
            int start = line * lineStep;
            for (int ch = 0; ch < 4; ch++)
            {
                int At(int i) => s[start + Math.Clamp(i, 0, len - 1) * step + ch];
                int sum = 0;
                for (int i = -rad; i <= rad; i++) sum += At(i);
                for (int i = 0; i < len; i++)
                {
                    o[start + i * step + ch] = (byte)(sum / (2 * rad + 1));
                    sum += At(i + rad + 1) - At(i - rad);
                }
            }
        });
        return o;
    }
}
