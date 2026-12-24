using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FotoStudio;

public enum CollageStyle { Whole, Grid, Big, Loose }

/// <summary>Platz eines Fotos auf der Seite; bei Loose gehört der weiße Rand dazu.</summary>
public readonly record struct CollageCell(int Photo, Rect Area, double Angle = 0);

/// <summary>Verteilt Fotos auf eine Seite und zeichnet sie. Rechnet nur, liest und schreibt keine Dateien.</summary>
public record Collage(CollageStyle Style, double Aspect, Color Back, double Gap, string Title, int Seed)
{
    public const int MaxPhotos = 30;
    const double BorderShare = 0.035;

    /// <summary>Seitengröße in Bildpunkten, die lange Seite ist vorgegeben.</summary>
    public Size Page(double longSide) => Aspect >= 1 ? new(longSide, Math.Round(longSide / Aspect)) : new(Math.Round(longSide * Aspect), longSide);

    double GapFor(Size page) => Math.Min(page.Width, page.Height) * Gap * 0.0005;
    double TitleHeight(Size page) => string.IsNullOrWhiteSpace(Title) ? 0 : Math.Min(page.Width, page.Height) * 0.12;

    /// <summary>Plätze für Fotos mit den angegebenen Seitenverhältnissen, in dieser Reihenfolge.</summary>
    public List<CollageCell> Arrange(IReadOnlyList<double> aspects, Size page)
    {
        double gap = GapFor(page), top = Math.Max(gap, TitleHeight(page));
        var area = new Rect(gap, top, page.Width - 2 * gap, page.Height - top - gap);
        double typical = Math.Exp(aspects.Average(Math.Log));
        return Style switch
        {
            CollageStyle.Whole => Whole(aspects, area, gap),
            CollageStyle.Big when aspects.Count > 1 => Big(aspects, area, gap),
            CollageStyle.Loose => Loose(aspects, area, typical),
            _ => Even(area, aspects.Count, typical, gap).Cells.Select((r, i) => new CollageCell(i, r)).ToList()
        };
    }

    /// <summary>Nichts wird abgeschnitten: Reihen oder Spalten, die die Seite möglichst gut füllen, bei möglichst ähnlicher Größe.</summary>
    static List<CollageCell> Whole(IReadOnlyList<double> aspects, Rect area, double gap)
    {
        int n = aspects.Count;
        List<CollageCell> best = [];
        double bestScore = -1;
        foreach (bool turned in new[] { false, true })
        {
            double w = turned ? area.Height : area.Width, h = turned ? area.Width : area.Height;
            var a = aspects.Select(x => turned ? 1 / x : x).ToArray();
            for (int rows = 1; rows <= n; rows++)
            {
                if (Break(a, rows, w, h / rows, gap) is not { } starts) continue;
                double sumInv = 0, sumGap = 0, room = h - gap * (rows - 1);
                var sums = new double[rows];
                for (int r = 0; r < rows; r++)
                {
                    for (int i = starts[r]; i < starts[r + 1]; i++) sums[r] += a[i];
                    sumInv += 1 / sums[r];
                    sumGap += gap * (starts[r + 1] - starts[r] - 1) / sums[r];
                }
                // Höhe aller Reihen bei Breite b: b * sumInv - sumGap. Zu hoch: schmaler werden.
                double b = Math.Min(w, (room + sumGap) / sumInv), used = b * sumInv - sumGap + gap * (rows - 1);
                var cells = new List<CollageCell>();
                double y = (h - used) / 2, min = double.MaxValue, max = 0, sum = 0;
                for (int r = 0; r < rows; r++)
                {
                    double height = (b - gap * (starts[r + 1] - starts[r] - 1)) / sums[r], x = (w - b) / 2;
                    if (height <= 0) { cells.Clear(); break; }
                    for (int i = starts[r]; i < starts[r + 1]; i++)
                    {
                        double width = height * a[i], size = width * height;
                        cells.Add(new(i, turned ? new(area.X + y, area.Y + x, height, width) : new(area.X + x, area.Y + y, width, height)));
                        x += width + gap;
                        (min, max, sum) = (Math.Min(min, size), Math.Max(max, size), sum + size);
                    }
                    y += height + gap;
                }
                double score = sum / (w * h) * (0.7 + 0.3 * Math.Sqrt(min / max));
                if (cells.Count == n && score > bestScore) (best, bestScore) = (cells, score);
            }
        }
        return best;
    }

