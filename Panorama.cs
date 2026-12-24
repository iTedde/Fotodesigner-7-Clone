using System.Numerics;
using System.Windows;
using System.Windows.Media.Imaging;
using Vector = System.Numerics.Vector;

namespace FotoStudio;

/// <summary>
/// Setzt überlappende Fotos zu einem breiten Bild zusammen. Annahme: von einem Standpunkt aus mit gleicher Brennweite
/// fotografiert, die Kamera wurde nur gedreht. Gerechnet wird an verkleinerten Fotos, erst Render braucht die großen.
/// </summary>
public sealed class Panorama
{
    public const int SmallPx = 1000, MaxPhotos = 20;
    const int MaxFeatures = 900, DescSize = 64;
    const double Tolerance = 3; // erlaubte Abweichung in Punkten des kleinen Fotos

    sealed class Shot
    {
        public int W, H;
        public byte[] Px = [];
        public byte[] Low = [];              // stark weichgezeichnet: Helligkeitsverlauf
        public (double X, double Y)[] At = [];
        public float[] Desc = [];
        public double[]? R;                  // Welt -> Kamera, zeilenweise
        public double[] Gain = [1, 1, 1];
        public double Long => Math.Max(W, H);
    }

    sealed record Link(int A, int B, (int I, int J)[] All)
    {
        public (int I, int J)[] Good = [];
        public double[] R = [];              // Kamera A -> Kamera B
    }

    enum Projection { Flat, Cylinder, Sphere }

    readonly Shot[] _shots;
    readonly List<Link> _links = [];
    double _focal;                           // Brennweite als Vielfaches der langen Bildseite
    Projection _proj;
    double _u0, _v0, _u1, _v1;               // Ausdehnung in Einheiten der Projektion

    // Raster für Nähte und Überblendung; eine Zelle umfasst mehrere Punkte des fertigen Bildes.
    int _gw, _gh;
    double _cell;
    sbyte[] _label = [];
    float[][] _wide = [];
    uint[] _near = [];

    /// <summary>Nummern der Fotos, die zusammenpassen; die übrigen fehlen im Panorama.</summary>
    public int[] Used { get; private set; } = [];
    public int Count => _shots.Length;
    public double DegreesWide { get; private set; }

    Panorama(IReadOnlyList<BitmapSource> small)
    {
        _shots = small.Select(b => new Shot { W = b.PixelWidth, H = b.PixelHeight, Px = Effects.Read(b).Data }).ToArray();
    }

    /// <summary>null, wenn keine zwei Fotos zusammenpassen.</summary>
    public static Panorama? Create(IReadOnlyList<BitmapSource> small, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var p = new Panorama(small);
        progress?.Report("Suche gemeinsame Punkte …");
        Parallel.ForEach(p._shots, new ParallelOptions { CancellationToken = ct }, FindFeatures);
        p.MatchAll(ct);
        if (p._links.Count == 0) return null;
        progress?.Report("Berechne die Blickrichtungen …");
        if (!p.FindFocal(ct)) return null;
        p.Connect();
        if (p.Used.Length < 2) return null;
        p.Adjust(ct);
        p.Straighten();
        if (!p.Measure()) return null;
        progress?.Report("Gleiche Helligkeit und Nähte an …");
        p.Prepare(ct);
        return p;
    }

    // ---- Merkmale ----

    static void FindFeatures(Shot s)
    {
        var gray = new float[s.W * s.H];
        for (int i = 0; i < gray.Length; i++) gray[i] = 0.299f * s.Px[i * 4 + 2] + 0.587f * s.Px[i * 4 + 1] + 0.114f * s.Px[i * 4];
        var at = new List<(double, double)>();
        var desc = new List<float>();
        int w = s.W, h = s.H;
        double k = 1;
        // Zwei Größenstufen, damit auch leicht unscharfe Fotos Partner finden
        for (int level = 0; level < 2 && Math.Min(w, h) > 80; level++)
        {
            Detect(gray, w, h, k, level == 0 ? MaxFeatures : MaxFeatures / 3, at, desc);
            (gray, w, h) = Halve(gray, w, h);
            k *= 2;
        }
        s.At = [.. at];
        s.Desc = [.. desc];

        int r = Math.Max(2, (int)(s.Long / 45));
        s.Low = new byte[s.Px.Length];
        for (int c = 0; c < 3; c++)
        {
            var p = new float[s.W * s.H];
            for (int i = 0; i < p.Length; i++) p[i] = s.Px[i * 4 + c];
            p = Art.Mean(Art.Mean(p, s.W, s.H, r), s.W, s.H, r);
            for (int i = 0; i < p.Length; i++) s.Low[i * 4 + c] = (byte)(p[i] + 0.5f);
        }
    }

