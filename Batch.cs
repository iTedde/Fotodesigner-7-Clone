using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FotoStudio;

public enum BatchFormat { Keep, Jpeg, Png }

/// <summary>Folder null = neben dem Original. MaxPx 0 = Größe behalten.</summary>
public record BatchOptions
{
    public bool Auto { get; init; }
    public Effect? Effect { get; init; }
    public int MaxPx { get; init; }
    public BatchFormat Format { get; init; }
    public int Quality { get; init; } = 92;
    public string Pattern { get; init; } = "[Name]_bearbeitet";
    public int Start { get; init; } = 1;
    public string? Folder { get; init; }
}

/// <summary>Bearbeitet viele Fotos auf einmal. Originale bleiben unberührt, jedes Ergebnis ist eine neue Datei.</summary>
public static class Batch
{
    public record Job(Photo Photo, string Target, bool Copy);

    /// <summary>Legt alle Zielnamen vorab fest, damit die Nummern der Reihenfolge folgen und nichts doppelt vergeben wird.</summary>
    public static List<Job> Plan(IReadOnlyList<Photo> photos, BatchOptions o)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int digits = Math.Max(3, (o.Start + photos.Count - 1).ToString().Length);
        return photos.Select((p, i) =>
        {
            string old = Path.GetExtension(p.Name), folder = o.Folder ?? p.Folder;
            bool fits = o.MaxPx == 0 || (p.Width > 0 && Math.Max(p.Width, p.Height) <= o.MaxPx);
            // Ohne echte Änderung wird kopiert statt neu gerechnet, das hält die volle Qualität. Videos werden immer kopiert.
            bool copy = p.IsVideo || (o is { Auto: false, Effect: null, Format: BatchFormat.Keep } && fits && p.Rotation == 0);
            var ext = copy ? old : o.Format == BatchFormat.Png || (o.Format == BatchFormat.Keep && old.Equals(".png", StringComparison.OrdinalIgnoreCase)) ? ".png" : ".jpg";
            var stem = Name(p, o.Pattern, (o.Start + i).ToString().PadLeft(digits, '0'));
            var target = Path.Combine(folder, stem + ext);
            for (int n = 2; File.Exists(target) || !used.Add(target); n++) target = Path.Combine(folder, $"{stem}_{n}{ext}");
            return new Job(p, target, copy);
        }).ToList();
    }

    static string Name(Photo p, string pattern, string number)
    {
        var s = pattern.Replace("[Nr]", number, StringComparison.OrdinalIgnoreCase)
            .Replace("[Datum]", $"{p.Date:yyyy-MM-dd}", StringComparison.OrdinalIgnoreCase)
            .Replace("[Zeit]", $"{p.Date:HH-mm-ss}", StringComparison.OrdinalIgnoreCase)
            .Replace("[Name]", Path.GetFileNameWithoutExtension(p.Name), StringComparison.OrdinalIgnoreCase);
        s = string.Join("_", s.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        if (s.Length > 150) s = s[..150];
        return s == "" ? Path.GetFileNameWithoutExtension(p.Name) : s;
    }

    public static BitmapSource Render(BitmapSource img, BatchOptions o)
    {
        if (o.Auto) img = Improve(img);
        return o.Effect is { } fx ? fx.Apply(img) : img;
    }

    /// <summary>Dieselbe Korrektur wie „1 Klick“ im Editor.</summary>
    public static BitmapSource Improve(BitmapSource img)
    {
        var auto = new PhotoEdit();
        auto.Auto(img);
        return Effects.Sharpen(auto.Apply(img), 25);
    }

    public static (List<string> Done, List<string> Errors) Run(List<Job> jobs, BatchOptions o, IProgress<int>? progress, CancellationToken ct)
    {
        var done = new List<string>();
        var errors = new List<string>();
        int n = 0;
        // Zwei zugleich: Die Bildfunktionen nutzen selbst schon alle Kerne, und große Fotos brauchen viel Speicher.
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 2 }, (job, loop) =>
        {
            if (ct.IsCancellationRequested) { loop.Stop(); return; }
            var tmp = $"{job.Target}.{Guid.NewGuid():N}.kopie";
            try
            {
                var p = job.Photo;
                if (!p.Root.Online) throw new IOException("Platte nicht verbunden");
                Directory.CreateDirectory(Path.GetDirectoryName(job.Target)!);
                try
                {
                    if (job.Copy) { File.Copy(p.FullPath, tmp); File.SetAttributes(tmp, FileAttributes.Normal); }
                    else
                    {
                        var img = Render(Images.Load(p.FullPath, o.MaxPx, p.Rotation), o);
                        if (job.Target.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Images.SavePng(img, tmp);
                        else Images.SaveJpeg(img, tmp, p.FullPath, p.Date, o.Quality);
                    }
                    File.Move(tmp, job.Target); // überschreibt nie
                }
                finally { File.Delete(tmp); }
                lock (done) done.Add(job.Target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or OutOfMemoryException or System.Runtime.InteropServices.COMException)
            {
                lock (errors) errors.Add($"{job.Photo.Name}: {(e is NotSupportedException or FileFormatException ? "kein lesbares Bild" : e.Message)}");
            }
            progress?.Report(Interlocked.Increment(ref n));
        });
        return (done, errors);
    }
}