    /// <summary>Teilt die Reihenfolge so in Reihen, dass deren Höhen möglichst nah an der gewünschten liegen.</summary>
    static int[]? Break(double[] a, int rows, double width, double wanted, double gap)
    {
        int n = a.Length;
        var cost = new double[rows + 1, n + 1];
        var from = new int[rows + 1, n + 1];
        for (int r = 0; r <= rows; r++) for (int i = 0; i <= n; i++) cost[r, i] = r == 0 && i == 0 ? 0 : double.PositiveInfinity;
        for (int r = 1; r <= rows; r++)
            for (int end = r; end <= n; end++)
            {
                double sum = 0;
                for (int start = end - 1; start >= r - 1; start--)
                {
                    sum += a[start];
                    double height = (width - gap * (end - start - 1)) / sum;
                    if (height <= 0) break;
                    double off = Math.Log(height / wanted), c = cost[r - 1, start] + off * off;
                    if (c < cost[r, end]) (cost[r, end], from[r, end]) = (c, start);
                }
            }
        if (double.IsInfinity(cost[rows, n])) return null;
        var starts = new int[rows + 1];
        starts[rows] = n;
        for (int r = rows; r > 0; r--) starts[r - 1] = from[r, starts[r]];
        return starts;
    }

    /// <summary>Füllt die Fläche mit n Feldern, die dem gewünschten Seitenverhältnis möglichst nahe kommen.</summary>
    static (List<Rect> Cells, double Cost) Even(Rect area, int n, double aspect, double gap)
    {
        (List<Rect> Cells, double Cost) best = ([], double.PositiveInfinity);
        for (int rows = 1; rows <= n; rows++)
        {
            var cells = new List<Rect>();
            double h = (area.Height - gap * (rows - 1)) / rows, cost = 0;
            for (int r = 0; r < rows && h > 0; r++)
            {
                int count = n / rows + (r >= rows - n % rows ? 1 : 0);
                double w = (area.Width - gap * (count - 1)) / count;
                if (w <= 0) break;
                cost += count * Math.Abs(Math.Log(w / h / aspect));
                for (int c = 0; c < count; c++) cells.Add(new(area.X + c * (w + gap), area.Y + r * (h + gap), w, h));
            }
            if (cells.Count == n && cost / n < best.Cost) best = (cells, cost / n);
        }
        return best;
    }

    /// <summary>Das erste Foto groß, die übrigen daneben oder darunter.</summary>
    static List<CollageCell> Big(IReadOnlyList<double> aspects, Rect area, double gap)
    {
        double rest = Math.Exp(aspects.Skip(1).Average(Math.Log)), bestCost = double.PositiveInfinity;
        List<CollageCell> best = [];
        foreach (double share in new[] { 0.5, 0.55, 0.6, 0.65, 0.7 })
            foreach (bool below in new[] { false, true })
            {
                double w = (area.Width - gap) * share, h = (area.Height - gap) * share;
                Rect big = below ? new(area.X, area.Y, area.Width, h) : new(area.X, area.Y, w, area.Height);
                Rect others = below ? new(area.X, area.Y + h + gap, area.Width, area.Height - h - gap) : new(area.X + w + gap, area.Y, area.Width - w - gap, area.Height);
                var (cells, cost) = Even(others, aspects.Count - 1, rest, gap);
                cost += Math.Abs(Math.Log(big.Width / big.Height / aspects[0]));
                if (cost < bestCost) (best, bestCost) = ([new(0, big), .. cells.Select((r, i) => new CollageCell(i + 1, r))], cost);
            }
        return best;
    }

    /// <summary>Wie Abzüge auf einem Tisch: ganze Fotos mit weißem Rand, leicht gedreht, nie über den Seitenrand hinaus.</summary>
    List<CollageCell> Loose(IReadOnlyList<double> aspects, Rect area, double typical)
    {
        var rnd = new Random(Seed);
        return Even(area, aspects.Count, typical, 0).Cells.Select((c, i) =>
        {
            double angle = (rnd.NextDouble() * 2 - 1) * 8, rad = Math.Abs(angle) * Math.PI / 180;
            double w = Math.Min(c.Width, c.Height * aspects[i]) * 1.08, h = w / aspects[i];
            double border = 2 * BorderShare * Math.Min(w, h);
            (w, h) = (w + border, h + border);
            double bw = w * Math.Cos(rad) + h * Math.Sin(rad), bh = h * Math.Cos(rad) + w * Math.Sin(rad), k = Math.Min(1, Math.Min(area.Width / bw, area.Height / bh));
            (w, h, bw, bh) = (w * k, h * k, bw * k, bh * k);
            double x = c.X + c.Width / 2 + (rnd.NextDouble() - 0.5) * c.Width * 0.1, y = c.Y + c.Height / 2 + (rnd.NextDouble() - 0.5) * c.Height * 0.1;
            x = Math.Clamp(x, area.X + bw / 2, Math.Max(area.X + bw / 2, area.Right - bw / 2));
            y = Math.Clamp(y, area.Y + bh / 2, Math.Max(area.Y + bh / 2, area.Bottom - bh / 2));
            return new CollageCell(i, new(x - w / 2, y - h / 2, w, h), angle);
        }).ToList();
    }

