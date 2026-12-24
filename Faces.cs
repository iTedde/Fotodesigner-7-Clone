using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Vector = System.Numerics.Vector;

namespace FotoStudio;

/// <summary>Ein gefundenes Gesicht: Lage im Foto (0–1), Breite in Punkten, Merkmale zum Vergleichen.</summary>
public sealed record FoundFace(Rect Box, double Pixels, float Score, sbyte[] Code);

/// <summary>
/// Findet und vergleicht Gesichter. Rechnet nur auf diesem PC, nichts wird übertragen.
/// Modelle: YuNet (MIT) zum Finden, SFace (Apache 2.0) zum Vergleichen, siehe Ordner Modelle.
/// </summary>
public sealed class FaceEngine : IDisposable
{
    public const int LoadPx = 1600, CodeSize = 128;
    const float MinScore = 0.8f;
    const double MinPixels = 36; // kleinere Gesichter lassen sich nicht verlässlich vergleichen

    readonly InferenceSession _find, _code;
    static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Modelle");

    public FaceEngine(string? dir = null)
    {
        OrtEnv.Instance().DisableTelemetryEvents();
        // Mehrere Fotos laufen nebeneinander, deshalb je Foto nur ein Rechenkern.
        using var o = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        _find = new(Path.Combine(dir ?? Dir, "face_detection_yunet_2026may.onnx"), o);
        _code = new(Path.Combine(dir ?? Dir, "face_recognition_sface_2021dec.onnx"), o);
    }

    public void Dispose() { _find.Dispose(); _code.Dispose(); }

    readonly record struct Hit(double X, double Y, double W, double H, float Score, double[] Marks);

    /// <summary>Foto am besten mit LoadPx geladen und richtig herum gedreht.</summary>
    public List<FoundFace> Find(BitmapSource photo)
    {
        int w = photo.PixelWidth, h = photo.PixelHeight;
        if (w < 40 || h < 40) return [];
        var px = Effects.Read(photo).Data;
        var hits = Detect(px, w, h, 1);
        // Das Modell kennt Gesichter bis etwa 300 Punkte; größere erst im verkleinerten Foto.
        double k = 420.0 / Math.Max(w, h);
        if (k < 0.8)
        {
            int sw = Math.Max(1, (int)(w * k)), sh = Math.Max(1, (int)(h * k));
            hits.AddRange(Detect(Shrink(px, w, h, sw, sh), sw, sh, (double)w / sw));
        }
        var found = new List<FoundFace>();
        foreach (var f in Distinct(hits))
        {
            if (Math.Min(f.W, f.H) < MinPixels) continue;
            double x0 = Math.Clamp(f.X / w, 0, 1), y0 = Math.Clamp(f.Y / h, 0, 1), x1 = Math.Clamp((f.X + f.W) / w, 0, 1), y1 = Math.Clamp((f.Y + f.H) / h, 0, 1);
            if (x1 <= x0 || y1 <= y0) continue;
            found.Add(new(new(x0, y0, x1 - x0, y1 - y0), Math.Min(f.W, f.H), f.Score, Describe(px, w, h, f.Marks)));
        }
        return found;
    }

