using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace FotoStudio;

/// <summary>Text oder eingefügtes Bild über dem Hintergrund. Unveränderlich, dadurch genügt für Rückgängig der alte Stand der Liste.</summary>
public record LayerData
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Text { get; init; } = "";
    public string Font { get; init; } = "Segoe UI";
    public double Size { get; init; } = 48;
    public bool Bold { get; init; } = true;
    public bool Shadow { get; init; } = true;
    public Color Color { get; init; } = Colors.White;
    public double X { get; init; }
    public double Y { get; init; }
    public double Opacity { get; init; } = 1;
    public bool Visible { get; init; } = true;
    /// <summary>Bildebene: Breite in Bildpunkten des Dokuments.</summary>
    public double Width { get; init; }
    public string ImageName { get; init; } = "";
    [JsonIgnore] public BitmapSource? Image { get; init; }

    [JsonIgnore] public string Title => Image is null ? $"Text: {Text.ReplaceLineEndings(" ")}" : $"Bild: {ImageName}";

    public FrameworkElement Build()
    {
        FrameworkElement e = Image is not null
            ? new Image { Source = Image, Width = Width, Stretch = Stretch.Uniform }
            : new TextBlock { Text = Text, FontFamily = new FontFamily(Font), FontSize = Size, FontWeight = Bold ? FontWeights.Bold : FontWeights.Normal, Foreground = new SolidColorBrush(Color) };
        if (Image is not null) RenderOptions.SetBitmapScalingMode(e, BitmapScalingMode.HighQuality);
        else if (Shadow) e.Effect = new DropShadowEffect { BlurRadius = Size / 8, ShadowDepth = Size / 20, Opacity = 0.8 };
        e.Opacity = Opacity;
        e.Visibility = Visible ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetLeft(e, X);
        Canvas.SetTop(e, Y);
        return e;
    }

    public Size Measure()
    {
        var e = Build();
        e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return e.DesiredSize;
    }
}

public enum BrushKind { Paint, Clone, Lighten, Darken, Blur, Sharpen }

/// <summary>Inhalt des Editors: Hintergrundpixel (BGRA), Auswahl, Ebenen und Rückgängig. Die Datei auf der Platte ist nie beteiligt.</summary>
public sealed class EditorDoc
{
    record Step(string Name, Action Swap, long Bytes, string? Merge);
    const long UndoBudget = 1L << 30; // 1 GB; ältere Schritte fallen dann weg

    readonly List<Step> _undo = [], _redo = [];

    public int W { get; private set; }
    public int H { get; private set; }
    public byte[] Px { get; private set; }
    /// <summary>Auswahl 0–255 je Bildpunkt; null = alles.</summary>
    public byte[]? Mask { get; private set; }
    public LayerData[] Layers { get; private set; } = [];
    public bool Dirty { get; set; }

    public event Action<Int32Rect>? PixelsChanged;
    public event Action? Replaced, LayersChanged, MaskChanged;

    public EditorDoc(BitmapSource img)
    {
        (Px, _) = Effects.Read(img);
        W = img.PixelWidth;
        H = img.PixelHeight;
    }

    int Stride => W * 4;
    public BitmapSource ToBitmap() => Effects.Write(W, H, Px, Stride);

    // ---- Rückgängig ----

    public string? UndoName => _undo.LastOrDefault()?.Name;
    public string? RedoName => _redo.LastOrDefault()?.Name;

    void Push(Step s)
    {
        _undo.Add(s);
        _redo.Clear();
        Dirty = true;
        long sum = 0;
        for (int i = _undo.Count - 1; i >= 0; i--)
        {
            sum += _undo[i].Bytes;
            if (sum > UndoBudget && i < _undo.Count - 1) { _undo.RemoveRange(0, i + 1); break; }
        }
    }

    public string? Undo() => Shift(_undo, _redo);
    public string? Redo() => Shift(_redo, _undo);

    string? Shift(List<Step> from, List<Step> to)
    {
        if (from.Count == 0) return null;
        var s = from[^1];
        from.RemoveAt(from.Count - 1);
        s.Swap(); // Tausch mit dem gemerkten Stand, deshalb in beide Richtungen gleich
        to.Add(s with { Merge = null });
        Dirty = true;
        return s.Name;
    }

