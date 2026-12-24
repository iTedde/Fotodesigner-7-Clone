using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;

namespace FotoStudio;

public static class Dialogs
{
    /// <summary>Kleine Texteingabe; null bei Abbruch oder leerer Eingabe.</summary>
    public static string? Ask(Window owner, string title, string label, string value = "")
    {
        var box = new TextBox { Text = value, Padding = new(4), Margin = new(0, 6, 0, 12), MinWidth = 300 };
        var w = Create(title, owner);
        w.SizeToContent = SizeToContent.WidthAndHeight;
        w.ResizeMode = ResizeMode.NoResize;
        var ok = OkButton("OK", w);
        w.Content = new StackPanel { Margin = new(16), Children = { new TextBlock { Text = label }, box, Buttons(ok, CancelButton()) } };
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && box.Text.Trim() is { Length: > 0 } t ? t : null;
    }

    static Window Create(string title, Window owner) => new() { Title = title, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
    public static Button CancelButton() => new() { Content = "Abbrechen", IsCancel = true, Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
    static Button OkButton(string text, Window w)
    {
        var b = new Button { Content = text, IsDefault = true, Padding = new(20, 5, 20, 5) };
        b.Click += (_, _) => w.DialogResult = true;
        return b;
    }
    public static StackPanel Buttons(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    /// <summary>Textfeld mit "Durchsuchen"-Knopf für einen Zielordner.</summary>
    public static DockPanel FolderPicker(Window owner, TextBox box)
    {
        var b = new Button { Content = "Durchsuchen…", Padding = new(10, 3, 10, 3), Margin = new(6, 0, 0, 0) };
        b.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Ordner wählen", InitialDirectory = Directory.Exists(box.Text) ? box.Text : "" };
            if (d.ShowDialog(owner) == true) box.Text = d.FolderName;
        };
        DockPanel.SetDock(b, Dock.Right);
        box.VerticalContentAlignment = VerticalAlignment.Center;
        return new DockPanel { Children = { b, box }, Margin = new(0, 3, 0, 8) };
    }

    public static bool SameContent(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] p = new byte[1 << 16], q = new byte[1 << 16];
        while (true)
        {
            int n = x.ReadAtLeast(p, p.Length, false), m = y.ReadAtLeast(q, q.Length, false);
            if (n != m || !p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }

    /// <summary>Freier Zielpfad; null, wenn dieselbe Datei dort schon liegt, auch unter einem nummerierten Namen.</summary>
    public static string? NewName(string source, string folder, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name), p = Path.Combine(folder, name);
        for (int i = 2; File.Exists(p); i++)
        {
            if (SameContent(source, p)) return null;
            p = Path.Combine(folder, $"{stem}_{i}{ext}");
        }
        return p;
    }

    /// <summary>Kopiert erst unter vorläufigem Namen, damit nie eine halbe Datei als Foto liegen bleibt. null = schon vorhanden.</summary>
    public static string? SafeCopy(string source, string folder, string name)
    {
        Directory.CreateDirectory(folder);
        if (NewName(source, folder, name) is not { } target) return null;
        var tmp = target + ".kopie";
        try
        {
            File.Copy(source, tmp, true);
            File.SetAttributes(tmp, FileAttributes.Normal);
            if (new FileInfo(tmp).Length != new FileInfo(source).Length) throw new IOException("Kopie unvollständig");
            File.Move(tmp, target);
        }
        catch { File.Delete(tmp); throw; }
        return target;
    }
}

public class ImportItem(Photo photo, bool known) : INotifyPropertyChanged
{
    bool _selected = !known;
    public Photo Photo { get; } = photo;
    public bool Known { get; } = known;
    public string Note => Known ? "schon vorhanden" : "";
    public bool Selected { get => _selected; set { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Kopiert Fotos von Handy, Kamera, Speicherkarte oder Ordner. Auf der Quelle wird nie etwas gelöscht.</summary>
public class ImportWindow : Window
{
    readonly Library _lib;
    readonly ComboBox _source = new() { Margin = new(0, 3, 0, 8) };
    readonly TextBox _target = new();
    readonly CheckBox _byDate = new() { Content = "Unterordner je Aufnahmetag (2025-07-12)", IsChecked = true };
    readonly ListBox _list = new() { SelectionMode = SelectionMode.Single };
    readonly TextBlock _info = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar _bar = new() { Height = 14, Margin = new(0, 0, 0, 8), Visibility = Visibility.Collapsed };
    readonly Button _go = new() { Content = "Importieren", IsDefault = true, Padding = new(20, 5, 20, 5) };
    readonly CancellationTokenSource _stop = new();
    List<ImportItem> _items = [];
    bool _busy;

    public string? Target { get; private set; }
    public string Summary { get; private set; } = "";

    CancellationTokenSource _loading = new();

    record SourceEntry(string Text, string? Path, bool Phone = false) { public override string ToString() => Text; }

    public ImportWindow(Library lib)
    {
        _lib = lib;
        Title = "Fotos importieren";
        Width = 900; Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _target.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Import");

        _list.ItemTemplate = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <StackPanel Width="130" Height="140">
                <CheckBox IsChecked="{Binding Selected}" Focusable="False">
                  <TextBlock Text="{Binding Photo.Name}" TextTrimming="CharacterEllipsis" MaxWidth="105"/>
                </CheckBox>
                <Image Source="{Binding Photo.Thumb}" Height="95" Margin="0,3"/>
                <TextBlock Text="{Binding Note}" FontSize="11" Foreground="#A34700" HorizontalAlignment="Center"/>
              </StackPanel>
            </DataTemplate>
            """);
        var panel = new FrameworkElementFactory(typeof(TilePanel));
        panel.SetValue(TilePanel.TileSizeProperty, 130.0);
        _list.ItemsPanel = new ItemsPanelTemplate(panel);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);

        var refresh = new Button { Content = "Geräte neu suchen", Padding = new(6), Margin = new(0, 0, 0, 14) };
        refresh.Click += async (_, _) => await FindSources();
        var all = new Button { Content = "Alle", Padding = new(14, 4, 14, 4) };
        all.Click += (_, _) => { foreach (var i in _items) i.Selected = true; };
        var none = new Button { Content = "Keine", Padding = new(14, 4, 14, 4), Margin = new(6, 0, 0, 0) };
        none.Click += (_, _) => { foreach (var i in _items) i.Selected = false; };
        _go.Click += async (_, _) => { if (await RunAsync()) DialogResult = true; };
        var cancel = new Button { Content = "Abbrechen", IsCancel = false, Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
        cancel.Click += (_, _) => Close();

        var left = new StackPanel
        {
            Width = 260, Margin = new(0, 0, 12, 0),
            Children =
            {
                new TextBlock { Text = "Quelle", FontWeight = FontWeights.SemiBold }, _source, refresh,
                new TextBlock { Text = "Zielordner", FontWeight = FontWeights.SemiBold }, Dialogs.FolderPicker(this, _target), _byDate,
                new TextBlock { Text = "Es wird nur kopiert. Auf Handy, Kamera oder Karte bleibt alles erhalten.", TextWrapping = TextWrapping.Wrap, Margin = new(0, 16, 0, 0) },
                Dialogs.Buttons(all, none),
            },
        };
        if (!Settings.Current.Advanced)
        {
            // Zielordner und Tagesordner stehen auf sinnvollen Vorgaben und lenken hier nur ab.
            Title = "Fotos holen";
            ((TextBlock)left.Children[0]).Text = "Von welchem Gerät?";
            ((TextBlock)left.Children[3]).Text = "Die Fotos kommen in den Ordner „Bilder“, Unterordner „Import“.";
            ((TextBlock)left.Children[3]).TextWrapping = TextWrapping.Wrap;
            left.Children[4].Visibility = left.Children[5].Visibility = Visibility.Collapsed;
            _go.Content = "Fotos holen";
        }
        ((StackPanel)left.Children[^1]).HorizontalAlignment = HorizontalAlignment.Left;
        ((StackPanel)left.Children[^1]).Margin = new(0, 16, 0, 0);
        var buttons = Dialogs.Buttons(_go, cancel);
        var bottom = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        bottom.Children.Add(_info);
        var root = new DockPanel { Margin = new(14) };
        DockPanel.SetDock(bottom, Dock.Bottom); DockPanel.SetDock(_bar, Dock.Bottom); DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(bottom); root.Children.Add(_bar); root.Children.Add(left); root.Children.Add(_list);
        Content = root;

        _source.SelectionChanged += async (_, _) => await SourcePicked();
        Loaded += async (_, _) => await FindSources();
        Closed += (_, _) => { _loading.Cancel(); Phone.Release(_items.Select(i => i.Photo)); };
        Closing += (_, e) =>
        {
            if (!_busy) { _stop.Cancel(); return; }
            e.Cancel = true; // erst die laufende Kopie sauber beenden
            _stop.Cancel();
        };
    }

    bool _finding;
    /// <summary>Die Gerätesuche ist durch.</summary>
    public bool Ready => !_finding && _source.Items.Count > 0;

    async Task FindSources()
    {
        if (_finding || _busy) return;
        _finding = true;
        _info.Text = "Suche Geräte …";
        List<Phone.Device> phones = [];
        try { phones = await Phone.FindAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Laufwerke und Ordner gehen trotzdem
        finally { _finding = false; }
        if (_stop.IsCancellationRequested) return;
        _source.Items.Clear();
        foreach (var p in phones) _source.Items.Add(new SourceEntry(p.Name, p.Path, true));
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && (d.DriveType == DriveType.Removable || Directory.Exists(Path.Combine(d.Name, "DCIM")))))
        {
            var dcim = Path.Combine(d.Name, "DCIM");
            _source.Items.Add(new SourceEntry($"{(d.VolumeLabel == "" ? "Wechseldatenträger" : d.VolumeLabel)} ({d.Name[..2]})", Directory.Exists(dcim) ? dcim : d.Name));
        }
        bool found = _source.Items.Count > 0;
        _source.Items.Add(new SourceEntry("Anderer Ordner…", null));
        if (found) _source.SelectedIndex = 0;
        else _info.Text = "Kein Gerät gefunden. Handy per USB-Kabel anschließen, entsperren und am Handy „Dateiübertragung“ wählen (iPhone: „Vertrauen“), dann „Geräte neu suchen“.";
    }

    async Task SourcePicked()
    {
        if (_source.SelectedItem is not SourceEntry s) return;
        if (s.Path is null)
        {
            var d = new OpenFolderDialog { Title = "Ordner mit Fotos wählen" };
            if (d.ShowDialog(this) != true) { _source.SelectedIndex = -1; return; }
            _source.Items.Insert(0, new SourceEntry(d.FolderName, d.FolderName));
            _source.SelectedIndex = 0;
            return;
        }
        await LoadAsync(s.Path, s.Phone);
    }

    public async Task LoadAsync(string path, bool phone = false)
    {
        // Ein Wechsel der Quelle bricht die vorige Suche ab.
        _loading.Cancel();
        var loading = _loading = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Phone.Release(_items.Select(i => i.Photo));
        _items = [];
        _list.ItemsSource = null;
        _info.Text = "Suche Fotos …";
        int failed = 0;
        var known = _lib.Photos.Select(p => (p.Name.ToLowerInvariant(), p.Size)).ToHashSet();
        var root = new Root { Path = path, Online = true };
        try
        {
            List<Photo> photos;
            if (phone)
            {
                var progress = new Progress<int>(n => { if (loading == _loading && _items.Count == 0) _info.Text = $"Suche Fotos auf dem Handy … {n:N0} gefunden"; });
                (photos, failed) = await Phone.ListAsync(path, progress, loading.Token);
            }
            else photos = await Task.Run(() => Library.Enumerate(path, true, null, loading.Token).Select(f => Photo.FromFile(root, f)).ToList());
            if (loading.IsCancellationRequested) { Phone.Release(photos); return; }
            _items = photos.OrderByDescending(p => p.Date).Select(p => new ImportItem(p, known.Contains((p.Name.ToLowerInvariant(), p.Size)))).ToList();
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (loading == _loading) _info.Text = "Das Gerät lässt sich nicht lesen. Bitte Kabel prüfen, Handy entsperren und „Geräte neu suchen“ drücken.";
            return;
        }
        _list.ItemsSource = _items;
        _info.Text = phone && _items.Count == 0
            ? "Keine Fotos sichtbar. Bitte Handy entsperren, am Handy „Dateiübertragung“ wählen (iPhone: „Vertrauen“) und „Geräte neu suchen“ drücken."
            : $"{_items.Count:N0} Dateien gefunden, {_items.Count(i => i.Known):N0} davon schon in der Datenbank" + (failed > 0 ? $". {failed:N0} Einträge waren nicht lesbar!" : "");
    }

    public async Task<bool> RunAsync(string? target = null)
    {
        target ??= _target.Text.Trim();
        var todo = _items.Where(i => i.Selected).Select(i => i.Photo).ToList();
        if (todo.Count == 0) { _info.Text = "Bitte mindestens ein Foto auswählen."; return false; }
        if (!Path.IsPathFullyQualified(target)) { _info.Text = "Bitte einen vollständigen Zielordner angeben."; return false; }
        bool byDate = _byDate.IsChecked == true;
        int copied = 0, skipped = 0, lost = 0;
        var errors = new List<string>();
        _busy = true;
        _go.IsEnabled = _source.IsEnabled = false; // die Quelle darf während des Kopierens nicht wechseln
        _bar.Maximum = todo.Count;
        _bar.Visibility = Visibility.Visible;
        IProgress<int> progress = new Progress<int>(n => { _bar.Value = n; _info.Text = $"Kopiere {n:N0} von {todo.Count:N0}"; });
        await Task.Run(() =>
        {
            for (int i = 0; i < todo.Count && !_stop.IsCancellationRequested; i++)
            {
                var p = todo[i];
                try
                {
                    if (p.Phone is not null)
                    {
                        if (Phone.Import(p, target, byDate, _stop.Token) is null) skipped++; else copied++;
                        lost = 0;
                        progress.Report(i + 1);
                        continue;
                    }
                    var date = p.Date;
                    if (byDate && !p.IsVideo) try { date = Images.ReadInfo(p.FullPath).Taken ?? date; } catch (Exception e) when (e is not IOException) { }
                    if (Dialogs.SafeCopy(p.FullPath, byDate ? Path.Combine(target, $"{date:yyyy-MM-dd}") : target, p.Name) is null) skipped++; else copied++;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{p.Name}: {e.Message}");
                    lost = e is PhoneException ? lost + 1 : 0;
                    if (lost == 3)
                    {
                        errors.Insert(0, $"Abgebrochen, {todo.Count - i - 1:N0} weitere nicht versucht. Bitte Kabel und Bildschirmsperre prüfen. Beim iPhone hilft oft: Einstellungen > Fotos > „Originale beibehalten“.\n");
                        break;
                    }
                }
                progress.Report(i + 1);
            }
        });
        _busy = false;
        _go.IsEnabled = _source.IsEnabled = true;
        Target = Directory.Exists(target) ? target : null;
        Summary = $"{copied:N0} importiert" + (skipped > 0 ? $", {skipped:N0} waren schon da" : "") + (errors.Count > 0 ? $", {errors.Count:N0} Fehler" : "") + (_stop.IsCancellationRequested ? " (abgebrochen)" : "");
        if (errors.Count > 0) MessageBox.Show(this, "Nicht kopiert:\n" + string.Join("\n", errors.Take(15)), "Import", MessageBoxButton.OK, MessageBoxImage.Warning);
        return Target is not null;
    }
}

public class ExportWindow : Window
{
    public ExportWindow(List<Photo> photos)
    {
        Title = "Fotos exportieren";
        SizeToContent = SizeToContent.Height;
        Width = 480;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var target = new TextBox { Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Export") };
        var size = new ComboBox { ItemsSource = new[] { "Unveränderte Kopie", "Groß (2560 Pixel)", "Mittel (1920 Pixel)", "Klein für E-Mail (1280 Pixel)" }, SelectedIndex = 0, Margin = new(0, 3, 0, 12) };
        var info = new TextBlock { Text = $"{photos.Count:N0} Datei(en) ausgewählt", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
        var go = new Button { Content = "Exportieren", IsDefault = true, Padding = new(20, 5, 20, 5) };
        var close = new Button { Content = "Schließen", Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
        var stop = new CancellationTokenSource();
        close.Click += (_, _) => Close();
        Closing += (_, _) => stop.Cancel();
        go.Click += async (_, _) =>
        {
            var folder = target.Text.Trim();
            if (!Path.IsPathFullyQualified(folder)) { info.Text = "Bitte einen vollständigen Zielordner angeben."; return; }
            go.IsEnabled = false;
            int px = new[] { 0, 2560, 1920, 1280 }[size.SelectedIndex];
            IProgress<int> progress = new Progress<int>(n => info.Text = $"{n:N0} von {photos.Count:N0} …");
            var (ok, errors) = await Task.Run(() => Run(photos, folder, px, progress, stop.Token));
            await Task.Yield();
            info.Text = $"{ok:N0} Datei(en) in {folder} gespeichert." + (errors.Count == 0 ? "" : $" Nicht exportiert: {string.Join(", ", errors.Take(8))}");
            go.IsEnabled = true;
        };
        Content = new StackPanel
        {
            Margin = new(16),
            Children = { new TextBlock { Text = "Zielordner" }, Dialogs.FolderPicker(this, target), new TextBlock { Text = "Größe" }, size, info, Dialogs.Buttons(go, close) },
        };
    }

    public static (int Ok, List<string> Errors) Run(List<Photo> photos, string folder, int px, IProgress<int>? progress, CancellationToken ct)
    {
        int ok = 0;
        var errors = new List<string>();
        for (int i = 0; i < photos.Count && !ct.IsCancellationRequested; i++)
        {
            var p = photos[i];
            try
            {
                if (p.IsVideo || (px == 0 && p.Rotation == 0)) Dialogs.SafeCopy(p.FullPath, folder, p.Name);
                else
                {
                    Directory.CreateDirectory(folder);
                    Images.SaveJpeg(Images.Load(p.FullPath, px, p.Rotation), Images.FreeName(folder, Path.ChangeExtension(p.Name, ".jpg")), p.FullPath, p.Date, 92);
                }
                ok++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException) { errors.Add(p.Name); }
            progress?.Report(i + 1);
        }
        return (ok, errors);
    }
}

/// <summary>Erzeugt Druckseiten erst, wenn der Drucker sie anfordert.</summary>
public class PhotoPaginator(IReadOnlyList<Func<int, System.Windows.Media.Imaging.BitmapSource>> photos, int perPage, Size page) : DocumentPaginator
{
    /// <summary>Lädt das Foto erst beim Drucken; der Parameter ist die größte nötige Kantenlänge.</summary>
    public static Func<int, System.Windows.Media.Imaging.BitmapSource> Loader(Photo p) => px => Images.Load(p.FullPath, px, p.Rotation);

    public override bool IsPageCountValid => true;
    public override int PageCount => (photos.Count + perPage - 1) / perPage;
    public override Size PageSize { get; set; } = page;
    public override IDocumentPaginatorSource Source => null!;

    public override DocumentPage GetPage(int n)
    {
        const double margin = 24, gap = 12;
        bool wide = PageSize.Width > PageSize.Height;
        var (cols, rows) = perPage switch { 1 => (1, 1), 2 => wide ? (2, 1) : (1, 2), 4 => (2, 2), _ => (3, 3) };
        double cw = (PageSize.Width - 2 * margin - (cols - 1) * gap) / cols, ch = (PageSize.Height - 2 * margin - (rows - 1) * gap) / rows;
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            int i = 0;
            foreach (var p in photos.Skip(n * perPage).Take(perPage))
            {
                var cell = new Rect(margin + i % cols * (cw + gap), margin + i / cols * (ch + gap), cw, ch);
                i++;
                System.Windows.Media.Imaging.BitmapSource img;
                try { img = p(perPage == 1 ? 3500 : 2000); }
                catch (Exception e) when (e is IOException or NotSupportedException or FileFormatException) { continue; }
                if (img.PixelWidth > img.PixelHeight != cw > ch) img = Images.Rotate(img, 90); // Papier besser ausnutzen
                double k = Math.Min(cw / img.PixelWidth, ch / img.PixelHeight), w = img.PixelWidth * k, h = img.PixelHeight * k;
                dc.DrawImage(img, new Rect(cell.X + (cw - w) / 2, cell.Y + (ch - h) / 2, w, h));
            }
        }
        return new DocumentPage(v, PageSize, new Rect(PageSize), new Rect(PageSize));
    }
}

public class PrintWindow : Window
{
    public PrintWindow(IReadOnlyList<Func<int, System.Windows.Media.Imaging.BitmapSource>> photos)
    {
        Title = "Fotos drucken";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        int[] options = [1, 2, 4, 9];
        var layout = new ComboBox { ItemsSource = options.Select(n => $"{n} Foto{(n == 1 ? "" : "s")} pro Seite").ToList(), SelectedIndex = 0, Margin = new(0, 3, 0, 12) };
        var info = new TextBlock { Margin = new(0, 0, 0, 12) };
        void Update() => info.Text = $"{photos.Count:N0} Foto(s), {(photos.Count + options[layout.SelectedIndex] - 1) / options[layout.SelectedIndex]:N0} Seite(n)";
        layout.SelectionChanged += (_, _) => Update();
        Update();
        var go = new Button { Content = "Drucker wählen…", IsDefault = true, Padding = new(20, 5, 20, 5) };
        go.Click += (_, _) =>
        {
            var d = new PrintDialog { UserPageRangeEnabled = false };
            if (d.ShowDialog() != true) return;
            try
            {
                d.PrintDocument(new PhotoPaginator(photos, options[layout.SelectedIndex], new Size(d.PrintableAreaWidth, d.PrintableAreaHeight)), "Foto Studio");
                DialogResult = true;
            }
            catch (System.Printing.PrintSystemException x) { MessageBox.Show(this, x.Message, "Drucken", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        Content = new StackPanel { Margin = new(16), MinWidth = 320, Children = { new TextBlock { Text = "Aufteilung" }, layout, info, Dialogs.Buttons(go, Dialogs.CancelButton()) } };
    }
}