    List<Hit> Detect(byte[] px, int w, int h, double back)
    {
        int tw = (w + 31) / 32 * 32, th = (h + 31) / 32 * 32, plane = tw * th;
        var input = new DenseTensor<float>([1, 3, th, tw]);
        var s = input.Buffer.Span;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4, t = y * tw + x;
                s[t] = px[i]; s[plane + t] = px[i + 1]; s[2 * plane + t] = px[i + 2];
            }
        using var r = _find.Run([NamedOnnxValue.CreateFromTensor(_find.InputNames[0], input)]);
        var o = r.ToDictionary(v => v.Name, v => ((DenseTensor<float>)v.AsTensor<float>()).Buffer);
        var hits = new List<Hit>();
        foreach (int step in new[] { 8, 16, 32 })
        {
            var cls = o[$"cls_{step}"].Span; var obj = o[$"obj_{step}"].Span; var box = o[$"bbox_{step}"].Span; var kps = o[$"kps_{step}"].Span;
            int cols = tw / step;
            for (int i = 0; i < cls.Length; i++)
            {
                float score = MathF.Sqrt(Math.Clamp(cls[i], 0, 1) * Math.Clamp(obj[i], 0, 1));
                if (score < MinScore) continue;
                int c = i % cols, row = i / cols;
                double bw = Math.Exp(box[i * 4 + 2]) * step, bh = Math.Exp(box[i * 4 + 3]) * step;
                var marks = new double[10];
                for (int k = 0; k < 5; k++) { marks[k * 2] = (kps[i * 10 + k * 2] + c) * step * back; marks[k * 2 + 1] = (kps[i * 10 + k * 2 + 1] + row) * step * back; }
                hits.Add(new(((c + box[i * 4]) * step - bw / 2) * back, ((row + box[i * 4 + 1]) * step - bh / 2) * back, bw * back, bh * back, score, marks));
            }
        }
        return Distinct(hits);
    }

    static List<Hit> Distinct(List<Hit> hits)
    {
        var keep = new List<Hit>();
        foreach (var a in hits.OrderByDescending(h => h.Score))
        {
            bool twice = keep.Any(b =>
            {
                double iw = Math.Min(a.X + a.W, b.X + b.W) - Math.Max(a.X, b.X), ih = Math.Min(a.Y + a.H, b.Y + b.H) - Math.Max(a.Y, b.Y);
                return iw > 0 && ih > 0 && iw * ih > 0.3 * (a.W * a.H + b.W * b.H - iw * ih);
            });
            if (!twice) keep.Add(a);
        }
        return keep;
    }

    static byte[] Shrink(byte[] px, int w, int h, int sw, int sh)
    {
        var o = new byte[sw * sh * 4];
        for (int y = 0; y < sh; y++)
        {
            int y0 = (int)((long)y * h / sh), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * h / sh));
            for (int x = 0; x < sw; x++)
            {
                int x0 = (int)((long)x * w / sw), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * w / sw)), b = 0, g = 0, r = 0, n = (x1 - x0) * (y1 - y0);
                for (int v = y0; v < y1; v++) for (int u = x0; u < x1; u++) { int i = (v * w + u) * 4; b += px[i]; g += px[i + 1]; r += px[i + 2]; }
                int t = (y * sw + x) * 4;
                o[t] = (byte)(b / n); o[t + 1] = (byte)(g / n); o[t + 2] = (byte)(r / n); o[t + 3] = 255;
            }
        }
        return o;
    }

    // Lage von Augen, Nase und Mundwinkeln, auf die das Modell eingelernt ist (112 x 112 Punkte)
    static readonly double[] Normal = [38.2946, 51.6963, 73.5318, 51.5014, 56.0252, 71.7366, 41.5493, 92.3655, 70.7299, 92.2041];

    /// <summary>Dreht und skaliert das Gesicht in die Normallage und berechnet seine Merkmale.</summary>
    sbyte[] Describe(byte[] px, int w, int h, double[] m)
    {
        double mx = 0, my = 0, nx = 0, ny = 0;
        for (int i = 0; i < 10; i += 2) { mx += m[i] / 5; my += m[i + 1] / 5; nx += Normal[i] / 5; ny += Normal[i + 1] / 5; }
        double a = 0, b = 0, size = 1e-9;
        for (int i = 0; i < 10; i += 2)
        {
            // Von der Normallage zurück ins Foto
            double px0 = Normal[i] - nx, py0 = Normal[i + 1] - ny, qx = m[i] - mx, qy = m[i + 1] - my;
            a += px0 * qx + py0 * qy; b += px0 * qy - py0 * qx; size += px0 * px0 + py0 * py0;
        }
        a /= size; b /= size;
        int fine = Math.Clamp((int)Math.Ceiling(Math.Sqrt(a * a + b * b)), 1, 8); // große Gesichter mitteln statt Punkte auslassen
        var input = new DenseTensor<float>([1, 3, 112, 112]);
        var s = input.Buffer.Span;
        for (int y = 0; y < 112; y++)
            for (int x = 0; x < 112; x++)
            {
                double sb = 0, sg = 0, sr = 0;
                for (int v = 0; v < fine; v++)
                    for (int u = 0; u < fine; u++)
                    {
                        double dx = x + (u + 0.5) / fine - 0.5 - nx, dy = y + (v + 0.5) / fine - 0.5 - ny, fx = a * dx - b * dy + mx, fy = b * dx + a * dy + my;
                        if (fx < 0 || fy < 0 || fx > w - 1 || fy > h - 1) continue; // außerhalb schwarz, wie beim Einlernen
                        int ix = Math.Min((int)fx, w - 2), iy = Math.Min((int)fy, h - 2), i = (iy * w + ix) * 4, d = w * 4;
                        double tx = fx - ix, ty = fy - iy, p = (1 - tx) * (1 - ty), q = tx * (1 - ty), r = (1 - tx) * ty, e = tx * ty;
                        sb += px[i] * p + px[i + 4] * q + px[i + d] * r + px[i + d + 4] * e;
                        sg += px[i + 1] * p + px[i + 5] * q + px[i + d + 1] * r + px[i + d + 5] * e;
                        sr += px[i + 2] * p + px[i + 6] * q + px[i + d + 2] * r + px[i + d + 6] * e;
                    }
                int t = y * 112 + x, n = fine * fine;
                s[t] = (float)(sr / n); s[12544 + t] = (float)(sg / n); s[25088 + t] = (float)(sb / n);
            }
        using var res = _code.Run([NamedOnnxValue.CreateFromTensor(_code.InputNames[0], input)]);
        var raw = res[0].AsEnumerable<float>().ToArray();
        return Pack(raw);
    }

    /// <summary>Auf Länge 1 gebracht und in 128 Bytes verkleinert.</summary>
    public static sbyte[] Pack(ReadOnlySpan<float> v)
    {
        float n = 0;
        foreach (var x in v) n += x * x;
        n = 400 / MathF.Sqrt(n + 1e-12f);
        var o = new sbyte[v.Length];
        for (int i = 0; i < o.Length; i++) o[i] = (sbyte)Math.Clamp(MathF.Round(v[i] * n), -127, 127);
        return o;
    }

    /// <summary>Ähnlichkeit: 1 = gleich, um 0 = verschieden.</summary>
    public static float Alike(sbyte[] a, sbyte[] b) => Dot(a, b) / MathF.Sqrt((float)Dot(a, a) * Dot(b, b) + 1);

    public static int Dot(sbyte[] a, sbyte[] b)
    {
        var sum = Vector<int>.Zero;
        int n = Vector<sbyte>.Count;
        for (int i = 0; i + n <= a.Length; i += n)
        {
            Vector.Widen(new Vector<sbyte>(a, i), out var a0, out var a1);
            Vector.Widen(new Vector<sbyte>(b, i), out var b0, out var b1);
            Vector.Widen(a0 * b0, out var p, out var q);
            Vector.Widen(a1 * b1, out var r, out var s);
            sum += p + q + r + s;
        }
        return Vector.Sum(sum);
    }
}