    /// <summary>Ersetzt das ganze Bild. Bei neuer Größe entfällt die Auswahl.</summary>
    public void Replace(string name, byte[] px, int w, int h, LayerData[]? layers = null)
    {
        var (p, pw, ph, l) = (px, w, h, layers ?? Layers);
        void Swap()
        {
            (Px, p) = (p, Px); (W, pw) = (pw, W); (H, ph) = (ph, H); (Layers, l) = (l, Layers);
            if (pw != W || ph != H) SetMask(null);
            Replaced?.Invoke();
            LayersChanged?.Invoke();
        }
        Swap();
        Push(new(name, Swap, p.LongLength, null));
    }

    void PushRegion(string name, byte[] before, Int32Rect r)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        var saved = new byte[r.Width * r.Height * 4];
        for (int y = 0; y < r.Height; y++) Buffer.BlockCopy(before, (r.Y + y) * Stride + r.X * 4, saved, y * r.Width * 4, r.Width * 4);
        void Swap()
        {
            var row = new byte[r.Width * 4];
            for (int y = 0; y < r.Height; y++)
            {
                int at = (r.Y + y) * Stride + r.X * 4, s = y * row.Length;
                Buffer.BlockCopy(Px, at, row, 0, row.Length);
                Buffer.BlockCopy(saved, s, Px, at, row.Length);
                Buffer.BlockCopy(row, 0, saved, s, row.Length);
            }
            PixelsChanged?.Invoke(r);
        }
        Push(new(name, Swap, saved.LongLength, null));
    }

    // ---- Ebenen ----

    /// <summary>merge fasst aufeinanderfolgende Änderungen desselben Reglers zu einem Rückgängig-Schritt zusammen.</summary>
    public void SetLayers(string name, IEnumerable<LayerData> next, string? merge = null)
    {
        var l = next.ToArray();
        if (merge is not null && _undo.LastOrDefault()?.Merge == merge) { Layers = l; Dirty = true; LayersChanged?.Invoke(); return; }
        void Swap() { (Layers, l) = (l, Layers); LayersChanged?.Invoke(); }
        Swap();
        Push(new(name, Swap, 0, merge));
    }

    public void UpdateLayer(string name, Guid id, Func<LayerData, LayerData> change, string? merge = null) =>
        SetLayers(name, Layers.Select(l => l.Id == id ? change(l) : l), merge);

    // ---- Ganze Bilder umrechnen ----

    /// <summary>Wendet eine Bildfunktion an; mit Auswahl nur dort. Rechnet auf einer Kopie und darf im Hintergrund laufen.</summary>
    public byte[] Filter(Func<BitmapSource, BitmapSource> f)
    {
        var (d, _) = Effects.Read(f(ToBitmap()));
        if (Mask is { } m) Blend(Px, d, m);
        return d;
    }

    public static void Blend(byte[] before, byte[] after, byte[] mask) => Parallel.For(0, mask.Length / 4096 + 1, block =>
    {
        for (int i = block * 4096, end = Math.Min(mask.Length, i + 4096); i < end; i++)
        {
            int a = mask[i];
            if (a == 255) continue;
            for (int c = i * 4; c < i * 4 + 4; c++) after[c] = (byte)((after[c] * a + before[c] * (255 - a) + 127) / 255);
        }
    });

    public void Crop(Int32Rect r)
    {
        var d = new byte[r.Width * r.Height * 4];
        for (int y = 0; y < r.Height; y++) Buffer.BlockCopy(Px, (r.Y + y) * Stride + r.X * 4, d, y * r.Width * 4, r.Width * 4);
        Replace("Zuschneiden", d, r.Width, r.Height, Layers.Select(l => l with { X = l.X - r.X, Y = l.Y - r.Y }).ToArray());
    }

    public void Straighten(double degrees)
    {
        var img = new PhotoEdit { Angle = degrees }.Apply(ToBitmap());
        double dx = (W - img.PixelWidth) / 2.0, dy = (H - img.PixelHeight) / 2.0;
        Replace("Horizont ausrichten", Effects.Read(img).Data, img.PixelWidth, img.PixelHeight, Layers.Select(l => l with { X = l.X - dx, Y = l.Y - dy }).ToArray());
    }

    public void Turn(int degrees)
    {
        int w = W, h = H;
        var img = Images.Rotate(ToBitmap(), degrees);
        Replace("Drehen", Effects.Read(img).Data, img.PixelWidth, img.PixelHeight, Layers.Select(l =>
        {
            var s = l.Measure(); // Ebenen bleiben aufrecht und wandern mit ihrer Mitte
            double cx = l.X + s.Width / 2, cy = l.Y + s.Height / 2;
            var (nx, ny) = ((degrees % 360 + 360) % 360) switch { 90 => (h - cy, cx), 180 => (w - cx, h - cy), 270 => (cy, w - cx), _ => (cx, cy) };
            return l with { X = nx - s.Width / 2, Y = ny - s.Height / 2 };
        }).ToArray());
    }

    public void Mirror()
    {
        var img = new TransformedBitmap(ToBitmap(), new ScaleTransform(-1, 1));
        Replace("Spiegeln", Effects.Read(img).Data, W, H, Layers);
    }

    public void Resize(int w, int h)
    {
        double sx = (double)w / W, sy = (double)h / H;
        BitmapSource img = new TransformedBitmap(ToBitmap(), new ScaleTransform(sx, sy));
        Replace("Größe ändern", Effects.Read(img).Data, img.PixelWidth, img.PixelHeight,
            Layers.Select(l => l with { X = l.X * sx, Y = l.Y * sy, Size = l.Size * sx, Width = l.Width * sx }).ToArray());
    }

    // ---- Auswahl ----

    public void SetMask(byte[]? m)
    {
        if (m is null && Mask is null) return;
        Mask = m;
        MaskChanged?.Invoke();
    }

    public byte[] RectMask(Int32Rect r)
    {
        var m = new byte[W * H];
        for (int y = r.Y; y < r.Y + r.Height; y++) Array.Fill(m, (byte)255, y * W + r.X, r.Width);
        return m;
    }

    /// <summary>Zauberstab: zusammenhängende Fläche ähnlicher Farbe. tolerance 0–100.</summary>
    public byte[] WandMask(int x, int y, double tolerance)
    {
        var m = new byte[W * H];
        int s = (y * W + x) * 4, limit = (int)(tolerance * 1.6);
        int b0 = Px[s], g0 = Px[s + 1], r0 = Px[s + 2];
        bool Hit(int i) => m[i] == 0 && Math.Abs(Px[i * 4] - b0) <= limit && Math.Abs(Px[i * 4 + 1] - g0) <= limit && Math.Abs(Px[i * 4 + 2] - r0) <= limit;
        var todo = new Stack<int>([y * W + x]);
        while (todo.TryPop(out int i))
        {
            if (!Hit(i)) continue;
            int row = i / W * W, left = i, right = i;
            while (left > row && Hit(left - 1)) left--;
            while (right < row + W - 1 && Hit(right + 1)) right++;
            Array.Fill(m, (byte)255, left, right - left + 1);
            foreach (int off in new[] { -W, W })
            {
                if (row + off < 0 || row + off >= m.Length) continue;
                for (int k = left; k <= right; k++)
                    if (Hit(k + off) && (k == right || !Hit(k + off + 1))) todo.Push(k + off); // je Abschnitt ein Startpunkt
            }
        }
        return m;
    }

    /// <summary>mode: 0 neu, 1 hinzufügen, 2 abziehen. feather = weiche Kante in Bildpunkten.</summary>
    public void Select(byte[] shape, int mode, int feather)
    {
        if (feather > 0) shape = Soften(shape, feather);
        if (mode != 0 && (Mask is not null || mode == 2))
        {
            var old = Mask;
            for (int i = 0; i < shape.Length; i++)
            {
                byte o = old?[i] ?? 255;
                shape[i] = mode == 1 ? Math.Max(o, shape[i]) : Math.Min(o, (byte)(255 - shape[i]));
            }
        }
        SetMask(shape.Any(v => v > 0) ? shape : null);
    }

    public void InvertMask()
    {
        if (Mask is null) return;
        var m = Array.ConvertAll(Mask, v => (byte)(255 - v));
        SetMask(m.Any(v => v > 0) ? m : null);
    }

    byte[] Soften(byte[] m, int rad)
    {
        for (int pass = 0; pass < 2; pass++) { m = Pass(m, W, H, 1, W); m = Pass(m, H, W, W, 1); }
        return m;

        byte[] Pass(byte[] s, int len, int lines, int step, int lineStep)
        {
            var o = new byte[s.Length];
            Parallel.For(0, lines, line =>
            {
                int start = line * lineStep, sum = 0;
                int At(int i) => s[start + Math.Clamp(i, 0, len - 1) * step];
                for (int i = -rad; i <= rad; i++) sum += At(i);
                for (int i = 0; i < len; i++) { o[start + i * step] = (byte)(sum / (2 * rad + 1)); sum += At(i + rad + 1) - At(i - rad); }
            });
            return o;
        }
    }

    // ---- Pinsel ----

    /// <summary>
    /// Ein Pinselstrich. Gerechnet wird immer vom Stand vor dem Strich aus: mehrfaches Überstreichen
    /// verstärkt die Wirkung nicht, und der Klonpinsel kopiert nie sein eigenes Ergebnis.
    /// </summary>
    public sealed class Stroke
    {
        readonly EditorDoc _d;
        readonly byte[] _before, _cover;
        readonly BrushKind _kind;
        readonly double _radius, _hard, _strength;
        readonly Color _color;
        readonly int _dx, _dy, _kernel;
        Point? _last;
        int _x0 = int.MaxValue, _y0 = int.MaxValue, _x1 = -1, _y1 = -1;

        /// <summary>strength und hardness 0–1; offset zeigt beim Klonen vom Ziel zur Quelle.</summary>
        public Stroke(EditorDoc doc, BrushKind kind, double radius, double hardness, double strength, Color color = default, Vector offset = default)
        {
            _d = doc; _kind = kind; _radius = Math.Max(0.7, radius); _hard = Math.Clamp(hardness, 0, 0.98); _strength = strength; _color = color;
            _dx = (int)Math.Round(offset.X); _dy = (int)Math.Round(offset.Y);
            _kernel = Math.Clamp(doc.W / 700, 1, 8);
            _before = (byte[])doc.Px.Clone();
            _cover = new byte[doc.W * doc.H];
        }

        public void To(Point p)
        {
            if (_last is not { } a) Dab(p);
            else
            {
                double len = (p - a).Length, step = Math.Max(0.5, _radius / 4);
                if (len < step) return;
                for (double t = step; t <= len; t += step) Dab(a + (p - a) * (t / len));
                p = a + (p - a) * (Math.Floor(len / step) * step / len);
            }
            _last = p;
        }

        void Dab(Point c)
        {
            int x0 = Math.Max(0, (int)(c.X - _radius)), x1 = Math.Min(_d.W - 1, (int)(c.X + _radius + 1)), y0 = Math.Max(0, (int)(c.Y - _radius)), y1 = Math.Min(_d.H - 1, (int)(c.Y + _radius + 1));
            if (x0 > x1 || y0 > y1) return;
            Parallel.For(y0, y1 + 1, y =>
            {
                for (int x = x0; x <= x1; x++)
                {
                    double dist = Math.Sqrt((x + 0.5 - c.X) * (x + 0.5 - c.X) + (y + 0.5 - c.Y) * (y + 0.5 - c.Y)) / _radius;
                    if (dist >= 1) continue;
                    double a = dist <= _hard ? 1 : (1 - dist) / (1 - _hard);
                    int i = y * _d.W + x;
                    byte cover = (byte)(a * _strength * (_d.Mask?[i] ?? 255));
                    if (cover <= _cover[i]) continue;
                    _cover[i] = cover;
                    Apply(x, y, i * 4, cover / 255.0);
                }
            });
            _x0 = Math.Min(_x0, x0); _y0 = Math.Min(_y0, y0); _x1 = Math.Max(_x1, x1); _y1 = Math.Max(_y1, y1);
            _d.PixelsChanged?.Invoke(new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
        }

        void Apply(int x, int y, int i, double a)
        {
            double b = _before[i], g = _before[i + 1], r = _before[i + 2];
            switch (_kind)
            {
                case BrushKind.Paint: b = _color.B; g = _color.G; r = _color.R; break;
                case BrushKind.Clone:
                    int sx = x + _dx, sy = y + _dy;
                    if (sx < 0 || sy < 0 || sx >= _d.W || sy >= _d.H) return;
                    int s = (sy * _d.W + sx) * 4;
                    b = _before[s]; g = _before[s + 1]; r = _before[s + 2];
                    break;
                case BrushKind.Lighten: b = 255 - (255 - b) * 0.45; g = 255 - (255 - g) * 0.45; r = 255 - (255 - r) * 0.45; break;
                case BrushKind.Darken: b *= 0.45; g *= 0.45; r *= 0.45; break;
                default:
                    double sb = 0, sg = 0, sr = 0; int n = 0;
                    for (int ky = Math.Max(0, y - _kernel); ky <= Math.Min(_d.H - 1, y + _kernel); ky++)
                        for (int kx = Math.Max(0, x - _kernel); kx <= Math.Min(_d.W - 1, x + _kernel); kx++)
                        { int k = (ky * _d.W + kx) * 4; sb += _before[k]; sg += _before[k + 1]; sr += _before[k + 2]; n++; }
                    sb /= n; sg /= n; sr /= n;
                    if (_kind == BrushKind.Blur) { b = sb; g = sg; r = sr; }
                    else { b += (b - sb) * 1.5; g += (g - sg) * 1.5; r += (r - sr) * 1.5; }
                    break;
            }
            _d.Px[i] = Mix(_before[i], b, a); _d.Px[i + 1] = Mix(_before[i + 1], g, a); _d.Px[i + 2] = Mix(_before[i + 2], r, a);
        }

        static byte Mix(byte old, double v, double a) => (byte)Math.Clamp(old + (v - old) * a + 0.5, 0, 255);

        public void End(string name) { if (_x1 >= 0) _d.PushRegion(name, _before, new Int32Rect(_x0, _y0, _x1 - _x0 + 1, _y1 - _y0 + 1)); }
    }

    /// <summary>Entfärbt rote Bildpunkte im Kreis; liefert, ob welche gefunden wurden.</summary>
    public bool RedEye(Point c, double radius)
    {
        int x0 = Math.Max(0, (int)(c.X - radius)), x1 = Math.Min(W - 1, (int)(c.X + radius)), y0 = Math.Max(0, (int)(c.Y - radius)), y1 = Math.Min(H - 1, (int)(c.Y + radius));
        if (x0 > x1 || y0 > y1) return false;
        var before = (byte[])Px.Clone();
        bool any = false;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                if ((x - c.X) * (x - c.X) + (y - c.Y) * (y - c.Y) > radius * radius) continue;
                int i = (y * W + x) * 4;
                double gb = (Px[i] + Px[i + 1]) / 2.0;
                if (Px[i + 2] > 60 && Px[i + 2] > gb * 1.5) { Px[i + 2] = (byte)gb; any = true; }
            }
        if (!any) return false;
        var r = new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
        PixelsChanged?.Invoke(r);
        PushRegion("Rote Augen", before, r);
        return true;
    }

    /// <summary>
    /// Ersetzt einen Kreis durch eine passende Stelle der Umgebung: gesucht wird die, deren Rand dem Rand des Flecks
    /// am ähnlichsten ist. Ihre Helligkeit und Farbe werden angeglichen, der Übergang ist weich.
    /// </summary>
    public bool Heal(Point c, double radius)
    {
        double r = Math.Max(2, radius);
        int cx = (int)c.X, cy = (int)c.Y, reach = (int)Math.Ceiling(r * 1.5);
        if (cx < 0 || cy < 0 || cx >= W || cy >= H) return false;
        int step = Math.Max(1, (int)(r / 10));
        var ring = new List<(int X, int Y)>();
        var inner = new List<(int X, int Y)>();
        for (int y = -reach; y <= reach; y += step)
            for (int x = -reach; x <= reach; x += step)
            {
                double d = Math.Sqrt(x * x + y * y) / r;
                if (d < 1) inner.Add((x, y));
                else if (d is > 1.1 and < 1.5 && cx + x >= 0 && cy + y >= 0 && cx + x < W && cy + y < H) ring.Add((x, y));
            }
        if (ring.Count < 8) return false;

        double best = double.MaxValue;
        int bx = 0, by = 0;
        var shift = new double[3];
        foreach (double dist in new[] { 2.7, 3.5, 4.6 })
            for (int a = 0; a < 20; a++)
            {
                int ox = (int)(Math.Cos(a * Math.PI / 10) * dist * r), oy = (int)(Math.Sin(a * Math.PI / 10) * dist * r);
                if (cx + ox - reach < 0 || cy + oy - reach < 0 || cx + ox + reach >= W || cy + oy + reach >= H) continue;
                double score = 0;
                var mean = new double[3];
                for (int ch = 0; ch < 3; ch++)
                {
                    double sum = 0, sq = 0, own = 0, spread = 0;
                    foreach (var (x, y) in ring)
                    {
                        double s = Px[((cy + oy + y) * W + cx + ox + x) * 4 + ch], diff = Px[((cy + y) * W + cx + x) * 4 + ch] - s;
                        sum += diff; sq += diff * diff; own += s;
                    }
                    mean[ch] = sum / ring.Count;
                    own /= ring.Count;
                    // Auffälliges innerhalb der Quelle (ein anderer Fleck, ein Gesicht) soll nicht mitkopiert werden.
                    foreach (var (x, y) in inner) { double s = Px[((cy + oy + y) * W + cx + ox + x) * 4 + ch] - own; spread += s * s; }
                    score += sq / ring.Count - 0.6 * mean[ch] * mean[ch] + 0.5 * spread / inner.Count;
                }
                if (score < best) { best = score; bx = ox; by = oy; shift = mean; }
            }
        if (best == double.MaxValue) return false;

        int x0 = Math.Max(0, cx - reach), x1 = Math.Min(W - 1, cx + reach), y0 = Math.Max(0, cy - reach), y1 = Math.Min(H - 1, cy + reach);
        var before = (byte[])Px.Clone();
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / r, k = Math.Clamp((1.15 - d) / 0.25, 0, 1);
                k *= (Mask?[y * W + x] ?? 255) / 255.0;
                if (k <= 0) continue;
                int t = (y * W + x) * 4, s = ((y + by) * W + x + bx) * 4;
                for (int ch = 0; ch < 3; ch++) Px[t + ch] = (byte)Math.Clamp(before[t + ch] + (before[s + ch] + shift[ch] - before[t + ch]) * k + 0.5, 0, 255);
            }
        var area = new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
        PixelsChanged?.Invoke(area);
        PushRegion("Fleck entfernen", before, area);
        return true;
    }

    // ---- Objekt entfernen ----

    /// <summary>Fläche unter Pinselstrichen. Umrandete Bereiche zählen mit, man muss große Dinge also nicht ganz ausmalen.</summary>
    public byte[] MarkMask(IEnumerable<(Point[] Points, double Radius)> strokes)
    {
        var m = new byte[W * H];
        foreach (var (pts, r) in strokes)
            for (int k = 0; k < pts.Length; k++)
            {
                Point a = pts[Math.Max(0, k - 1)], b = pts[k];
                Vector v = b - a;
                double len = v.LengthSquared;
                int x0 = Math.Max(0, (int)(Math.Min(a.X, b.X) - r)), x1 = Math.Min(W - 1, (int)(Math.Max(a.X, b.X) + r)), y0 = Math.Max(0, (int)(Math.Min(a.Y, b.Y) - r)), y1 = Math.Min(H - 1, (int)(Math.Max(a.Y, b.Y) + r));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var p = new Point(x + 0.5, y + 0.5);
                        double u = len == 0 ? 0 : Math.Clamp((p - a) * v / len, 0, 1);
                        if ((p - (a + v * u)).LengthSquared <= r * r) m[y * W + x] = 255;
                    }
            }
        // Von außen fluten: was dabei nicht erreicht wird, ist umrandet.
        var outside = new bool[m.Length];
        var todo = new Stack<int>();
        void Visit(int i) { if (m[i] == 0 && !outside[i]) { outside[i] = true; todo.Push(i); } }
        for (int x = 0; x < W; x++) { Visit(x); Visit((H - 1) * W + x); }
        for (int y = 0; y < H; y++) { Visit(y * W); Visit(y * W + W - 1); }
        while (todo.TryPop(out int i))
        {
            int x = i % W;
            if (x > 0) Visit(i - 1);
            if (x < W - 1) Visit(i + 1);
            if (i >= W) Visit(i - W);
            if (i < m.Length - W) Visit(i + W);
        }
        for (int i = 0; i < m.Length; i++) if (!outside[i]) m[i] = 255;
        return m;
    }

    /// <summary>
    /// Rechnet die Füllung für hole aus und darf im Hintergrund laufen; erst die gelieferte Aktion ändert das Bild.
    /// null = nichts markiert oder zu wenig Umgebung übrig.
    /// </summary>
    public Action? RemoveObject(byte[] hole, byte[]? limit = null)
    {
        if (limit is not null) hole = hole.Select((v, i) => limit[i] < 128 ? (byte)0 : v).ToArray();
        if (Inpaint.Fill(Px, W, H, hole, limit) is not { } r) return null;
        return () =>
        {
            var before = (byte[])Px.Clone();
            for (int y = 0; y < r.Area.Height; y++) Buffer.BlockCopy(r.Pixels, y * r.Area.Width * 4, Px, (r.Area.Y + y) * Stride + r.Area.X * 4, r.Area.Width * 4);
            PixelsChanged?.Invoke(r.Area);
            PushRegion("Objekt entfernen", before, r.Area);
        };
    }

    // ---- Zusammenrechnen und Projektdatei ----

    /// <summary>Hintergrund und sichtbare Ebenen als ein Bild. Muss auf dem UI-Thread laufen.</summary>
    public BitmapSource Flatten()
    {
        if (!Layers.Any(l => l.Visible)) return ToBitmap();
        var canvas = new Canvas { Width = W, Height = H, ClipToBounds = true };
        foreach (var l in Layers) canvas.Children.Add(l.Build());
        canvas.Measure(new Size(W, H));
        canvas.Arrange(new Rect(0, 0, W, H));
        canvas.UpdateLayout();
        var top = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        top.Render(canvas);
        var t = new byte[Stride * H];
        top.CopyPixels(t, Stride, 0);
        var o = (byte[])Px.Clone();
        Parallel.For(0, H, y =>
        {
            for (int i = y * Stride, end = i + Stride; i < end; i += 4)
            {
                double ta = t[i + 3] / 255.0;
                if (ta == 0) continue;
                double oa = o[i + 3] / 255.0, a = ta + oa * (1 - ta);
                for (int c = 0; c < 3; c++) o[i + c] = (byte)Math.Clamp((t[i + c] + o[i + c] * oa * (1 - ta)) / a + 0.5, 0, 255);
                o[i + 3] = (byte)(a * 255 + 0.5);
            }
        });
        return Effects.Write(W, H, o, Stride);
    }

    record ProjectInfo(int Version, string Source, DateTime Taken, LayerData[] Layers);

    /// <summary>Projektdatei: ZIP mit Hintergrund und Bildebenen als PNG und den Ebenen als JSON. Darf im Hintergrund laufen.</summary>
    public void SaveProject(string path, string source, DateTime taken)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var zip = new ZipArchive(File.Create(tmp), ZipArchiveMode.Create);
            void Png(string name, BitmapSource b)
            {
                using var mem = new MemoryStream(); // der PNG-Encoder braucht einen Datenstrom mit Positionierung
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(b));
                enc.Save(mem);
                using var s = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                mem.WriteTo(s);
            }
            using (var s = zip.CreateEntry("projekt.json").Open()) JsonSerializer.Serialize(s, new ProjectInfo(1, source, taken, Layers));
            Png("hintergrund.png", ToBitmap());
            foreach (var l in Layers) if (l.Image is { } img) Png($"{l.Id}.png", img);
        }
        catch { File.Delete(tmp); throw; } // keine halbe Datei zurücklassen
        File.Move(tmp, path, true);
    }

    public static (EditorDoc Doc, string Source, DateTime Taken) LoadProject(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        BitmapSource Png(string name)
        {
            using var mem = new MemoryStream();
            using (var s = (zip.GetEntry(name) ?? throw new InvalidDataException("Die Projektdatei ist unvollständig.")).Open()) s.CopyTo(mem);
            mem.Position = 0;
            var f = BitmapFrame.Create(mem, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            f.Freeze();
            return f;
        }
        ProjectInfo info;
        using (var s = (zip.GetEntry("projekt.json") ?? throw new InvalidDataException("Das ist keine Foto-Studio-Projektdatei.")).Open())
            info = JsonSerializer.Deserialize<ProjectInfo>(s) ?? throw new InvalidDataException("Die Projektdatei ist leer.");
        if (info.Version != 1) throw new InvalidDataException("Die Projektdatei stammt aus einer neueren Version.");
        var doc = new EditorDoc(Png("hintergrund.png")) { Layers = info.Layers.Select(l => l.ImageName == "" ? l : l with { Image = Png($"{l.Id}.png") }).ToArray() };
        return (doc, info.Source, info.Taken);
    }
}
