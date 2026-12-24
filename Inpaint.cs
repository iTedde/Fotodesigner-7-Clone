using System.Windows;

namespace FotoStudio;

/// <summary>
/// Füllt eine markierte Stelle mit passenden Bildstücken der Umgebung (PatchMatch, vom Groben zum Feinen).
/// Zu jedem 7x7-Stück, das die Lücke berührt, wird das ähnlichste unberührte Stück gesucht; die Lücke ist dann das
/// gewichtete Mittel aller Stücke, die sie überdecken. Alles rechnet auf dem eigenen PC.
/// </summary>
public static class Inpaint
{
    const int R = 3, MinSources = 150;

    sealed class Level(int w, int h, byte[] c, bool[] hole)
    {
        public readonly int W = w, H = h;
        public readonly byte[] C = c;            // BGR
        public readonly bool[] Hole = hole;
        public readonly bool[] Near = Grow(hole, w, h, R); // Stück um diesen Punkt berührt die Lücke
        public readonly float[] Dist = Distance(hole, w, h);
        public int[] Match = [], Targets = [];
        public float[] Cost = [];

        public bool Valid(int x, int y) => x >= R && y >= R && x < W - R && y < H - R && !Near[y * W + x];
    }

    /// <summary>
    /// hole: ungleich 0 = ersetzen. Der Rand wird etwas erweitert und weich eingeblendet, aber nie über limit hinaus.
    /// Liefert den geänderten Bereich als BGRA oder null, wenn zu wenig Umgebung übrig ist.
    /// </summary>
    public static (Int32Rect Area, byte[] Pixels)? Fill(byte[] px, int w, int h, byte[] hole, byte[]? limit = null)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (hole[y * w + x] != 0) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = y; }
        if (x1 < 0) return null;

        int grow = Math.Clamp(Math.Max(w, h) / 700, 2, 8), size = Math.Max(x1 - x0, y1 - y0) + 1, around = Math.Max(100, size) + grow;
        int left = Math.Max(0, x0 - around), top = Math.Max(0, y0 - around);
        int ww = Math.Min(w, x1 + around + 1) - left, hh = Math.Min(h, y1 + around + 1) - top;
        var c = new byte[ww * hh * 3];
        var core = new bool[ww * hh];
        for (int y = 0; y < hh; y++)
            for (int x = 0; x < ww; x++)
            {
                int s = (y + top) * w + x + left, t = y * ww + x;
                c[t * 3] = px[s * 4]; c[t * 3 + 1] = px[s * 4 + 1]; c[t * 3 + 2] = px[s * 4 + 2];
                core[t] = hole[s] != 0;
            }
        var wide = Grow(core, ww, hh, grow);
        if (limit is not null)
            for (int y = 0; y < hh; y++) for (int x = 0; x < ww; x++) if (limit[(y + top) * w + x + left] < 128) wide[y * ww + x] &= core[y * ww + x];

        var levels = new List<Level> { new(ww, hh, c, wide) };
        if (!Enough(levels[0])) return null;
        while (levels[^1].Dist.Max() > 2.5f && Half(levels[^1]) is { } half && Enough(half)) levels.Add(half);

        for (int i = levels.Count - 1; i >= 0; i--) Solve(levels[i], i == levels.Count - 1 ? null : levels[i + 1], i);

        var l = levels[0];
        x0 = Math.Max(0, x0 - left - grow); y0 = Math.Max(0, y0 - top - grow); x1 = Math.Min(ww - 1, x1 - left + grow); y1 = Math.Min(hh - 1, y1 - top + grow);
        var area = new Int32Rect(x0 + left, y0 + top, x1 - x0 + 1, y1 - y0 + 1);
        var o = new byte[area.Width * area.Height * 4];
        for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
            {
                int t = (y + y0) * ww + x + x0, s = ((y + area.Y) * w + x + area.X) * 4, d = (y * area.Width + x) * 4;
                double a = core[t] ? 1 : l.Hole[t] ? Math.Min(1, l.Dist[t] / (grow + 1)) : 0;
                for (int ch = 0; ch < 3; ch++) o[d + ch] = (byte)(px[s + ch] + (l.C[t * 3 + ch] - px[s + ch]) * a + 0.5);
                o[d + 3] = px[s + 3];
            }
        return (area, o);
    }

    static bool Enough(Level l)
    {
        int n = 0;
        for (int y = R; y < l.H - R; y++) for (int x = R; x < l.W - R; x++) if (l.Valid(x, y) && ++n >= MinSources) return true;
        return false;
    }

    static Level? Half(Level f)
    {
        int w = f.W / 2, h = f.H / 2;
        if (w < 20 || h < 20) return null;
        var c = new byte[w * h * 3];
        var hole = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int n = 0, b = 0, g = 0, r = 0;
                for (int k = 0; k < 4; k++)
                {
                    int s = (y * 2 + k / 2) * f.W + x * 2 + k % 2;
                    if (f.Hole[s]) { hole[y * w + x] = true; continue; }
                    b += f.C[s * 3]; g += f.C[s * 3 + 1]; r += f.C[s * 3 + 2]; n++;
                }
                if (n == 0) continue;
                int t = (y * w + x) * 3;
                c[t] = (byte)(b / n); c[t + 1] = (byte)(g / n); c[t + 2] = (byte)(r / n);
            }
        return new(w, h, c, hole);
    }

    static void Solve(Level l, Level? coarse, int index)
    {
        int w = l.W, h = l.H;
        l.Match = new int[w * h];
        l.Cost = new float[w * h];
        l.Targets = Enumerable.Range(0, w * h).Where(i => l.Near[i]).ToArray();
        var rnd = new Random(index + 1);
        int Any() { while (true) { int x = rnd.Next(R, w - R), y = rnd.Next(R, h - R); if (l.Valid(x, y)) return y * w + x; } }
        foreach (int t in l.Targets)
        {
            int m = -1;
            if (coarse is not null)
            {
                int x = t % w, y = t / w, cx = Math.Min(x / 2, coarse.W - 1), cy = Math.Min(y / 2, coarse.H - 1);
                if (coarse.Near[cy * coarse.W + cx])
                {
                    int s = coarse.Match[cy * coarse.W + cx], sx = s % coarse.W * 2 + x % 2, sy = s / coarse.W * 2 + y % 2;
                    if (l.Valid(sx, sy)) m = sy * w + sx;
                }
            }
            l.Match[t] = m >= 0 ? m : Any();
        }
        if (coarse is null) Guess(l); else Vote(l, 1, true);

        int rounds = index switch { 0 => 2, 1 => 4, 2 => 8, _ => 14 };
        for (int i = 0; i < rounds; i++)
        {
            Search(l, i, index < 2 ? 24 : Math.Max(w, h));
            // Zum Schluss zählen nur noch die besten Stücke, sonst wird das Ergebnis weich.
            Vote(l, index == 0 && i == rounds - 1 ? 0.15f : 1, false);
        }
    }

    /// <summary>Erste Näherung auf der gröbsten Stufe: vom Rand nach innen mitteln.</summary>
    static void Guess(Level l)
    {
        var known = Array.ConvertAll(l.Hole, v => !v);
        foreach (int t in l.Targets.Where(i => l.Hole[i]).OrderBy(i => l.Dist[i]).ToArray())
        {
            int x = t % l.W, y = t / l.W, n = 0, b = 0, g = 0, r = 0;
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                {
                    int nx = x + dx, ny = y + dy, s = ny * l.W + nx;
                    if (nx < 0 || ny < 0 || nx >= l.W || ny >= l.H || !known[s]) continue;
                    b += l.C[s * 3]; g += l.C[s * 3 + 1]; r += l.C[s * 3 + 2]; n++;
                }
            if (n > 0) { l.C[t * 3] = (byte)(b / n); l.C[t * 3 + 1] = (byte)(g / n); l.C[t * 3 + 2] = (byte)(r / n); }
            known[t] = true;
        }
    }

    /// <summary>Mittlerer quadratischer Unterschied je Bildpunkt; bricht ab, sobald limit überschritten ist.</summary>
    static float Compare(Level l, int tx, int ty, int sx, int sy, float limit)
    {
        int ax = Math.Max(-R, -tx), bx = Math.Min(R, l.W - 1 - tx), ay = Math.Max(-R, -ty), by = Math.Min(R, l.H - 1 - ty), n = (bx - ax + 1) * (by - ay + 1), sum = 0;
        float stop = limit >= float.MaxValue / 200 ? float.MaxValue : limit * n;
        int len = (bx - ax + 1) * 3;
        for (int dy = ay; dy <= by; dy++)
        {
            var a = l.C.AsSpan(((ty + dy) * l.W + tx + ax) * 3, len);
            var b = l.C.AsSpan(((sy + dy) * l.W + sx + ax) * 3, len);
            for (int i = 0; i < a.Length && i < b.Length; i++) { int d = a[i] - b[i]; sum += d * d; }
            if (sum >= stop) return float.MaxValue;
        }
        return (float)sum / n;
    }

    static void Search(Level l, int round, int reach)
    {
        int w = l.W, bands = Math.Clamp(l.Targets.Length / 400, 1, Environment.ProcessorCount * 2);
        bool back = round % 2 == 1;
        int step = back ? 1 : -1; // Nachbarn, die in dieser Laufrichtung schon verbessert sind
        Parallel.For(0, bands, band =>
        {
            var rnd = new Random(round * 1000 + band);
            int from = (int)((long)l.Targets.Length * band / bands), to = (int)((long)l.Targets.Length * (band + 1) / bands);
            for (int k = 0; k < to - from; k++)
            {
                int t = l.Targets[back ? to - 1 - k : from + k], x = t % w, y = t / w, best = l.Match[t];
                float cost = Compare(l, x, y, best % w, best / w, float.MaxValue);
                void Try(int sx, int sy)
                {
                    if (!l.Valid(sx, sy)) return;
                    float v = Compare(l, x, y, sx, sy, cost);
                    if (v < cost) { cost = v; best = sy * w + sx; }
                }
                if (x + step >= 0 && x + step < w && l.Near[t + step]) { int s = l.Match[t + step]; Try(s % w - step, s / w); }
                if (y + step >= 0 && y + step < l.H && l.Near[t + step * w]) { int s = l.Match[t + step * w]; Try(s % w, s / w - step); }
                for (int r = reach; r >= 1; r /= 2) Try(best % w + rnd.Next(-r, r + 1), best / w + rnd.Next(-r, r + 1));
                l.Match[t] = best;
                l.Cost[t] = cost;
            }
        });
    }

    static void Vote(Level l, float sharp, bool equal)
    {
        int w = l.W;
        float sigma = 1;
        if (!equal)
        {
            var sample = l.Targets.Where((_, i) => i % Math.Max(1, l.Targets.Length / 4000) == 0).Select(t => l.Cost[t]).Order().ToArray();
            sigma = Math.Max(1, sample[sample.Length * 3 / 4]) * sharp;
        }
        // Nah am Rand ist die Umgebung bekannt, diese Stücke zählen mehr.
        var weight = new float[w * l.H];
        Parallel.For(0, l.Targets.Length, i =>
        {
            int t = l.Targets[i];
            weight[t] = MathF.Pow(1.3f, -Math.Min(30, l.Dist[t])) * (equal ? 1 : MathF.Exp(-Math.Min(30, l.Cost[t] / (2 * sigma)))) + 1e-20f;
        });
        // Gelesen wird nur außerhalb, geschrieben nur innerhalb der Lücke.
        Parallel.For(0, l.Targets.Length, i =>
        {
            int q = l.Targets[i];
            if (!l.Hole[q]) return;
            int x = q % w, y = q / w;
            float b = 0, g = 0, r = 0, sum = 0;
            for (int dy = Math.Max(-R, -y); dy <= Math.Min(R, l.H - 1 - y); dy++)
                for (int dx = Math.Max(-R, -x); dx <= Math.Min(R, w - 1 - x); dx++)
                {
                    int t = q + dy * w + dx, s = (l.Match[t] - dy * w - dx) * 3;
                    float k = weight[t];
                    b += l.C[s] * k; g += l.C[s + 1] * k; r += l.C[s + 2] * k; sum += k;
                }
            l.C[q * 3] = (byte)(b / sum + 0.5f); l.C[q * 3 + 1] = (byte)(g / sum + 0.5f); l.C[q * 3 + 2] = (byte)(r / sum + 0.5f);
        });
    }

    static bool[] Grow(bool[] m, int w, int h, int r)
    {
        return Pass(Pass(m, w, h, 1, w), h, w, w, 1);

        bool[] Pass(bool[] s, int len, int lines, int step, int lineStep)
        {
            var o = new bool[s.Length];
            Parallel.For(0, lines, line =>
            {
                int start = line * lineStep, last = -r - 1;
                for (int i = 0; i < len; i++) { if (s[start + i * step]) last = i; if (i - last <= r) o[start + i * step] = true; }
                last = len + r;
                for (int i = len - 1; i >= 0; i--) { if (s[start + i * step]) last = i; if (last - i <= r) o[start + i * step] = true; }
            });
            return o;
        }
    }

    /// <summary>Abstand zum nächsten bekannten Bildpunkt (genähert); der Bildrand zählt nicht als bekannt.</summary>
    static float[] Distance(bool[] hole, int w, int h)
    {
        const float D = 1.414f;
        var d = Array.ConvertAll(hole, v => v ? 1e6f : 0);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (d[i] == 0) continue;
                if (x > 0) d[i] = Math.Min(d[i], d[i - 1] + 1);
                if (y > 0) { d[i] = Math.Min(d[i], d[i - w] + 1); if (x > 0) d[i] = Math.Min(d[i], d[i - w - 1] + D); if (x < w - 1) d[i] = Math.Min(d[i], d[i - w + 1] + D); }
            }
        for (int y = h - 1; y >= 0; y--)
            for (int x = w - 1; x >= 0; x--)
            {
                int i = y * w + x;
                if (d[i] == 0) continue;
                if (x < w - 1) d[i] = Math.Min(d[i], d[i + 1] + 1);
                if (y < h - 1) { d[i] = Math.Min(d[i], d[i + w] + 1); if (x < w - 1) d[i] = Math.Min(d[i], d[i + w + 1] + D); if (x > 0) d[i] = Math.Min(d[i], d[i + w - 1] + D); }
            }
        return d;
    }
}
