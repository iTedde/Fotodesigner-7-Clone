using System.Windows.Media.Imaging;

namespace FotoStudio;

/// <summary>
/// Ein Kunstfilter. Alle Maße richten sich nach der Bildgröße, damit die kleine Vorschau so aussieht wie das fertige Foto.
/// </summary>
public record ArtFilter(string Name, Func<byte[], int, int, double, byte[]> Paint)
{
    /// <summary>coarse 0–100: feiner bis gröber, 50 ist der Normalwert. strength 0–100: Anteil des Filters gegenüber dem Foto.</summary>
    public BitmapSource Apply(BitmapSource src, double coarse = 50, double strength = 100)
    {
        var (s, stride) = Effects.Read(src);
        int w = src.PixelWidth, h = src.PixelHeight;
        var d = Paint(s, w, h, Math.Max(w, h) / 1400.0 * Math.Pow(2, (coarse - 50) / 25));
        double k = strength / 100;
        Parallel.For(0, h, y =>
        {
            for (int i = y * stride, end = i + stride; i < end; i += 4)
            {
                if (k < 1) for (int c = i; c < i + 3; c++) d[c] = (byte)(s[c] + (d[c] - s[c]) * k + 0.5);
                d[i + 3] = s[i + 3];
            }
        });
        return Effects.Write(w, h, d, stride);
    }
}

public static class Art
{
    // u ist die Einheit: 1 Bildpunkt bei 1400 Punkten Kantenlänge, mal gewählter Grobheit.
    public static readonly ArtFilter[] All =
    [
        new("Ölgemälde", Oil), new("Aquarell", Watercolor), new("Bleistift", Pencil), new("Buntstift", Crayon), new("Kohle", Charcoal),
        new("Comic", Comic), new("Mosaik", Mosaic), new("Punktmalerei", Dots), new("Zeitungsdruck", Newspaper), new("Leinwand", Canvas),
    ];

    delegate (double R, double G, double B) Shade(int x, int y, double r, double g, double b);

    static byte Clamp(double v) => (byte)Math.Clamp(v + 0.5, 0, 255);
    static double Luma(double r, double g, double b) => 0.299 * r + 0.587 * g + 0.114 * b;
    static int Radius(double v) => Math.Max(1, (int)Math.Round(v));

    static (double, double, double) Saturate(double r, double g, double b, double k) { double l = Luma(r, g, b); return (l + (r - l) * k, l + (g - l) * k, l + (b - l) * k); }