    /// <summary>Der oberste Platz an dieser Stelle.</summary>
    public static CollageCell? At(List<CollageCell> cells, Point p)
    {
        foreach (var c in Enumerable.Reverse(cells))
        {
            var m = new RotateTransform(-c.Angle, c.Area.X + c.Area.Width / 2, c.Area.Y + c.Area.Height / 2);
            if (c.Area.Contains(m.Transform(p))) return c;
        }
        return null;
    }

    /// <summary>Lange Seite in Bildpunkten, die ein Foto für seinen Platz braucht.</summary>
    static int Needed(Rect r, double aspect)
    {
        double w = Math.Max(r.Width, r.Height * aspect);
        return (int)Math.Ceiling(Math.Max(w, w / aspect));
    }

    /// <summary>Zeichnet die Seite; image liefert Foto i mit höchstens so vielen Bildpunkten an der langen Seite.</summary>
    public BitmapSource Render(double longSide, IReadOnlyList<double> aspects, Func<int, int, BitmapSource> image, int marked = -1, CancellationToken ct = default)
    {
        var page = Page(longSide);
        bool dark = 0.3 * Back.R + 0.59 * Back.G + 0.11 * Back.B < 128;
        var bmp = new RenderTargetBitmap((int)page.Width, (int)page.Height, 96, 96, PixelFormats.Pbgra32);
        void Draw(Action<DrawingContext> what)
        {
            var v = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.HighQuality);
            using (var dc = v.RenderOpen()) what(dc);
            bmp.Render(v);
        }
        Draw(dc =>
        {
            dc.DrawRectangle(new SolidColorBrush(Back), null, new(page));
            double band = TitleHeight(page);
            if (band == 0) return;
            FormattedText Text(double size) => new(Title.Trim(), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Georgia"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), size, dark ? Brushes.White : Brushes.Black, 1);
            var t = Text(band * 0.5);
            double room = page.Width * 0.94;
            if (t.WidthIncludingTrailingWhitespace > room) t = Text(band * 0.5 * room / t.WidthIncludingTrailingWhitespace);
            dc.DrawText(t, new((page.Width - t.Width) / 2, (band - t.Height) / 2));
        });
        // Jedes Foto einzeln, damit nie alle gleichzeitig in voller Größe im Speicher liegen
        foreach (var c in Arrange(aspects, page))
        {
            ct.ThrowIfCancellationRequested();
            Rect r = c.Area, inner = r;
            double border = 0;
            if (Style == CollageStyle.Loose)
            {
                border = r.Width / (aspects[c.Photo] >= 1 ? aspects[c.Photo] + 2 * BorderShare : 1 + 2 * BorderShare) * BorderShare;
                inner = new(r.X + border, r.Y + border, r.Width - 2 * border, r.Height - 2 * border);
            }
            var img = image(c.Photo, Needed(inner, aspects[c.Photo]));
            Draw(dc =>
            {
                dc.PushTransform(new RotateTransform(c.Angle, r.X + r.Width / 2, r.Y + r.Height / 2));
                if (border > 0)
                {
                    for (int i = 1; i <= 4; i++) dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(28, 0, 0, 0)), null, new(r.X + border * i * 0.12, r.Y + border * i * 0.18, r.Width, r.Height));
                    dc.DrawRectangle(Brushes.White, null, r);
                }
                double k = Math.Max(inner.Width / img.PixelWidth, inner.Height / img.PixelHeight), w = img.PixelWidth * k, h = img.PixelHeight * k;
                dc.PushClip(new RectangleGeometry(inner));
                // Oben wird weniger abgeschnitten als unten, dort sind meist die Köpfe.
                dc.DrawImage(img, new(inner.X - (w - inner.Width) / 2, inner.Y - (h - inner.Height) * 0.35, w, h));
                dc.Pop();
                if (c.Photo == marked)
                {
                    double line = Math.Min(page.Width, page.Height) * 0.012;
                    dc.DrawRectangle(null, new Pen(Brushes.Orange, line), new(r.X + line / 2, r.Y + line / 2, Math.Max(0, r.Width - line), Math.Max(0, r.Height - line)));
                }
                dc.Pop();
            });
        }
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Zeichnen braucht in WPF einen eigenen STA-Thread, damit die Oberfläche bedienbar bleibt.</summary>
    public static Task<T> InBackground<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (OperationCanceledException) { done.SetCanceled(); }
            catch (Exception e) { done.SetException(e); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return done.Task;
    }
}