public class BatchWindow : Window
{
    readonly List<Photo> _photos;
    readonly CheckBox _auto = new() { Content = "Automatisch verbessern (wie „1 Klick“)", Margin = new(0, 4, 0, 6) };
    readonly ComboBox _effect = new() { ItemsSource = new[] { "Kein Effekt" }.Concat(Effects.All.Select(f => f.Name)).ToList(), SelectedIndex = 0 };
    readonly ComboBox _size = new() { ItemsSource = new[] { "Größe behalten", "Groß (2560 Pixel)", "Mittel (1920 Pixel)", "Klein für E-Mail (1280 Pixel)", "Eigene Größe" }, SelectedIndex = 0 };
    readonly TextBox _pixels = new() { Text = "1600", Margin = new(0, 4, 0, 0), Visibility = Visibility.Collapsed, ToolTip = "Längere Seite in Pixeln" };
    readonly ComboBox _format = new() { ItemsSource = new[] { "Wie das Original", "JPG", "PNG (verlustfrei)" }, SelectedIndex = 0 };
    readonly Slider _quality = new() { Minimum = 50, Maximum = 100, Value = 92, IsSnapToTickEnabled = true, TickFrequency = 1 };
    readonly TextBlock _qualityText = new() { Margin = new(0, 8, 0, 0) };
    readonly ComboBox _pattern = new() { IsEditable = true, ItemsSource = new[] { "[Name]_bearbeitet", "[Name]", "[Datum]_[Nr]", "[Datum]_[Zeit]", "Urlaub_[Nr]" }, Text = "[Name]_bearbeitet" };
    readonly TextBox _start = new() { Text = "1", Width = 60 };
    readonly RadioButton _beside = new() { Content = "Neben dem Original", IsChecked = true, Margin = new(0, 4, 0, 2) };
    readonly RadioButton _other = new() { Content = "In diesem Ordner:" };
    readonly TextBox _target = new() { Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Stapel") };
    readonly Image _before = new() { Height = 230 }, _after = new() { Height = 230 };
    readonly TextBlock _names = new() { TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly ProgressBar _bar = new() { Height = 14, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    readonly Button _go = new() { Content = "Starten", IsDefault = true, Padding = new(20, 5, 20, 5) };
    readonly Button _close = new() { Content = "Schließen", Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly StackPanel _settings;
    CancellationTokenSource? _stop;
    BitmapSource? _sample;
    int _version;

    public List<string> Results { get; } = [];
    public string Info => _info.Text;

    public BatchWindow(List<Photo> photos)
    {
        _photos = photos;
        Title = "Stapelverarbeitung";
        Width = 940; Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        int videos = photos.Count(p => p.IsVideo);
        _info.Text = $"{photos.Count:N0} Dateien ausgewählt." + (videos > 0 ? $" {videos:N0} Videos werden nur kopiert und benannt." : "");

        static TextBlock Head(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, Margin = new(0, 14, 0, 3) };
        _settings = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "①  Bild", FontWeight = FontWeights.SemiBold }, _auto, _effect,
                Head("②  Größe und Format"), _size, _pixels, new Border { Height = 6 }, _format, _qualityText, _quality,
                Head("③  Neuer Name"), _pattern,
                new TextBlock { Text = "Bausteine: [Name] [Nr] [Datum] [Zeit]", FontSize = 11, Foreground = Brushes.DimGray, Margin = new(0, 3, 0, 5) },
                new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "Nummern ab:", VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 6, 0) }, _start } },
                Head("④  Speicherort"), _beside, _other, Dialogs.FolderPicker(this, _target),
                new TextBlock { Text = "Die Originale bleiben unverändert, es entstehen neue Dateien.", TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) },
            },
        };
        var left = new ScrollViewer { Content = _settings, Width = 290, Margin = new(0, 0, 16, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(0, 0, 6, 0) };
        var right = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel { Children = { new TextBlock { Text = "Vorher (erstes Foto)", FontWeight = FontWeights.SemiBold }, _before, Head("Nachher"), _after, Head("Neue Namen"), _names } },
        };
        var buttons = Dialogs.Buttons(_go, _close);
        var bottom = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right); DockPanel.SetDock(_bar, Dock.Bottom);
        bottom.Children.Add(_bar); bottom.Children.Add(buttons); bottom.Children.Add(_info);
        var root = new DockPanel { Margin = new(14) };
        DockPanel.SetDock(bottom, Dock.Bottom); DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(bottom); root.Children.Add(left); root.Children.Add(right);
        Content = root;

        void Touch() { _timer.Stop(); _timer.Start(); }
        _auto.Click += (_, _) => Touch();
        _effect.SelectionChanged += (_, _) => Touch();
        _format.SelectionChanged += (_, _) => { ShowQuality(); Touch(); };
        _size.SelectionChanged += (_, _) => { _pixels.Visibility = _size.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed; Touch(); };
        _quality.ValueChanged += (_, _) => ShowQuality();
        _pattern.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Touch()));
        foreach (var b in new[] { _pixels, _start }) b.TextChanged += (_, _) => Touch();
        _target.TextChanged += (_, _) => { if (IsLoaded) _other.IsChecked = true; Touch(); };
        _beside.Checked += (_, _) => Touch();
        _other.Checked += (_, _) => Touch();
        _timer.Tick += async (_, _) => { _timer.Stop(); await PreviewAsync(); };
        Loaded += async (_, _) => await PreviewAsync();
        ShowQuality();

        _go.Click += async (_, _) => { if (_stop is null) await RunAsync(); };
        _close.Click += (_, _) => { if (_stop is null) Close(); else _stop.Cancel(); };
        Closing += (_, e) => { _timer.Stop(); if (_stop is not null) { e.Cancel = true; _stop.Cancel(); } }; // angefangene Bilder erst fertig schreiben
    }

    internal void ChooseForTest(bool auto, int effect, int size, string target, string pattern)
    {
        _auto.IsChecked = auto; _effect.SelectedIndex = effect; _size.SelectedIndex = size; _target.Text = target; _other.IsChecked = true; _pattern.Text = pattern;
    }

    void ShowQuality()
    {
        _qualityText.Text = $"JPG-Qualität: {_quality.Value:0}";
        _quality.IsEnabled = _format.SelectedIndex != 2;
    }

    /// <summary>null, solange eine Eingabe ungültig ist; error sagt, welche.</summary>
    public BatchOptions? Options(out string error)
    {
        error = "";
        int px = new[] { 0, 2560, 1920, 1280, 0 }[_size.SelectedIndex];
        if (_size.SelectedIndex == 4 && (!int.TryParse(_pixels.Text, out px) || px is < 16 or > 20000)) error = "Bitte eine Größe zwischen 16 und 20000 Pixeln angeben.";
        if (!int.TryParse(_start.Text, out int start) || start is < 0 or > 10_000_000) error = "Bitte eine gültige Startnummer angeben.";
        var folder = _other.IsChecked == true ? _target.Text.Trim() : null;
        if (folder is not null && !Path.IsPathFullyQualified(folder)) error = "Bitte einen vollständigen Zielordner angeben.";
        return error != "" ? null : new BatchOptions
        {
            Auto = _auto.IsChecked == true, Effect = _effect.SelectedIndex > 0 ? Effects.All[_effect.SelectedIndex - 1] : null, MaxPx = px,
            Format = (BatchFormat)_format.SelectedIndex, Quality = (int)_quality.Value, Pattern = _pattern.Text, Start = start, Folder = folder,
        };
    }

    public async Task PreviewAsync()
    {
        if (_stop is not null) return;
        int version = ++_version;
        if (Options(out var error) is not { } o) { _names.Text = error; return; }
        var first = Batch.Plan(_photos.Take(3).ToList(), o);
        // Stellenzahl der Nummern richtet sich nach allen Fotos, deshalb hier bei sehr großen Stapeln nur beispielhaft.
        _names.Text = string.Join("\n", first.Select(j => $"{j.Photo.Name}  →  {Path.GetFileName(j.Target)}")) + (_photos.Count > 3 ? "\n…" : "");
        try
        {
            if (_sample is null && _photos.FirstOrDefault(p => !p.IsVideo && p.Root.Online) is { } p)
                _before.Source = _sample = await Task.Run(() => Images.Load(p.FullPath, 700, p.Rotation));
            if (_sample is not { } s) return;
            var shown = await Task.Run(() => Batch.Render(s, o));
            if (version == _version) _after.Source = shown;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException) { } // Vorschau ist nur Beiwerk
    }

    public async Task RunAsync()
    {
        if (Options(out var error) is not { } o) { _info.Text = error; return; }
        var stop = _stop = new();
        _go.IsEnabled = _settings.IsEnabled = false;
        _close.Content = "Abbrechen";
        _bar.Value = 0;
        _bar.Maximum = _photos.Count;
        _bar.Visibility = Visibility.Visible;
        var progress = new Progress<int>(n => { if (_stop == stop) { _bar.Value = Math.Max(_bar.Value, n); _info.Text = $"{_bar.Value:N0} von {_photos.Count:N0} …"; } });
        try
        {
            var (done, errors) = await Task.Run(() => Batch.Run(Batch.Plan(_photos, o), o, progress, stop.Token));
            Results.AddRange(done);
            _stop = null;
            _info.Text = $"{done.Count:N0} neue Dateien gespeichert." + (stop.IsCancellationRequested ? " Abgebrochen." : "") + (errors.Count > 0 ? $" {errors.Count:N0} Fehler: {string.Join("; ", errors.Take(4))}{(errors.Count > 4 ? " …" : "")}" : "");
        }
        finally
        {
            _stop = null;
            _go.IsEnabled = _settings.IsEnabled = true;
            _close.Content = "Schließen";
            _bar.Visibility = Visibility.Collapsed;
        }
        await PreviewAsync(); // die nächsten freien Namen
    }
}