    static byte[] Map(byte[] s, int w, int h, Shade f)
    {
        var o = new byte[s.Length];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                var (r, g, b) = f(x, y, s[i + 2], s[i + 1], s[i]);
                o[i] = Clamp(b); o[i + 1] = Clamp(g); o[i + 2] = Clamp(r); o[i + 3] = 255;
            }
        });
        return o;
    }

    static float[] Gray(byte[] s, int w, int h)
    {
        var l = new float[w * h];
        Parallel.For(0, h, y => { for (int i = y * w; i < y * w + w; i++) l[i] = (float)Luma(s[i * 4 + 2], s[i * 4 + 1], s[i * 4]); });
        return l;
    }

    /// <summary>Mittelwert im Quadrat mit Radius r; die Rechenzeit hängt nicht von r ab.</summary>
    internal static float[] Mean(float[] s, int w, int h, int r)
    {
        var t = new float[s.Length];
        float n = 1f / (2 * r + 1);
        Parallel.For(0, h, y =>
        {
            int at = y * w;
            double sum = 0;
            for (int i = -r; i <= r; i++) sum += s[at + Math.Clamp(i, 0, w - 1)];
            for (int x = 0; x < w; x++) { t[at + x] = (float)sum * n; sum += s[at + Math.Min(w - 1, x + r + 1)] - s[at + Math.Max(0, x - r)]; }
        });
        var o = new float[s.Length];
        // Senkrecht in Streifen, damit der Zwischenspeicher des Prozessors greift.
        Parallel.For(0, (w + 63) / 64, block =>
        {
            int x0 = block * 64, x1 = Math.Min(w, x0 + 64);
            var sum = new double[x1 - x0];
            for (int i = -r; i <= r; i++) { int at = Math.Clamp(i, 0, h - 1) * w; for (int x = x0; x < x1; x++) sum[x - x0] += t[at + x]; }
            for (int y = 0; y < h; y++)
            {
                int at = y * w, add = Math.Min(h - 1, y + r + 1) * w, sub = Math.Max(0, y - r) * w;
                for (int x = x0; x < x1; x++) { o[at + x] = (float)sum[x - x0] * n; sum[x - x0] += t[add + x] - t[sub + x]; }
            }
        });
        return o;
    }

    static float[] Soft(float[] s, int w, int h, int r) => Mean(Mean(s, w, h, r), w, h, r);

    static byte[] Soft(byte[] s, int w, int h, int r)
    {
        var o = new byte[s.Length];
        for (int c = 0; c < 3; c++)
        {
            var p = new float[w * h];
            for (int i = 0; i < p.Length; i++) p[i] = s[i * 4 + c];
            p = Mean(p, w, h, r);
            for (int i = 0; i < p.Length; i++) o[i * 4 + c] = Clamp(p[i]);
        }
        return o;
    }

    /// <summary>
    /// Malerische Flächen (Kuwahara): Jeder Punkt übernimmt die Farbe der ruhigsten Nachbarfläche.
    /// Flächen werden dadurch glatt, Kanten bleiben scharf.
    /// </summary>
    static byte[] Flatten(byte[] s, int w, int h, double radius)
    {
        int r = Radius(radius);
        var mean = Soft(s, w, h, r);
        var l = Gray(s, w, h);
        var sq = new float[l.Length];
        Parallel.For(0, h, y => { for (int i = y * w; i < y * w + w; i++) sq[i] = l[i] * l[i]; });
        l = Mean(l, w, h, r);
        sq = Mean(sq, w, h, r);
        int far = r, near = Math.Max(1, (int)Math.Round(r * 0.7));
        (int X, int Y)[] at = [(far, 0), (-far, 0), (0, far), (0, -far), (near, near), (-near, near), (near, -near), (-near, -near)];
        var o = new byte[s.Length];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float b = 0, g = 0, rr = 0, sum = 0;
                foreach (var (dx, dy) in at)
                {
                    int i = Math.Clamp(y + dy, 0, h - 1) * w + Math.Clamp(x + dx, 0, w - 1);
                    float v = 1 / (1 + Math.Max(0, sq[i] - l[i] * l[i]) / 15);
                    v *= v; v = v * v + 1e-12f;
                    b += mean[i * 4] * v; g += mean[i * 4 + 1] * v; rr += mean[i * 4 + 2] * v; sum += v;
                }
                int t = (y * w + x) * 4;
                o[t] = Clamp(b / sum); o[t + 1] = Clamp(g / sum); o[t + 2] = Clamp(rr / sum); o[t + 3] = 255;
            }
        });
        return o;
    }

    /// <summary>Gleichmäßiges Rauschen 0–1, bei gleichen Koordinaten immer gleich.</summary>
    static double Noise(double x, double y)
    {
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        double fx = x - ix, fy = y - iy;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        double a = Hash(ix, iy), b = Hash(ix + 1, iy), c = Hash(ix, iy + 1), d = Hash(ix + 1, iy + 1);
        return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
    }

    static double Hash(int x, int y)
    {
        uint n = (uint)x * 374761393u + (uint)y * 668265263u;
        n = (n ^ (n >> 13)) * 1274126177u;
        return ((n ^ (n >> 16)) & 0xFFFFFF) / 16777215.0;
    }

    /// <summary>Schräge Striche: Rauschen, das in einer Richtung lang gezogen ist.</summary>
    static double Hatch(int x, int y, double u) => Noise((x + y) / (28 * u), (x - y) / (1.9 * u));

    static double Smooth(double a, double b, double v) { v = Math.Clamp((v - a) / (b - a), 0, 1); return v * v * (3 - 2 * v); }

    // ---- Malerei ----

    static byte[] Oil(byte[] s, int w, int h, double u)
    {
        var o = Flatten(Flatten(s, w, h, 3 * u), w, h, 4.5 * u);
        var l = Gray(o, w, h);
        int e = Radius(u);
        return Map(o, w, h, (x, y, r, g, b) =>
        {
            // Farbauftrag: Licht von links oben, dazu feine Pinselrillen
            double relief = l[Math.Max(0, y - e) * w + Math.Max(0, x - e)] - l[Math.Min(h - 1, y + e) * w + Math.Min(w - 1, x + e)];
            double add = Math.Clamp(relief * -0.35, -22, 22) + (Noise((x * 0.9 + y * 0.4) / (1.6 * u), (y * 0.9 - x * 0.4) / (18 * u)) - 0.5) * 16;
            (r, g, b) = Saturate(r, g, b, 1.3);
            return (r + add, g + add, b + add);
        });
    }

    static byte[] Watercolor(byte[] s, int w, int h, double u)
    {
        var o = Flatten(Flatten(s, w, h, 4 * u), w, h, 7 * u);
        var l = Gray(o, w, h);
        var around = Soft(l, w, h, Radius(4 * u));
        return Map(o, w, h, (x, y, r, g, b) =>
        {
            int i = y * w + x;
            // An Kanten sammelt sich Farbe, in den Flächen verläuft sie ungleichmäßig.
            double rim = Math.Clamp(around[i] - l[i], 0, 30) * 1.1, wash = 0.72 + 0.26 * Noise(x / (60 * u), y / (60 * u)) - 0.10 * Noise(x / (1.7 * u), y / (1.7 * u));
            (r, g, b) = Saturate(r, g, b, 1.35);
            return (252 - (252 - r) * wash - rim, 250 - (250 - g) * wash - rim, 244 - (244 - b) * wash - rim);
        });
    }

    // ---- Zeichnung ----

    /// <summary>Linien 0 (dunkel) bis 1 (Papier): Helligkeit im Verhältnis zur Umgebung.</summary>
    static float[] Lines(float[] l, int w, int h, double radius)
    {
        var around = Soft(l, w, h, Radius(radius));
        var o = new float[l.Length];
        Parallel.For(0, h, y => { for (int i = y * w; i < y * w + w; i++) o[i] = Math.Min(1, (l[i] + 6) / (around[i] + 6)); });
        return o;
    }

    static byte[] Pencil(byte[] s, int w, int h, double u)
    {
        var l = Gray(s, w, h);
        var line = Lines(l, w, h, 5 * u);
        return Map(s, w, h, (x, y, _, _, _) =>
        {
            int i = y * w + x;
            double tone = 1 - l[i] / 255, shade = tone * tone * 0.75 * (0.35 + 1.1 * Hatch(x, y, u));
            double v = 250 * Math.Pow(line[i], 3.2) * (1 - shade) + 4;
            return (v, v, v);
        });
    }

    static byte[] Crayon(byte[] s, int w, int h, double u)
    {
        var line = Lines(Gray(s, w, h), w, h, 5 * u);
        var soft = Flatten(s, w, h, 2 * u);
        return Map(soft, w, h, (x, y, r, g, b) =>
        {
            double ink = 0.30 + 0.62 * Smooth(0.15, 0.75, Hatch(x, y, 1.3 * u)), p = Math.Pow(line[y * w + x], 2.2);
            (r, g, b) = Saturate(r, g, b, 1.7);
            return ((252 - (252 - r) * ink) * p, (251 - (251 - g) * ink) * p, (247 - (247 - b) * ink) * p);
        });
    }

    static byte[] Charcoal(byte[] s, int w, int h, double u)
    {
        var l = Soft(Gray(s, w, h), w, h, Radius(1.2 * u));
        var line = Lines(l, w, h, 14 * u);
        return Map(s, w, h, (x, y, _, _, _) =>
        {
            int i = y * w + x;
            double grain = 0.6 * Noise(x / (1.5 * u), y / (1.5 * u)) + 0.4 * Hatch(x, y, 1.6 * u);
            double dark = 1 - Math.Pow(line[i], 3) * (0.25 + 0.75 * Smooth(20, 190, l[i]));
            double ink = Smooth(grain * 0.55 - 0.25, grain * 0.55 + 0.75, dark) * 0.95;
            return (240 - 212 * ink, 236 - 210 * ink, 226 - 202 * ink);
        });
    }

    static byte[] Comic(byte[] s, int w, int h, double u)
    {
        var o = Flatten(Flatten(s, w, h, 2.5 * u), w, h, 3.5 * u);
        var l = Gray(o, w, h);
        var fine = Soft(l, w, h, Radius(0.8 * u));
        var wide = Soft(l, w, h, Radius(2.6 * u));
        return Map(o, w, h, (x, y, r, g, b) =>
        {
            int i = y * w + x;
            // Wenige Helligkeitsstufen mit kurzem, glattem Übergang
            double v = Math.Max(1, l[i]) / 42, step = Math.Floor(v), q = (step + Smooth(0.42, 0.58, v - step)) * 42 + 8, k = q / Math.Max(1, l[i]);
            (r, g, b) = Saturate(r * k, g * k, b * k, 1.55);
            double ink = 1 - Smooth(2.5, 8, wide[i] - fine[i]);
            return (r * ink, g * ink, b * ink);
        });
    }

    // ---- Raster ----

    static byte[] Mosaic(byte[] s, int w, int h, double u)
    {
        double cell = Math.Max(3, 15 * u);
        int cols = (int)Math.Ceiling(w / cell), rows = (int)Math.Ceiling(h / cell);
        var color = new (double R, double G, double B)[cols * rows];
        Parallel.For(0, rows, cy =>
        {
            for (int cx = 0; cx < cols; cx++)
            {
                int x0 = Math.Min(w - 1, (int)(cx * cell)), y0 = Math.Min(h - 1, (int)(cy * cell)), x1 = Math.Clamp((int)((cx + 1) * cell), x0 + 1, w), y1 = Math.Clamp((int)((cy + 1) * cell), y0 + 1, h);
                long r = 0, g = 0, b = 0;
                for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { int i = (y * w + x) * 4; b += s[i]; g += s[i + 1]; r += s[i + 2]; }
                double n = (x1 - x0) * (y1 - y0), v = (Hash(cx, cy) - 0.5) * 18; // jeder Stein ist etwas anders gebrannt
                color[cy * cols + cx] = (r / n + v, g / n + v, b / n + v);
            }
        });
        double gap = Math.Max(0.7, cell * 0.06), edge = Math.Max(1, cell * 0.14);
        return Map(s, w, h, (x, y, _, _, _) =>
        {
            int cx = Math.Min(cols - 1, (int)(x / cell)), cy = Math.Min(rows - 1, (int)(y / cell));
            double fx = x + 0.5 - cx * cell, fy = y + 0.5 - cy * cell, left = Math.Min(fx, fy), right = cell - Math.Max(fx, fy);
            var (r, g, b) = color[cy * cols + cx];
            if (Math.Min(left, right) < gap) return (r * 0.45 + 45, g * 0.45 + 43, b * 0.45 + 40);
            double add = left < gap + edge ? 26 : right < gap + edge ? -26 : 0;
            return (r + add, g + add, b + add);
        });
    }

    static byte[] Dots(byte[] s, int w, int h, double u)
    {
        double cell = Math.Max(2.5, 7.5 * u);
        var soft = Soft(s, w, h, Radius(cell * 0.3));
        return Map(Soft(s, w, h, Radius(cell)), w, h, (x, y, r, g, b) =>
        {
            // Untergrund heller, darauf versetzte Tupfen; der oberste gewinnt.
            r = r * 0.6 + 100; g = g * 0.6 + 98; b = b * 0.6 + 90;
            int cx = (int)(x / cell), cy = (int)(y / cell);
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int kx = cx + dx, ky = cy + dy;
                    double px = (kx + 0.2 + 0.6 * Hash(kx, ky)) * cell, py = (ky + 0.2 + 0.6 * Hash(ky + 77, kx)) * cell;
                    double dist = Math.Sqrt((x + 0.5 - px) * (x + 0.5 - px) + (y + 0.5 - py) * (y + 0.5 - py)), a = Math.Clamp(cell * 0.6 - dist, 0, 1);
                    if (a == 0) continue;
                    int i = (Math.Clamp((int)py, 0, h - 1) * w + Math.Clamp((int)px, 0, w - 1)) * 4;
                    double v = (Hash(kx + 31, ky + 11) - 0.5) * 44, t = (Hash(kx + 5, ky + 59) - 0.5) * 36;
                    var (nr, ng, nb) = Saturate(soft[i + 2], soft[i + 1], soft[i], 1.5);
                    r += (nr + v + t - r) * a; g += (ng + v - g) * a; b += (nb + v - t - b) * a;
                }
            return (r, g, b);
        });
    }

    static byte[] Newspaper(byte[] s, int w, int h, double u)
    {
        double cell = Math.Max(3, 7 * u), k = Math.PI * 2 / cell * Math.Sqrt(0.5), soft = Math.Min(0.35, 0.9 / cell);
        var l = Mean(Gray(s, w, h), w, h, Radius(cell * 0.25));
        return Map(s, w, h, (x, y, _, _, _) =>
        {
            double v = Math.Clamp((l[y * w + x] / 255 - 0.5) * 1.15 + 0.52, 0.03, 0.97);
            double screen = 0.5 + (Math.Cos((x + y) * k) + Math.Cos((x - y) * k)) / 4;
            double ink = Smooth(v - soft, v + soft, screen);
            return (243 - 205 * ink, 238 - 201 * ink, 224 - 188 * ink);
        });
    }

    static byte[] Canvas(byte[] s, int w, int h, double u)
    {
        double period = Math.Max(4, 5 * u), k = Math.PI * 2 / period;
        return Map(Flatten(s, w, h, 1.6 * u), w, h, (x, y, r, g, b) =>
        {
            // Leinwandbindung: abwechselnd liegt der waagerechte oder der senkrechte Faden oben
            double weave = Math.Sin(x * k) * Math.Cos(y * k / 2) + Math.Cos(x * k / 2) * Math.Sin(y * k);
            double m = 1 + 0.11 * weave + 0.10 * (Noise(x / (3 * u), y / (40 * u)) - 0.5) + 0.10 * (Noise(x / (40 * u), y / (3 * u)) - 0.5);
            (r, g, b) = Saturate(r, g, b, 1.1);
            return (r * m + 4, g * m + 3, b * m);
        });
    }
}