/// <summary>Fotos durch einfaches Anklicken auswählen; noch ein Klick nimmt ein Foto wieder heraus.</summary>
public class PickWindow : Window
{
    public ListBox List { get; } = new() { SelectionMode = SelectionMode.Multiple, BorderThickness = new(0) };
    public Button Next { get; } = new() { Content = "Weiter", IsDefault = true, Padding = new(24, 6, 24, 6) };
    readonly TextBlock _info = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Die Auswahl in der Reihenfolge der Anzeige oder null.</summary>
    public List<Photo>? Result { get; private set; }
    public string Info => _info.Text;

    public PickWindow(List<Photo> photos, HashSet<Photo> chosen)
    {
        Title = "Collage: Fotos auswählen";
        Width = 860; Height = 600; FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        List.Background = (Brush)FindResource("MPanel");
        List.ItemTemplate = (DataTemplate)FindResource("PickTile");
        List.ItemsPanel = (ItemsPanelTemplate)FindResource("PickPanel");
        List.ItemContainerStyle = (Style)FindResource("PhotoItem");
        ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);
        List.ItemsSource = photos;
        foreach (var p in photos.Where(chosen.Contains).Take(Collage.MaxPhotos)) List.SelectedItems.Add(p);
        List.SelectionChanged += (_, e) =>
        {
            bool full = List.SelectedItems.Count > Collage.MaxPhotos;
            if (full) foreach (var p in e.AddedItems.Cast<Photo>().ToList()) List.SelectedItems.Remove(p);
            Update(full);
        };
        Next.Click += (_, _) => { var set = List.SelectedItems.Cast<Photo>().ToHashSet(); Result = photos.Where(set.Contains).ToList(); Close(); };
        var cancel = Dialogs.CancelButton();
        cancel.Click += (_, _) => Close();
        var buttons = Dialogs.Buttons(Next, cancel);
        var head = new TextBlock { Text = "Klicke alle Fotos an, die auf die Collage sollen. Noch ein Klick nimmt ein Foto wieder heraus.", FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
        var bottom = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons); bottom.Children.Add(_info);
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Margin = new(14), Children = { head, bottom, List } };
        Update(false);
    }

    void Update(bool full)
    {
        int n = List.SelectedItems.Count;
        Next.IsEnabled = n > 1;
        _info.Text = full ? $"Mehr als {Collage.MaxPhotos} Fotos passen nicht auf eine Collage."
            : n switch { 0 => "Noch kein Foto ausgewählt", 1 => "1 Foto ausgewählt, bitte noch mindestens eins", _ => $"{n} Fotos ausgewählt" };
    }
}

/// <summary>Collage zusammenstellen, speichern oder drucken.</summary>
public class CollageWindow : Window
{
    const int PreviewPx = 1400, FinalPx = 5000;
    static readonly (string Name, double Aspect)[] Formats = [("Quer (10 × 15 cm)", 1.5), ("Hoch (10 × 15 cm)", 1 / 1.5), ("A4 quer", 297.0 / 210), ("A4 hoch", 210.0 / 297), ("Quadrat", 1)];
    static readonly (string Name, Color Color)[] Backs = [("Weiß", Colors.White), ("Creme", Color.FromRgb(0xF6, 0xEE, 0xDC)), ("Hellgrau", Color.FromRgb(0xD8, 0xD8, 0xD8)), ("Dunkelblau", Color.FromRgb(0x1B, 0x2A, 0x4A)), ("Schwarz", Colors.Black)];