    static (float[], int, int) Halve(float[] s, int w, int h)
    {
        int nw = w / 2, nh = h / 2;
        var o = new float[nw * nh];
        for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) o[y * nw + x] = (s[2 * y * w + 2 * x] + s[2 * y * w + 2 * x + 1] + s[(2 * y + 1) * w + 2 * x] + s[(2 * y + 1) * w + 2 * x + 1]) / 4;
        return (o, nw, nh);
    }

    /// <summary>Harris-Ecken, gleichmäßig über das Bild verteilt, je mit einem 8x8-Muster der Umgebung.</summary>
    static void Detect(float[] g, int w, int h, double scale, int wanted, List<(double, double)> at, List<float> desc)
    {
        var s = Art.Mean(g, w, h, 1);
        float[] xx = new float[g.Length], yy = new float[g.Length], xy = new float[g.Length];
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                float dx = s[i + 1] - s[i - 1], dy = s[i + w] - s[i - w];
                xx[i] = dx * dx; yy[i] = dy * dy; xy[i] = dx * dy;
            }
        xx = Art.Mean(Art.Mean(xx, w, h, 1), w, h, 1); yy = Art.Mean(Art.Mean(yy, w, h, 1), w, h, 1); xy = Art.Mean(Art.Mean(xy, w, h, 1), w, h, 1);
        var c = new float[g.Length];
        for (int i = 0; i < c.Length; i++) c[i] = (xx[i] * yy[i] - xy[i] * xy[i]) / (xx[i] + yy[i] + 1);

        const int Edge = 22, Grid = 14;
        var cells = new List<(float V, double X, double Y)>[Grid * Grid];
        for (int y = Edge; y < h - Edge; y++)
            for (int x = Edge; x < w - Edge; x++)
            {
                int i = y * w + x;
                float v = c[i];
                if (v < 4) continue;
                bool top = true;
                for (int dy = -2; dy <= 2 && top; dy++) for (int dx = -2; dx <= 2; dx++) if ((dx != 0 || dy != 0) && c[i + dy * w + dx] >= v) { top = false; break; }
                if (!top) continue;
                double Peak(float a, float b) { double d = a - 2 * v + b; return d < 0 ? Math.Clamp((a - b) / (2 * d), -0.5, 0.5) : 0; }
                (cells[y * Grid / h * Grid + x * Grid / w] ??= []).Add((v, x + Peak(c[i - 1], c[i + 1]), y + Peak(c[i - w], c[i + w])));
            }
        int per = Math.Max(1, wanted / (Grid * Grid));
        var chosen = cells.Where(l => l is not null).SelectMany(l => { l.Sort((a, b) => b.V.CompareTo(a.V)); return l.Select((p, rank) => (p, rank)); })
            .OrderBy(t => t.rank < per ? 0 : 1).ThenByDescending(t => t.p.V).Take(wanted);

        var soft = Art.Mean(Art.Mean(g, w, h, 2), w, h, 1);
        Span<float> d = stackalloc float[DescSize];
        foreach (var ((_, x, y), _) in chosen)
        {
            float mean = 0, norm = 0;
            for (int k = 0; k < DescSize; k++)
            {
                double px = Math.Clamp(x + (k % 8 - 3.5) * 5, 0, w - 1.001), py = Math.Clamp(y + (k / 8 - 3.5) * 5, 0, h - 1.001);
                int ix = (int)px, iy = (int)py, i = iy * w + ix;
                float fx = (float)(px - ix), fy = (float)(py - iy);
                mean += d[k] = (soft[i] * (1 - fx) + soft[i + 1] * fx) * (1 - fy) + (soft[i + w] * (1 - fx) + soft[i + w + 1] * fx) * fy;
            }
            mean /= DescSize;
            foreach (ref var v in d) { v -= mean; norm += v * v; }
            if (norm < 200) continue;
            norm = 1 / MathF.Sqrt(norm);
            foreach (var v in d) desc.Add(v * norm);
            at.Add(((x + 0.5) * scale - 0.5, (y + 0.5) * scale - 0.5));
        }
    }

    void MatchAll(CancellationToken ct)
    {
        var pairs = new List<(int, int)>();
        for (int a = 0; a < _shots.Length; a++) for (int b = a + 1; b < _shots.Length; b++) pairs.Add((a, b));
        Parallel.ForEach(pairs, new ParallelOptions { CancellationToken = ct }, p =>
        {
            var m = MatchPair(_shots[p.Item1], _shots[p.Item2]);
            if (m.Length >= 12) lock (_links) _links.Add(new(p.Item1, p.Item2, m));
        });
        _links.Sort((x, y) => (x.A, x.B).CompareTo((y.A, y.B)));
    }

    static (int, int)[] MatchPair(Shot a, Shot b)
    {
        int na = a.At.Length, nb = b.At.Length;
        var forward = Best(a, b, true);
        var back = Best(b, a, false);
        return Enumerable.Range(0, na).Where(i => forward[i] >= 0 && back[forward[i]] == i).Select(i => (i, forward[i])).ToArray();

        static int[] Best(Shot a, Shot b, bool distinct)
        {
            var o = new int[a.At.Length];
            int nb = b.At.Length;
            var dot = new float[nb];
            for (int i = 0; i < o.Length; i++)
            {
                var da = a.Desc.AsSpan(i * DescSize, DescSize);
                int best = -1;
                for (int j = 0; j < nb; j++) { dot[j] = Dot(da, b.Desc.AsSpan(j * DescSize, DescSize)); if (best < 0 || dot[j] > dot[best]) best = j; }
                o[i] = best;
                if (!distinct || best < 0) continue;
                float second = -1;
                for (int j = 0; j < nb; j++) if (dot[j] > second && Math.Abs(b.At[j].X - b.At[best].X) + Math.Abs(b.At[j].Y - b.At[best].Y) > 8) second = dot[j];
                if (1 - dot[best] > 0.6f * (1 - second) || dot[best] < 0.75f) o[i] = -1; // nicht eindeutig genug
            }
            return o;
        }

        static float Dot(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
        {
            var sum = Vector<float>.Zero;
            for (int i = 0; i < DescSize; i += Vector<float>.Count) sum += new Vector<float>(x[i..]) * new Vector<float>(y[i..]);
            return Vector.Sum(sum);
        }
    }

    // ---- Blickrichtungen ----

    static (double X, double Y, double Z) Ray(Shot s, double x, double y, double focal)
    {
        double f = focal * s.Long, a = (x - (s.W - 1) / 2.0) / f, b = (y - (s.H - 1) / 2.0) / f, n = 1 / Math.Sqrt(a * a + b * b + 1);
        return (a * n, b * n, n);
    }

    static (double X, double Y, double Z) Mul(double[] r, (double X, double Y, double Z) v) =>
        (r[0] * v.X + r[1] * v.Y + r[2] * v.Z, r[3] * v.X + r[4] * v.Y + r[5] * v.Z, r[6] * v.X + r[7] * v.Y + r[8] * v.Z);

    static double[] Mul(double[] a, double[] b)
    {
        var o = new double[9];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) o[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
        return o;
    }

    static double[] Turned(double[] r) => [r[0], r[3], r[6], r[1], r[4], r[7], r[2], r[5], r[8]];

    static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b) => (a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    static (double X, double Y, double Z) Unit((double X, double Y, double Z) a) { double n = 1 / Math.Sqrt(Dot(a, a) + 1e-300); return (a.X * n, a.Y * n, a.Z * n); }

    /// <summary>Drehung, die zwei Richtungen auf zwei andere abbildet.</summary>
    static double[] FromTwo((double X, double Y, double Z) a1, (double X, double Y, double Z) a2, (double X, double Y, double Z) b1, (double X, double Y, double Z) b2)
    {
        static double[] Frame((double X, double Y, double Z) p, (double X, double Y, double Z) q)
        {
            var x = Unit((p.X + q.X, p.Y + q.Y, p.Z + q.Z));
            var z = Unit(Cross(p, q));
            var y = Cross(z, x);
            return [x.X, y.X, z.X, x.Y, y.Y, z.Y, x.Z, y.Z, z.Z];
        }
        return Mul(Frame(b1, b2), Turned(Frame(a1, a2)));
    }

    /// <summary>Quadratischer Abstand in Punkten zwischen Vorhersage und gefundenem Partner.</summary>
    static double Error(Shot b, double[] r, (double X, double Y, double Z) ray, (double X, double Y) at, double focal)
    {
        var c = Mul(r, ray);
        if (c.Z <= 0.05) return 1e9;
        double f = focal * b.Long, x = f * c.X / c.Z + (b.W - 1) / 2.0 - at.X, y = f * c.Y / c.Z + (b.H - 1) / 2.0 - at.Y;
        return x * x + y * y;
    }

    (double Score, double[] R) Ransac(Link l, double focal, int rounds)
    {
        Shot a = _shots[l.A], b = _shots[l.B];
        var ra = l.All.Select(m => Ray(a, a.At[m.I].X, a.At[m.I].Y, focal)).ToArray();
        var rb = l.All.Select(m => Ray(b, b.At[m.J].X, b.At[m.J].Y, focal)).ToArray();
        var rnd = new Random(l.A * 100 + l.B);
        double best = -1;
        double[] result = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        double limit = Tolerance * Tolerance * 1.8;
        for (int k = 0; k < rounds; k++)
        {
            int i = rnd.Next(ra.Length), j = rnd.Next(ra.Length);
            double da = Dot(ra[i], ra[j]), db = Dot(rb[i], rb[j]);
            if (i == j || da > 0.9995 || Math.Abs(Math.Acos(Math.Min(1, da)) - Math.Acos(Math.Min(1, db))) > 0.03) continue;
            var r = FromTwo(ra[i], ra[j], rb[i], rb[j]);
            double score = 0;
            for (int m = 0; m < ra.Length; m++) { double e = Error(b, r, ra[m], b.At[l.All[m].J], focal); if (e < limit) score += 1 - e / limit; }
            if (score > best) { best = score; result = r; }
        }
        return (best, result);
    }

    bool FindFocal(CancellationToken ct)
    {
        // Die Paare mit den meisten Treffern verraten die gemeinsame Brennweite.
        var strong = _links.OrderByDescending(l => l.All.Length).Take(6).ToArray();
        var candidates = Enumerable.Range(0, 28).Select(i => 0.45 * Math.Pow(1.1, i)).ToArray();
        var score = new double[candidates.Length];
        Parallel.For(0, candidates.Length, new ParallelOptions { CancellationToken = ct }, i => score[i] = strong.Sum(l => Ransac(l, candidates[i], 500).Score));
        int best = Array.IndexOf(score, score.Max());
        _focal = candidates[best];
        Parallel.ForEach(_links, new ParallelOptions { CancellationToken = ct }, l =>
        {
            l.R = Ransac(l, _focal, 3000).R;
            Shot a = _shots[l.A], b = _shots[l.B];
            l.Good = l.All.Where(m => Error(b, l.R, Ray(a, a.At[m.I].X, a.At[m.I].Y, _focal), b.At[m.J], _focal) < Tolerance * Tolerance * 1.8).ToArray();
        });
        // Zufallstreffer aussortieren. Nicht strenger: Wer beim Fotografieren einen Schritt macht, hat oft nur ein Viertel passende Punkte.
        _links.RemoveAll(l => l.Good.Length < 10 + 0.12 * l.All.Length);
        return _links.Count > 0;
    }

    void Connect()
    {
        // Größte zusammenhängende Gruppe, verbunden über die verlässlichsten Paare
        var group = Enumerable.Range(0, _shots.Length).ToArray();
        var tree = new List<Link>();
        foreach (var l in _links.OrderByDescending(l => l.Good.Length))
        {
            int a = group[l.A], b = group[l.B];
            if (a == b) continue;
            tree.Add(l);
            for (int i = 0; i < group.Length; i++) if (group[i] == b) group[i] = a;
        }
        int main = group.GroupBy(g => g).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        Used = Enumerable.Range(0, group.Length).Where(i => group[i] == main).ToArray();
        _links.RemoveAll(l => group[l.A] != main);
        _shots[Used[0]].R = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        for (bool more = true; more;)
        {
            more = false;
            foreach (var l in tree)
            {
                Shot a = _shots[l.A], b = _shots[l.B];
                if (a.R is not null && b.R is null) { b.R = Mul(l.R, a.R); more = true; }
                else if (b.R is not null && a.R is null) { a.R = Mul(Turned(l.R), b.R); more = true; }
            }
        }
    }

    static double[] Small(double x, double y, double z)
    {
        double t = Math.Sqrt(x * x + y * y + z * z);
        if (t < 1e-12) return [1, -z, y, z, 1, -x, -y, x, 1];
        x /= t; y /= t; z /= t;
        double c = Math.Cos(t), s = Math.Sin(t), k = 1 - c;
        return [c + x * x * k, x * y * k - z * s, x * z * k + y * s, y * x * k + z * s, c + y * y * k, y * z * k - x * s, z * x * k - y * s, z * y * k + x * s, c + z * z * k];
    }

    /// <summary>Alle Drehungen und die Brennweite gemeinsam so verbessern, dass die Punkte am besten aufeinander liegen.</summary>
    void Adjust(CancellationToken ct)
    {
        var slot = new int[_shots.Length];
        Array.Fill(slot, -1);
        for (int i = 1; i < Used.Length; i++) slot[Used[i]] = (i - 1) * 3; // das erste Foto bleibt fest
        int n = Used.Length * 3 - 2;
        for (int pass = 0; pass < 3; pass++)
        {
            double damp = 1e-3, last = Cost(_focal, null);
            for (int round = 0; round < 25; round++)
            {
                ct.ThrowIfCancellationRequested();
                var h = new double[n, n];
                var g = new double[n];
                foreach (var l in _links) Add(l, h, g);
                g[n - 1] += 4 * Math.Log(_focal / 0.8); h[n - 1, n - 1] += 4; // schwacher Halt, falls die Fotos kaum etwas über die Brennweite sagen
                bool better = false;
                for (int attempt = 0; attempt < 6 && !better; attempt++, damp *= 6)
                {
                    var step = Solve(h, g, damp);
                    double focal = _focal * Math.Exp(Math.Clamp(-step[n - 1], -0.2, 0.2));
                    var turned = _shots.Select((s, i) => s.R is null || slot[i] < 0 ? s.R : Mul(Small(-step[slot[i]], -step[slot[i] + 1], -step[slot[i] + 2]), s.R)).ToArray();
                    double now = Cost(focal, turned);
                    if (now >= last) continue;
                    better = last - now > last * 1e-6;
                    last = now;
                    _focal = focal;
                    for (int i = 0; i < _shots.Length; i++) _shots[i].R = turned[i];
                    damp /= 40;
                    if (!better) attempt = 6;
                }
                if (!better) break;
            }
            // Mit der besseren Lösung neu entscheiden, welche Punktpaare stimmen
            foreach (var l in _links)
            {
                Shot a = _shots[l.A], b = _shots[l.B];
                var r = Mul(b.R!, Turned(a.R!));
                var good = l.All.Where(m => Error(b, r, Ray(a, a.At[m.I].X, a.At[m.I].Y, _focal), b.At[m.J], _focal) < Tolerance * Tolerance * (pass == 0 ? 4 : 2)).ToArray();
                if (good.Length >= 8) l.Good = good;
            }
        }

        double Cost(double focal, double[]?[]? rot)
        {
            double sum = 0;
            foreach (var l in _links)
            {
                Shot a = _shots[l.A], b = _shots[l.B];
                var r = Mul((rot?[l.B] ?? b.R)!, Turned((rot?[l.A] ?? a.R)!));
                foreach (var m in l.Good) { double e = Error(b, r, Ray(a, a.At[m.I].X, a.At[m.I].Y, focal), b.At[m.J], focal); sum += e < 4 ? e : 4 * Math.Sqrt(e) - 4; }
            }
            double k = Math.Log(focal / 0.8);
            return sum + 4 * k * k;
        }

        void Add(Link l, double[,] h, double[] g)
        {
            Shot a = _shots[l.A], b = _shots[l.B];
            var at = Turned(a.R!);
            const double E = 1e-5;
            // Spalten: Drehung A, Drehung B, Brennweite
            var rot = new double[8][];
            rot[7] = rot[6] = Mul(b.R!, at);
            for (int k = 0; k < 3; k++)
            {
                var d = Small(k == 0 ? E : 0, k == 1 ? E : 0, k == 2 ? E : 0);
                rot[k] = Mul(b.R!, Turned(Mul(d, a.R!)));
                rot[3 + k] = Mul(Mul(d, b.R!), at);
            }
            int[] col = [slot[l.A] < 0 ? -1 : slot[l.A], slot[l.A] < 0 ? -1 : slot[l.A] + 1, slot[l.A] < 0 ? -1 : slot[l.A] + 2,
                slot[l.B] < 0 ? -1 : slot[l.B], slot[l.B] < 0 ? -1 : slot[l.B] + 1, slot[l.B] < 0 ? -1 : slot[l.B] + 2, n - 1];
            var jx = new double[7];
            var jy = new double[7];
            foreach (var m in l.Good)
            {
                var (px, py) = Predict(rot[7], _focal);
                double ex = px - b.At[m.J].X, ey = py - b.At[m.J].Y, e = Math.Sqrt(ex * ex + ey * ey), w = e < 2 ? 1 : 2 / e;
                for (int k = 0; k < 7; k++) { var (qx, qy) = Predict(rot[k], k == 6 ? _focal * Math.Exp(E) : _focal); jx[k] = (qx - px) / E; jy[k] = (qy - py) / E; }
                for (int p = 0; p < 7; p++)
                {
                    if (col[p] < 0) continue;
                    g[col[p]] += w * (jx[p] * ex + jy[p] * ey);
                    for (int q = 0; q < 7; q++) if (col[q] >= 0) h[col[p], col[q]] += w * (jx[p] * jx[q] + jy[p] * jy[q]);
                }

                (double, double) Predict(double[] r, double focal)
                {
                    var c = Mul(r, Ray(a, a.At[m.I].X, a.At[m.I].Y, focal));
                    double f = focal * b.Long / Math.Max(0.05, c.Z);
                    return (f * c.X + (b.W - 1) / 2.0, f * c.Y + (b.H - 1) / 2.0);
                }
            }
        }
    }

    /// <summary>Löst (H + Dämpfung) x = g mit dem Gauß-Verfahren.</summary>
    static double[] Solve(double[,] h, double[] g, double damp)
    {
        int n = g.Length;
        var a = new double[n, n + 1];
        for (int i = 0; i < n; i++) { for (int j = 0; j < n; j++) a[i, j] = h[i, j]; a[i, i] += damp * h[i, i] + 1e-9; a[i, n] = g[i]; }
        for (int k = 0; k < n; k++)
        {
            int p = k;
            for (int i = k + 1; i < n; i++) if (Math.Abs(a[i, k]) > Math.Abs(a[p, k])) p = i;
            if (p != k) for (int j = k; j <= n; j++) (a[k, j], a[p, j]) = (a[p, j], a[k, j]);
            for (int i = k + 1; i < n; i++) { double f = a[i, k] / a[k, k]; if (f != 0) for (int j = k; j <= n; j++) a[i, j] -= f * a[k, j]; }
        }
        var x = new double[n];
        for (int i = n - 1; i >= 0; i--) { double s = a[i, n]; for (int j = i + 1; j < n; j++) s -= a[i, j] * x[j]; x[i] = s / a[i, i]; }
        return x;
    }

    /// <summary>Dreht die ganze Szene so, dass der Horizont gerade in der Mitte liegt.</summary>
    void Straighten()
    {
        var used = Used.Select(i => _shots[i].R!).ToArray();
        (double X, double Y, double Z) Sum(int row) { double x = 0, y = 0, z = 0; foreach (var r in used) { x += r[row * 3]; y += r[row * 3 + 1]; z += r[row * 3 + 2]; } return (x, y, z); }
        var down = Unit(Sum(1));
        // Senkrecht zu allen waagerechten Kameraachsen; das ist nur aussagekräftig, wenn die Kamera deutlich geschwenkt wurde.
        double spread = used.Max(r => used.Max(q => 1 - Math.Abs(r[0] * q[0] + r[1] * q[1] + r[2] * q[2])));
        if (spread > 0.03)
        {
            var m = new double[3, 3];
            foreach (var r in used) for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) m[i, j] += r[i] * r[j];
            var v = down;
            for (int k = 0; k < 60; k++) // Potenzverfahren auf der Inversen: kleinster Eigenwert
            {
                var x = Solve(m, [v.X, v.Y, v.Z], 1e-6);
                v = Unit((x[0], x[1], x[2]));
            }
            if (Dot(v, down) < 0) v = (-v.X, -v.Y, -v.Z);
            if (Dot(v, down) > 0.8) down = v;
        }
        var ahead = Sum(2);
        double along = Dot(ahead, down);
        ahead = (ahead.X - along * down.X, ahead.Y - along * down.Y, ahead.Z - along * down.Z);
        if (Dot(ahead, ahead) < 1e-4) ahead = Cross(Unit(Sum(0)), down); // voller Rundblick: jede Richtung ist recht
        ahead = Unit(ahead);
        var right = Cross(down, ahead);
        double[] back = [right.X, down.X, ahead.X, right.Y, down.Y, ahead.Y, right.Z, down.Z, ahead.Z];
        foreach (int i in Used) _shots[i].R = Mul(_shots[i].R!, back);
    }

    // ---- Projektion ----

    (double X, double Y, double Z) Direction(double u, double v) => _proj switch
    {
        Projection.Flat => (u, v, 1),
        Projection.Cylinder => (Math.Sin(u), v, Math.Cos(u)),
        _ => (Math.Cos(v) * Math.Sin(u), Math.Sin(v), Math.Cos(v) * Math.Cos(u)),
    };

    bool Measure()
    {
        double yaw0 = 9, yaw1 = -9, pitch0 = 9, pitch1 = -9;
        var points = new List<(double Yaw, double Pitch)>();
        foreach (int i in Used)
        {
            var s = _shots[i];
            var back = Turned(s.R!);
            double before = double.NaN;
            for (int k = 0; k < 160; k++)
            {
                double t = k % 40 / 40.0;
                var (x, y) = (k / 40) switch { 0 => (t, 0.0), 1 => (1.0, t), 2 => (1 - t, 1.0), _ => (0.0, 1 - t) };
                var d = Mul(back, Ray(s, x * (s.W - 1), y * (s.H - 1), _focal));
                double yaw = Math.Atan2(d.X, d.Z);
                if (Math.Abs(yaw - before) > Math.PI) { yaw0 = -Math.PI; yaw1 = Math.PI; } // reicht über die Rückseite
                before = yaw;
                points.Add((yaw, Math.Asin(Math.Clamp(d.Y, -1, 1))));
            }
        }
        foreach (var (yaw, pitch) in points) { yaw0 = Math.Min(yaw0, yaw); yaw1 = Math.Max(yaw1, yaw); pitch0 = Math.Min(pitch0, pitch); pitch1 = Math.Max(pitch1, pitch); }
        DegreesWide = (yaw1 - yaw0) * 180 / Math.PI;
        double high = Math.Max(Math.Abs(pitch0), Math.Abs(pitch1)), wide = Math.Max(Math.Abs(yaw0), Math.Abs(yaw1));
        // Schmale Bilder behalten gerade Linien, breite wie ein Rundbild auf einer Zylinderwand.
        _proj = wide < 0.75 && high < 0.75 ? Projection.Flat : high < 0.95 ? Projection.Cylinder : Projection.Sphere;
        _u0 = _v0 = double.MaxValue; _u1 = _v1 = double.MinValue;
        foreach (var (yaw, pitch) in points)
        {
            var (u, v) = _proj switch { Projection.Flat => (Math.Tan(yaw), Math.Tan(pitch) / Math.Cos(yaw)), Projection.Cylinder => (yaw, Math.Tan(pitch)), _ => (yaw, pitch) };
            _u0 = Math.Min(_u0, u); _u1 = Math.Max(_u1, u); _v0 = Math.Min(_v0, v); _v1 = Math.Max(_v1, v);
        }
        if (_proj != Projection.Flat) { _u0 = Math.Min(_u0, yaw0); _u1 = Math.Max(_u1, yaw1); }
        return _u1 - _u0 > 0.01 && _v1 - _v0 > 0.01 && double.IsFinite(_u1 + _v1);
    }

    /// <summary>Stelle im Foto (0–1) und Abstand zum Rand; Edge kleiner 0 = nicht im Foto.</summary>
    (double X, double Y, double Edge) Find(Shot s, (double X, double Y, double Z) d)
    {
        var c = Mul(s.R!, d);
        if (c.Z <= 1e-6) return (0, 0, -1);
        double f = _focal * s.Long, x = (f * c.X / c.Z + (s.W - 1) / 2.0) / (s.W - 1), y = (f * c.Y / c.Z + (s.H - 1) / 2.0) / (s.H - 1);
        return (x, y, Math.Min(Math.Min(x, 1 - x) * s.W, Math.Min(y, 1 - y) * s.H) / s.Long);
    }

    // ---- Helligkeit und Nähte ----

    void Prepare(CancellationToken ct)
    {
        double wide = _u1 - _u0, high = _v1 - _v0;
        _cell = Math.Max(wide, high) / 1100;
        _gw = Math.Max(2, (int)Math.Ceiling(wide / _cell)); _gh = Math.Max(2, (int)Math.Ceiling(high / _cell));
        int size = _gw * _gh, n = Used.Length;
        var color = new byte[n][];
        var edge = new float[n][];
        Parallel.For(0, n, new ParallelOptions { CancellationToken = ct }, k =>
        {
            var s = _shots[Used[k]];
            var c = color[k] = new byte[size * 3];
            var e = edge[k] = new float[size];
            for (int y = 0; y < _gh; y++)
                for (int x = 0; x < _gw; x++)
                {
                    int i = y * _gw + x;
                    var (px, py, ed) = Find(s, Direction(_u0 + (x + 0.5) * _cell, _v0 + (y + 0.5) * _cell));
                    e[i] = ed < 0 ? 0 : (float)ed + 1e-5f;
                    if (ed < 0) continue;
                    var (b, g, r) = Sample(s.Px, s.W, s.H, px * (s.W - 1), py * (s.H - 1));
                    c[i * 3] = (byte)b; c[i * 3 + 1] = (byte)g; c[i * 3 + 2] = (byte)r;
                }
        });
        MatchBrightness(color, edge);
        for (int k = 0; k < n; k++) for (int i = 0; i < size; i++) for (int ch = 0; ch < 3; ch++) color[k][i * 3 + ch] = (byte)Math.Min(255, color[k][i * 3 + ch] * _shots[Used[k]].Gain[ch] + 0.5);
        FindSeams(color, edge);

        int rad = Math.Max(2, (int)(_focal / 45 / _cell));
        _near = new uint[size];
        _wide = new float[n][];
        for (int k = 0; k < n; k++)
        {
            var m = new float[size];
            for (int i = 0; i < size; i++) m[i] = _label[i] == k ? 1 : 0;
            _wide[k] = Art.Mean(Art.Mean(m, _gw, _gh, rad), _gw, _gh, rad);
            for (int y = 0; y < _gh; y++)
                for (int x = 0; x < _gw; x++)
                    // Der Rand einer Zelle kann schon in einem Foto liegen, dessen Mitte es noch verfehlt.
                    if (_wide[k][y * _gw + x] > 0) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) _near[Math.Clamp(y + dy, 0, _gh - 1) * _gw + Math.Clamp(x + dx, 0, _gw - 1)] |= 1u << k;
        }
    }

    /// <summary>Ein Faktor je Foto und Farbe, sodass sich überlappende Stellen möglichst gleichen.</summary>
    void MatchBrightness(byte[][] color, float[][] edge)
    {
        int n = Used.Length;
        for (int ch = 0; ch < 3; ch++)
        {
            var h = new double[n, n];
            var g = new double[n];
            for (int a = 0; a < n; a++)
                for (int b = a + 1; b < n; b++)
                {
                    double sa = 0, sb = 0; int count = 0;
                    for (int i = 0; i < edge[a].Length; i++)
                    {
                        if (edge[a][i] <= 0 || edge[b][i] <= 0) continue;
                        int va = color[a][i * 3 + ch], vb = color[b][i * 3 + ch];
                        if (va is < 5 or > 250 || vb is < 5 or > 250) continue; // zugelaufen oder ausgebrannt
                        sa += va; sb += vb; count++;
                    }
                    if (count < 50) continue;
                    sa /= count; sb /= count;
                    double w = Math.Min(1, count / 5000.0) / 100;
                    h[a, a] += w * sa * sa; h[b, b] += w * sb * sb; h[a, b] -= w * sa * sb; h[b, a] -= w * sa * sb;
                }
            for (int a = 0; a < n; a++) { h[a, a] += 1; g[a] += 1; }
            var x = Solve(h, g, 0);
            double mean = x.Average();
            for (int a = 0; a < n; a++) _shots[Used[a]].Gain[ch] = Math.Clamp(x[a] / mean, 0.4, 2.5);
        }
    }

    void FindSeams(byte[][] color, float[][] edge)
    {
        int n = Used.Length, size = _gw * _gh;
        _label = new sbyte[size];
        Array.Fill(_label, (sbyte)-1);
        var view = Used.Select(i => { var r = _shots[i].R!; return (Yaw: Math.Atan2(r[6], r[8]), Pitch: Math.Asin(Math.Clamp(r[7], -1, 1))); }).ToArray();
        double yaws = view.Max(v => v.Yaw) - view.Min(v => v.Yaw), pitches = view.Max(v => v.Pitch) - view.Min(v => v.Pitch), field = Math.Atan(0.4 / _focal);
        bool row = pitches < field && _u1 - _u0 < 5.8, column = !row && yaws < field;
        if (!row && !column)
        {
            // Mehrere Reihen: jede Stelle aus dem Foto, in dem sie am weitesten vom Rand entfernt ist
            for (int i = 0; i < size; i++) { float best = 0; for (int k = 0; k < n; k++) if (edge[k][i] > best) { best = edge[k][i]; _label[i] = (sbyte)k; } }
            return;
        }
        // Eine Reihe: Foto für Foto anfügen, die Naht läuft dort, wo sich beide am wenigsten unterscheiden.
        int across = row ? _gw : _gh, along = row ? _gh : _gw, dx = row ? 1 : _gw, dy = row ? _gw : 1;
        foreach (int k in Enumerable.Range(0, n).OrderBy(k => row ? view[k].Yaw : view[k].Pitch))
        {
            var e = edge[k];
            var cost = new float[across * along];
            var from = new int[across * along];
            for (int y = 0; y < along; y++)
            {
                bool any = false;
                for (int x = 0; x < across; x++) { int i = y * dy + x * dx; if (_label[i] >= 0 && e[i] > 0) { any = true; break; } }
                for (int x = 0; x < across; x++)
                {
                    int i = y * dy + x * dx, l = _label[i];
                    float c = 0;
                    if (any)
                    {
                        c = 2000;
                        if (l >= 0 && e[i] > 0)
                        {
                            var o = color[l];
                            float d = Math.Abs(o[i * 3] - color[k][i * 3]) + Math.Abs(o[i * 3 + 1] - color[k][i * 3 + 1]) + Math.Abs(o[i * 3 + 2] - color[k][i * 3 + 2]);
                            // Leicht zur Mitte der Überlappung hin, dort sind beide Fotos am schärfsten
                            c = d + d * d / 60 + 1 + 12 * Math.Abs(edge[l][i] - e[i]) / (edge[l][i] + e[i]);
                        }
                    }
                    if (y > 0)
                    {
                        float best = float.MaxValue; int at = x;
                        for (int s = -2; s <= 2; s++) { int q = x + s; if (q < 0 || q >= across) continue; float v = cost[(y - 1) * across + q] + Math.Abs(s) * 1.5f; if (v < best) { best = v; at = q; } }
                        c += best; from[y * across + x] = at;
                    }
                    cost[y * across + x] = c;
                }
            }
            int path = 0;
            for (int x = 1; x < across; x++) if (cost[(along - 1) * across + x] < cost[(along - 1) * across + path]) path = x;
            for (int y = along - 1; y >= 0; y--)
            {
                for (int x = 0; x < across; x++) { int i = y * dy + x * dx; if (e[i] > 0 && (_label[i] < 0 || x >= path)) _label[i] = (sbyte)k; }
                path = from[y * across + path];
            }
        }
    }

    static (double B, double G, double R) Sample(byte[] px, int w, int h, double x, double y)
    {
        x = Math.Clamp(x, 0, w - 1); y = Math.Clamp(y, 0, h - 1);
        int ix = Math.Min((int)x, w - 2), iy = Math.Min((int)y, h - 2), i = (iy * w + ix) * 4, d = w * 4;
        double fx = x - ix, fy = y - iy, a = (1 - fx) * (1 - fy), b = fx * (1 - fy), c = (1 - fx) * fy, e = fx * fy;
        return (px[i] * a + px[i + 4] * b + px[i + d] * c + px[i + d + 4] * e, px[i + 1] * a + px[i + 5] * b + px[i + d + 1] * c + px[i + d + 5] * e, px[i + 2] * a + px[i + 6] * b + px[i + d + 2] * c + px[i + d + 6] * e);
    }

    // ---- Ausgabe ----

    /// <summary>Größtes Rechteck ohne leere Ecken, in Rasterzellen.</summary>
    Int32Rect Inner()
    {
        var height = new int[_gw];
        var best = new Int32Rect(0, 0, _gw, _gh);
        long area = 0;
        for (int y = 0; y < _gh; y++)
        {
            var stack = new Stack<int>();
            for (int x = 0; x <= _gw; x++)
            {
                if (x < _gw) height[x] = _label[y * _gw + x] >= 0 ? height[x] + 1 : 0;
                int h = x < _gw ? height[x] : 0;
                while (stack.Count > 0 && height[stack.Peek()] >= h)
                {
                    int tall = height[stack.Pop()], left = stack.Count > 0 ? stack.Peek() + 1 : 0;
                    if ((long)tall * (x - left) > area) { area = (long)tall * (x - left); best = new(left, y - tall + 1, x - left, tall); }
                }
                stack.Push(x);
            }
        }
        return best is { Width: > 6, Height: > 6 } ? new(best.X + 1, best.Y + 1, best.Width - 2, best.Height - 2) : best;
    }

    /// <summary>
    /// Rechnet das fertige Bild. load liefert Foto Nummer i mit höchstens so vielen Pixeln an der langen Seite, longSide ist die
    /// größte vorhandene Seite; ohne load genügen die kleinen Fotos (Vorschau).
    /// crop schneidet die schiefen Ränder ab, sonst bleiben sie weiß.
    /// </summary>
    public BitmapSource Render(int maxSide, long maxPixels, bool crop, Func<int, int, BitmapSource>? load = null, int longSide = 0, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        int n = Used.Length;
        var big = new (byte[] Px, int W, int H)[n];
        var cells = crop ? Inner() : new Int32Rect(0, 0, _gw, _gh);
        double u0 = _u0 + cells.X * _cell, v0 = _v0 + cells.Y * _cell, wide = cells.Width * _cell, high = cells.Height * _cell;
        // Alle Fotos liegen gleichzeitig im Speicher: zusammen höchstens etwa 1 GB.
        double side = load is null ? Used.Max(i => _shots[i].Long) : Math.Min(longSide, Math.Sqrt(250e6 / n * 4 / 3));
        double scale = Math.Min(_focal * side, Math.Min(maxSide / Math.Max(wide, high), Math.Sqrt(maxPixels / (wide * high))));
        int need = (int)Math.Ceiling(Math.Min(side, scale / _focal * 1.1)); // nicht größer laden, als das Ergebnis zeigt
        for (int k = 0; k < n; k++)
        {
            ct.ThrowIfCancellationRequested();
            var s = _shots[Used[k]];
            if (load is null) big[k] = (s.Px, s.W, s.H);
            else
            {
                progress?.Report($"Lade Foto {k + 1} von {n} …");
                var b = load(Used[k], need);
                big[k] = (Effects.Read(b).Data, b.PixelWidth, b.PixelHeight);
            }
        }
        int w = Math.Max(1, (int)(wide * scale)), h = Math.Max(1, (int)(high * scale)), done = 0;
        var o = new byte[w * h * 4];
        Parallel.For(0, h, new ParallelOptions { CancellationToken = ct }, y =>
        {
            Span<double> low = stackalloc double[3], fine = stackalloc double[3];
            for (int x = 0; x < w; x++)
            {
                double u = u0 + (x + 0.5) / scale, v = v0 + (y + 0.5) / scale, gx = (u - _u0) / _cell - 0.5, gy = (v - _v0) / _cell - 0.5;
                int cx = Math.Clamp((int)Math.Round(gx), 0, _gw - 1), cy = Math.Clamp((int)Math.Round(gy), 0, _gh - 1), t = (y * w + x) * 4;
                uint near = _near[cy * _gw + cx];
                o[t] = o[t + 1] = o[t + 2] = o[t + 3] = 255;
                if (near == 0) continue;
                int ix = Math.Clamp((int)Math.Floor(gx), 0, _gw - 2), iy = Math.Clamp((int)Math.Floor(gy), 0, _gh - 2), g = iy * _gw + ix;
                double fx = Math.Clamp(gx - ix, 0, 1), fy = Math.Clamp(gy - iy, 0, 1), a = (1 - fx) * (1 - fy), b = fx * (1 - fy), c = (1 - fx) * fy, e = fx * fy;
                var d = Direction(u, v);
                double lowSum = 0, fineSum = 0;
                low.Clear(); fine.Clear();
                for (int k = 0; k < n; k++)
                {
                    if ((near >> k & 1) == 0) continue;
                    var s = _shots[Used[k]];
                    var (px, py, edge) = Find(s, d);
                    if (edge < 0) continue;
                    // Helligkeitsverläufe gehen breit ineinander über, Einzelheiten kommen nur aus einem Foto.
                    var m = _wide[k];
                    double wl = (m[g] * a + m[g + 1] * b + m[g + _gw] * c + m[g + _gw + 1] * e) * Math.Min(1, edge * 25) + 1e-6;
                    double wf = (_label[g] == k ? a : 0) + (_label[g + 1] == k ? b : 0) + (_label[g + _gw] == k ? c : 0) + (_label[g + _gw + 1] == k ? e : 0) + 1e-6;
                    var l = Sample(s.Low, s.W, s.H, px * (s.W - 1), py * (s.H - 1));
                    low[0] += l.B * s.Gain[0] * wl; low[1] += l.G * s.Gain[1] * wl; low[2] += l.R * s.Gain[2] * wl; lowSum += wl;
                    if (wf < 1e-3 && fineSum > 1e-3) continue;
                    var (data, bw, bh) = big[k];
                    var q = Sample(data, bw, bh, px * (bw - 1), py * (bh - 1));
                    fine[0] += (q.B - l.B) * s.Gain[0] * wf; fine[1] += (q.G - l.G) * s.Gain[1] * wf; fine[2] += (q.R - l.R) * s.Gain[2] * wf; fineSum += wf;
                }
                if (lowSum == 0) continue;
                for (int ch = 0; ch < 3; ch++) o[t + ch] = (byte)Math.Clamp(low[ch] / lowSum + fine[ch] / fineSum + 0.5, 0, 255);
            }
            int finished = Interlocked.Increment(ref done);
            if (finished % 200 == 0) progress?.Report($"Setze zusammen … {finished * 100L / h} %");
        });
        return Effects.Write(w, h, o, w * 4);
    }

    internal double FocalForTest => _focal;
    internal string InfoForTest => $"{Used.Length}/{Count} Fotos, Brennweite {_focal:0.00}, {DegreesWide:0}°, {_proj}, Paare {string.Join(" ", _links.Select(l => $"{l.A + 1}-{l.B + 1}:{l.Good.Length}/{l.All.Length}"))}";
}