    readonly List<Photo> _photos;
    readonly List<(Photo Photo, BitmapSource Image)> _items = [];
    readonly Image _view = new() { Stretch = Stretch.Uniform, Cursor = Cursors.Hand };
    readonly ListBox _style = new() { ItemsSource = new[] { "Ganze Fotos", "Gleich große Felder", "Erstes Foto groß", "Lose gestreut" }, SelectedIndex = 0, Margin = new(0, 3, 0, 10) };
    readonly ComboBox _format = new() { ItemsSource = Formats.Select(f => f.Name).ToList(), SelectedIndex = 0, Margin = new(0, 3, 0, 10) };
    readonly ComboBox _back = new() { ItemsSource = Backs.Select(b => b.Name).ToList(), SelectedIndex = 0, Margin = new(0, 3, 0, 10) };
    readonly Slider _gap = new() { Maximum = 100, Value = 35, Margin = new(0, 3, 0, 10) };
    readonly TextBox _title = new() { MaxLength = 80, Padding = new(3), Margin = new(0, 3, 0, 10) };
    readonly Button _mix = new() { Content = "Neu mischen", Padding = new(6) };
    readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
    readonly Button _save = new() { Content = "Speichern", IsDefault = true, Padding = new(20, 5, 20, 5) };
    readonly Button _print = new() { Content = "Drucken…", Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
    readonly StackPanel _options;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    readonly CancellationTokenSource _stop = new();
    readonly Random _rnd = new();
    string _hint = "";
    int _marked = -1, _seed = 1;
    bool _busy, _closing;

    /// <summary>Die gespeicherte Datei oder null.</summary>
    public string? Result { get; private set; }
    public string Info => _info.Text;
    public bool Ready => _items.Count > 1 && !_busy && !_timer.IsEnabled;
    public bool Failed { get; private set; }
    public IReadOnlyList<Photo> Order => _items.Select(i => i.Photo).ToList();

    public CollageWindow(List<Photo> photos, string cancel = "Abbrechen")
    {
        _photos = photos;
        Title = "Collage erstellen";
        Width = 1040; Height = 680; MinWidth = 700; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        TextBlock Label(string t) => new() { Text = t };
        _options = new() { Width = 200, Margin = new(0, 0, 14, 0), Children = { Label("Anordnung"), _style, Label("Format"), _format, Label("Hintergrund"), _back, Label("Abstand"), _gap, Label("Überschrift"), _title, _mix } };
        foreach (var (e, name) in new (UIElement, string)[] { (_style, "Anordnung"), (_format, "Format"), (_back, "Hintergrund"), (_gap, "Abstand"), (_title, "Überschrift") }) System.Windows.Automation.AutomationProperties.SetName(e, name);
        var back = Dialogs.CancelButton();
        back.Content = cancel;
        var buttons = Dialogs.Buttons(_save, _print, back);
        if (!Settings.Current.Advanced) FontSize = 14;
        _style.ItemContainerStyle = (Style)FindResource("PhotoItem"); // Auswahl deutlich in Orange
        var bottom = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons); bottom.Children.Add(_info);
        var side = new ScrollViewer { Content = _options, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var root = new DockPanel { Margin = new(14) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        DockPanel.SetDock(side, Dock.Left);
        root.Children.Add(bottom); root.Children.Add(side);
        root.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77)), Padding = new(10), Child = _view });
        Content = root;

        _style.SelectionChanged += (_, _) => { if (_style.SelectedIndex < 0) _style.SelectedIndex = 0; Changed(); }; // Strg + Klick darf nicht abwählen
        _format.SelectionChanged += (_, _) => Changed();
        _back.SelectionChanged += (_, _) => Changed();
        _gap.ValueChanged += (_, _) => Changed();
        _title.TextChanged += (_, _) => Changed();
        _mix.Click += (_, _) => Mix();
        _timer.Tick += (_, _) => { _timer.Stop(); ShowPreview(); };
        _view.MouseLeftButtonDown += (_, e) => { var p = e.GetPosition(_view); Pick(new(p.X / _view.ActualWidth, p.Y / _view.ActualHeight)); };
        _save.Click += async (_, _) => await SaveAsync();
        _print.Click += async (_, _) => { if (await RenderAsync() is { } img) new PrintWindow([_ => img]) { Owner = this }.ShowDialog(); };
        Loaded += async (_, _) => await LoadAsync();
        Closing += (_, e) => { _stop.Cancel(); if (!_busy) return; e.Cancel = _closing = true; _info.Text = "Wird abgebrochen …"; };
    }

    public Collage Current => new((CollageStyle)Math.Max(0, _style.SelectedIndex), Formats[_format.SelectedIndex].Aspect, Backs[_back.SelectedIndex].Color, _gap.Value, _title.Text, _seed);

    List<double> Aspects => _items.Select(i => (double)i.Image.PixelWidth / i.Image.PixelHeight).ToList();

    void Changed() { if (!_busy && _items.Count > 1) { _marked = -1; _timer.Start(); } }

    void ShowPreview()
    {
        if (_busy || _items.Count < 2) return;
        _view.Source = Current.Render(PreviewPx, Aspects, (i, _) => _items[i].Image, _marked);
        _info.Text = _marked < 0 ? _hint : "Jetzt das Foto anklicken, mit dem es den Platz tauschen soll.";
    }

    /// <summary>Klick auf ein Foto, dann auf ein zweites: Plätze tauschen. Angaben als Anteil der Seite.</summary>
    public void Pick(Point share)
    {
        if (_busy || _items.Count < 2) return;
        var c = Current;
        var page = c.Page(PreviewPx);
        int hit = Collage.At(c.Arrange(Aspects, page), new(share.X * page.Width, share.Y * page.Height))?.Photo ?? -1;
        if (hit >= 0 && _marked >= 0 && hit != _marked)
        {
            (_items[hit], _items[_marked]) = (_items[_marked], _items[hit]);
            _marked = -1;
        }
        else _marked = hit == _marked ? -1 : hit;
        ShowPreview();
    }

    public void Mix()
    {
        if (_busy || _items.Count < 2) return;
        var before = Order;
        do { for (int i = _items.Count - 1; i > 0; i--) { int j = _rnd.Next(i + 1); (_items[i], _items[j]) = (_items[j], _items[i]); } } while (Order.SequenceEqual(before));
        _seed++;
        _marked = -1;
        ShowPreview();
    }

    async Task LoadAsync()
    {
        var bad = new List<string>();
        await Work("Die Collage lässt sich nicht erstellen", async () =>
        {
            foreach (var p in _photos)
            {
                _stop.Token.ThrowIfCancellationRequested();
                _info.Text = $"Lese {p.Name} …";
                try { _items.Add((p, await Task.Run(() => Images.Load(p.FullPath, 900, p.Rotation)))); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or System.Runtime.InteropServices.COMException) { bad.Add(p.Name); }
            }
        });
        if (_closing) return;
        var left = bad.Count == 0 ? "" : $"Nicht lesbar: {string.Join(", ", bad.Take(5))}{(bad.Count > 5 ? " …" : "")}. ";
        if (_items.Count < 2) { Failed = true; _info.Text = left + "Für eine Collage braucht es mindestens 2 lesbare Fotos."; return; }
        _hint = left + "Zwei Fotos nacheinander anklicken, um sie zu tauschen.";
        ShowPreview();
    }

    async Task<BitmapSource?> RenderAsync()
    {
        if (_busy || _items.Count < 2) return null;
        BitmapSource? img = null;
        var (c, aspects, photos) = (Current, Aspects, Order);
        await Work("Die Collage lässt sich nicht erstellen", async () =>
        {
            _info.Text = "Collage wird berechnet …";
            img = await Collage.InBackground(() => c.Render(FinalPx, aspects, (i, px) => Images.Load(photos[i].FullPath, px, photos[i].Rotation), ct: _stop.Token));
        });
        return _closing ? null : img;
    }

    public async Task SaveAsync()
    {
        if (await RenderAsync() is not { } img) return;
        var first = _photos[0];
        await Work("Die Collage lässt sich nicht speichern", async () =>
        {
            _info.Text = "Speichere …";
            Result = await Task.Run(() =>
            {
                var target = Images.FreeName(Path.GetDirectoryName(first.FullPath)!, "Collage.jpg");
                Images.SaveJpeg(img, target);
                return target;
            });
        });
        if (Result is not null && IsVisible) Close();
    }

    async Task Work(string problem, Func<Task> work)
    {
        _busy = true;
        _timer.Stop();
        _marked = -1;
        _options.IsEnabled = _save.IsEnabled = _print.IsEnabled = false;
        try { await work(); _info.Text = _hint; }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or OutOfMemoryException or System.Runtime.InteropServices.COMException)
        {
            Failed = true;
            _info.Text = $"{problem}: {(e is OutOfMemoryException ? "Der Arbeitsspeicher reicht nicht." : e.Message)}";
        }
        finally
        {
            _busy = false;
            _options.IsEnabled = _save.IsEnabled = _print.IsEnabled = _items.Count > 1;
        }
        if (_closing) Close();
    }
}
