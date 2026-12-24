using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace FotoStudio;

/// <summary>Bildmerkmale für den Ähnlichkeitsvergleich: Helligkeitskanten waagerecht/senkrecht und ein 16x16-Graubild.</summary>
public sealed record Signature(ulong H, ulong V, sbyte[] Gray, float Norm, float Aspect);

/// <summary>Findet gleiche Dateien (Inhalt Byte für Byte per SHA-256) und ähnlich aussehende Fotos. Liest nur.</summary>
public static partial class Duplicates
{
    public record Result(List<List<Photo>> Exact, List<List<Photo>> Similar, int Unread);

    static readonly ConcurrentDictionary<(long Id, long Size, long MTime, int Rotation), Signature?> Cache = new();

    /// <summary>In Exact steht das zum Behalten vorgeschlagene Foto jeweils vorn, in Similar das mit der höchsten Auflösung.</summary>
    public static Result Find(List<Photo> photos, bool similar, Func<Photo, int> albums, IProgress<(string Text, double Part)>? progress, CancellationToken ct)
    {
        int unread = photos.Count(p => !p.Root.Online);
        photos = photos.Where(p => p.Root.Online && p.Size > 0).ToList();

        // Nur Dateien mit gleicher Größe können gleich sein; alle anderen müssen nicht gelesen werden.
        var sameSize = photos.GroupBy(p => p.Size).Where(g => g.Count() > 1).ToList();
        long total = Math.Max(1, sameSize.Sum(g => g.Key * g.Count())), done = 0;
        var exact = new ConcurrentBag<List<Photo>>();
        var aliases = new ConcurrentBag<Photo>();
        Parallel.ForEach(sameSize, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, g =>
        {
            var hashes = new List<(string Hash, Photo Photo)>();
            var files = new HashSet<(uint, ulong)>();
            foreach (var p in g)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (Images.IsCloudOnly(p.FullPath)) Interlocked.Increment(ref unread); // Lesen würde herunterladen
                    // Dieselbe Datei unter zwei Pfaden (Netzlaufwerk, Verknüpfung) ist kein Duplikat: Löschen träfe beide.
                    else if (!files.Add(FileId(p.FullPath))) aliases.Add(p);
                    else hashes.Add((HashOf(p.FullPath, ct), p));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Interlocked.Increment(ref unread); }
                long d = Interlocked.Add(ref done, p.Size);
                progress?.Report(("Vergleiche Dateien mit gleicher Größe", (double)d / total));
            }
            foreach (var h in hashes.GroupBy(x => x.Hash).Where(x => x.Count() > 1))
                exact.Add(h.Select(x => x.Photo).OrderByDescending(p => p.Rating).ThenByDescending(p => albums(p) + (p.Cats?.Count ?? 0))
                    .ThenBy(p => CopyName().IsMatch(p.Name)).ThenBy(p => p.MTime).ThenBy(p => p.FullPath.Length).ThenBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase).ToList());
        });
        var same = exact.OrderByDescending(g => g[0].Size * (g.Count - 1)).ToList();
        if (!similar) return new(same, [], unread);

        // RAW bleibt außen vor: Viele Kameras speichern jedes Foto als RAW und als JPG, das sind keine überflüssigen Kopien.
        // Von gleichen Dateien nimmt nur eine am Ähnlichkeitsvergleich teil.
        var extra = same.SelectMany(g => g.Skip(1)).Concat(aliases).ToHashSet();
        var rest = photos.Where(p => !p.IsVideo && !Raw.IsRaw(p.Name) && !extra.Contains(p)).OrderByDescending(p => (long)p.Width * p.Height).ThenBy(p => p.Date).ToList();
        var sigs = new Signature?[rest.Count];
        int read = 0;
        Parallel.For(0, rest.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2), CancellationToken = ct }, i =>
        {
            var p = rest[i];
            var key = (p.Id, p.Size, p.MTime, p.Rotation);
            if (!Cache.TryGetValue(key, out sigs[i]))
                try { if (ThumbLoader.Small(p, 64) is { } b) Cache[key] = sigs[i] = Describe(b); else Interlocked.Increment(ref unread); }
                catch (Exception e) when (e is not OperationCanceledException) { Interlocked.Increment(ref unread); } // beschädigtes Bild
            int n = Interlocked.Increment(ref read);
            if (n % 100 == 0) progress?.Report(("Sehe mir die Fotos an", (double)n / rest.Count));
        });
        var groups = Group(sigs, n => progress?.Report(("Vergleiche das Aussehen", n)), ct);
        return new(same, groups.Select(g => g.Select(i => rest[i]).ToList()).OrderByDescending(g => g.Max(p => p.Date)).ToList(), unread);
    }

    [GeneratedRegex(@"\(\d+\)|kopie|copy|_\d{1,2}\.\w+$", RegexOptions.IgnoreCase)]
    private static partial Regex CopyName();

    static string HashOf(string path, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        for (int n; (n = f.Read(buffer)) > 0;) { ct.ThrowIfCancellationRequested(); sha.AppendData(buffer, 0, n); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct FileInformation { public uint Attributes; public long Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle h, out FileInformation info);

    public static (uint Volume, ulong Index) FileId(string path)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(h, out var i)) throw new IOException("Die Datei lässt sich nicht bestimmen.");
        return (i.Volume, (ulong)i.IndexHigh << 32 | i.IndexLow);
    }

    /// <summary>null bei fast einfarbigen Bildern, die mit allem Möglichen verwechselt würden.</summary>
    public static Signature? Describe(BitmapSource b)
    {
        var (d, stride) = Effects.Read(b);
        int w = b.PixelWidth, h = b.PixelHeight;
        var gray = Grid(16, 16);
        float mean = gray.Average(), dev = MathF.Sqrt(gray.Average(v => (v - mean) * (v - mean)));
        if (dev < 4) return null;
        var z = Array.ConvertAll(gray, v => (sbyte)Math.Clamp((v - mean) / dev * 40, -127, 127));
        // Kanten zählen erst ab einem Bruchteil des Bildkontrasts, sonst entscheidet das Rauschen in ruhigen Flächen.
        float min = dev * 0.06f;
        float[] hor = Grid(9, 8), ver = Grid(8, 9);
        ulong hb = 0, vb = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
            {
                if (hor[y * 9 + x + 1] > hor[y * 9 + x] + min) hb |= 1UL << (y * 8 + x);
                if (ver[(y + 1) * 8 + x] > ver[y * 8 + x] + min) vb |= 1UL << (y * 8 + x);
            }
        return new(hb, vb, z, MathF.Sqrt(z.Sum(v => (float)v * v)), (float)w / h);

        float[] Grid(int cols, int rows)
        {
            var o = new float[cols * rows];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    int x0 = c * w / cols, x1 = Math.Max(x0 + 1, (c + 1) * w / cols), y0 = r * h / rows, y1 = Math.Max(y0 + 1, (r + 1) * h / rows);
                    float s = 0; int n = 0;
                    for (int y = y0; y < y1 && y < h; y++)
                        for (int x = x0; x < x1 && x < w; x++) { int i = y * stride + x * 4; s += d[i] * 0.114f + d[i + 1] * 0.587f + d[i + 2] * 0.299f; n++; }
                    o[r * cols + c] = s / n;
                }
            return o;
        }
    }

    public static bool Alike(Signature a, Signature b)
    {
        if (BitOperations.PopCount(a.H ^ b.H) + BitOperations.PopCount(a.V ^ b.V) > 16) return false;
        if (Math.Abs(a.Aspect / b.Aspect - 1) > 0.06f) return false;
        int dot = 0;
        for (int i = 0; i < 256; i++) dot += a.Gray[i] * b.Gray[i];
        return dot / (a.Norm * b.Norm) > 0.93f;
    }

    /// <summary>Jedes Foto wird mit dem ersten seiner Gruppe verglichen, nicht mit dem letzten: So wachsen keine Ketten aus immer unähnlicheren Bildern.</summary>
    public static List<List<int>> Group(Signature?[] sigs, Action<double>? progress, CancellationToken ct)
    {
        int n = sigs.Length;
        ulong[] h = new ulong[n], v = new ulong[n];
        var taken = new bool[n];
        for (int i = 0; i < n; i++) if (sigs[i] is { } s) { h[i] = s.H; v[i] = s.V; } else taken[i] = true;
        var groups = new List<List<int>>();
        int parts = n < 5000 ? 1 : Math.Max(1, Environment.ProcessorCount / 2);
        var hits = new List<int>[parts];
        for (int k = 0; k < parts; k++) hits[k] = [];
        for (int i = 0; i < n; i++)
        {
            if (i % 500 == 0) { ct.ThrowIfCancellationRequested(); progress?.Invoke(1 - Math.Pow(1 - (double)i / n, 2)); }
            if (taken[i]) continue;
            int from = i + 1, count = n - from, me = i;
            if (parts == 1 || count < 5000) Scan(0, from, n);
            else Parallel.For(0, parts, k => Scan(k, from + (int)((long)count * k / parts), from + (int)((long)count * (k + 1) / parts)));
            List<int>? g = null;
            foreach (var list in hits)
            {
                foreach (int j in list) { taken[j] = true; (g ??= [me]).Add(j); }
                list.Clear();
            }
            if (g is not null) groups.Add(g);

            void Scan(int k, int a, int b)
            {
                ulong mh = h[me], mv = v[me];
                for (int j = a; j < b; j++)
                    if (BitOperations.PopCount(mh ^ h[j]) + BitOperations.PopCount(mv ^ v[j]) <= 16 && !taken[j] && Alike(sigs[me]!, sigs[j]!)) hits[k].Add(j);
            }
        }
        return groups;
    }
}

public sealed class DupGroup(bool exact)
{
    public bool Exact { get; } = exact;
    public List<DupItem> Items { get; } = [];
    public string Title => Exact ? $"{Items.Count} gleiche Dateien, je {DupItem.Mb(Items[0].Photo.Size)}" : $"{Items.Count} ähnliche Fotos";
    public string Hint => Exact ? "Inhalt vollständig gleich" : "bitte selbst entscheiden";
    public Brush Color => Exact ? Brushes.DarkGreen : Brushes.SaddleBrown;
}

/// <summary>Ein Foto kann zugleich in einer Gruppe gleicher und einer ähnlicher Fotos stehen; beide zeigen denselben Zustand.</summary>
public sealed class DupItem(Photo photo, int albums) : INotifyPropertyChanged
{
    bool _selected;
    public Photo Photo { get; } = photo;
    public List<DupGroup> Groups { get; } = [];
    public static string Mb(long bytes) => $"{bytes / 1048576.0:0.0} MB";
    public string Details => $"{Photo.Dimensions}  {Mb(Photo.Size)}";
    public string Marks => string.Join("  ", new[] { Photo.Stars, albums > 0 ? "im Album" : "", Photo.CategoryText }.Where(s => s != ""));
    public string State => _selected ? "wird gelöscht" : "behalten";
    public Brush StateColor => _selected ? Brushes.Firebrick : Brushes.DarkGreen;

    /// <summary>Lässt sich nicht setzen, wenn damit eine ganze Gruppe gelöscht würde.</summary>
    public bool Selected
    {
        get => _selected;
        set
        {
            if (value && Groups.Any(g => g.Items.All(i => i == this || i._selected))) { Refused?.Invoke(); PropertyChanged?.Invoke(this, new(nameof(Selected))); return; }
            if (_selected == value) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new(null));
            Toggled?.Invoke();
        }
    }
    public Action? Refused, Toggled;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public class DuplicateWindow : Window
{
    readonly Library _lib;
    readonly RadioButton _onlySame = new() { Content = "Nur gleiche Dateien", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    readonly RadioButton _alsoSimilar = new() { Content = "Auch ähnliche Fotos (verkleinert, bearbeitet, Serienbilder)", VerticalAlignment = VerticalAlignment.Center, Margin = new(16, 0, 16, 0) };
    readonly Button _search = new() { Content = "Suchen", IsDefault = true, Padding = new(20, 5, 20, 5) };
    readonly Button _delete = new() { Content = "In den Papierkorb", Padding = new(16, 5, 16, 5), IsEnabled = false };
    readonly ProgressBar _bar = new() { Height = 14, Maximum = 1, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly ListBox _list = new() { Focusable = false };
    CancellationTokenSource? _stop;
    bool _closed, _deleting;

    public List<DupGroup> Groups { get; private set; } = [];
    public string Info => _info.Text;

    public DuplicateWindow(Library lib)
    {
        _lib = lib;
        Title = "Doppelte Fotos suchen";
        Width = 980; Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _info.Text = "Verglichen werden alle Fotos und Videos der Datenbank. Gelöscht wird erst, wenn du es bestätigst, und nur in den Papierkorb.";

        _list.ItemTemplate = (DataTemplate)XamlReader.Parse("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <StackPanel Margin="4,6,4,10">
                <TextBlock><Run Text="{Binding Title, Mode=OneWay}" FontWeight="SemiBold" Foreground="{Binding Color, Mode=OneWay}"/><Run Text="  –  "/><Run Text="{Binding Hint, Mode=OneWay}"/></TextBlock>
                <ItemsControl ItemsSource="{Binding Items}">
                  <ItemsControl.ItemsPanel><ItemsPanelTemplate><WrapPanel/></ItemsPanelTemplate></ItemsControl.ItemsPanel>
                  <ItemsControl.ItemTemplate>
                    <DataTemplate>
                      <StackPanel Width="200" Margin="0,6,12,0" Background="Transparent" ToolTip="{Binding Photo.FullPath}">
                        <Image Source="{Binding Photo.Thumb}" Height="125" HorizontalAlignment="Left"/>
                        <CheckBox IsChecked="{Binding Selected}" Margin="0,4,0,2"><TextBlock Text="{Binding State}" Foreground="{Binding StateColor}" FontWeight="SemiBold"/></CheckBox>
                        <TextBlock Text="{Binding Photo.Name}" TextTrimming="CharacterEllipsis"/>
                        <TextBlock Text="{Binding Photo.Folder}" TextTrimming="CharacterEllipsis" FontSize="11" Foreground="DimGray"/>
                        <TextBlock Text="{Binding Photo.Date, StringFormat=dd.MM.yyyy HH:mm}" FontSize="11" Foreground="DimGray"/>
                        <TextBlock Text="{Binding Details}" FontSize="11" Foreground="DimGray"/>
                        <TextBlock Text="{Binding Marks}" FontSize="11" Foreground="#A34700" TextTrimming="CharacterEllipsis"/>
                      </StackPanel>
                    </DataTemplate>
                  </ItemsControl.ItemTemplate>
                </ItemsControl>
              </StackPanel>
            </DataTemplate>
            """);
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.MouseDoubleClick += (_, e) =>
        {
            if ((e.OriginalSource as Image)?.DataContext is not DupItem i || !File.Exists(i.Photo.FullPath)) return;
            try { Process.Start(new ProcessStartInfo(i.Photo.FullPath) { UseShellExecute = true }); }
            catch (Win32Exception x) { _info.Text = x.Message; }
        };

        _search.Click += async (_, _) => { if (_stop is not null) _stop.Cancel(); else await SearchAsync(_alsoSimilar.IsChecked == true); };
        _delete.Click += async (_, _) => await DeleteAsync(true);
        var suggest = new Button { Content = "Vorschlag", ToolTip = "Von gleichen Dateien alle bis auf eine auswählen", Padding = new(12, 5, 12, 5), Margin = new(0, 0, 6, 0) };
        suggest.Click += (_, _) => Suggest();
        var none = new Button { Content = "Keine auswählen", Padding = new(12, 5, 12, 5), Margin = new(0, 0, 6, 0) };
        none.Click += (_, _) => { foreach (var i in Items()) i.Selected = false; };
        var close = new Button { Content = "Schließen", IsCancel = true, Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
        close.Click += (_, _) => Close();
        Closing += (_, e) => { if (_deleting) e.Cancel = true; else { _closed = true; _stop?.Cancel(); } };

        var top = new DockPanel { Margin = new(0, 0, 0, 10) };
        DockPanel.SetDock(_search, Dock.Right); DockPanel.SetDock(_bar, Dock.Bottom);
        top.Children.Add(_bar); top.Children.Add(_search);
        top.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { _onlySame, _alsoSimilar } });
        var buttons = Dialogs.Buttons(suggest, none, _delete, close);
        var bottom = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons); bottom.Children.Add(_info);
        var root = new DockPanel { Margin = new(14) };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top); root.Children.Add(bottom); root.Children.Add(_list);
        Content = root;
    }

    IEnumerable<DupItem> Items() => Groups.SelectMany(g => g.Items).Distinct();

    public async Task SearchAsync(bool similar)
    {
        if (_stop is not null || _deleting) return;
        var stop = _stop = new();
        Groups = [];
        _list.ItemsSource = null;
        _delete.IsEnabled = false;
        _search.Content = "Abbrechen";
        _bar.Value = 0;
        _bar.Visibility = Visibility.Visible;
        var photos = _lib.Photos;
        var inAlbums = _lib.Albums.SelectMany(a => a.All).GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
        int Albums(Photo p) => inAlbums.GetValueOrDefault(p);
        var clock = Stopwatch.StartNew();
        long last = -1000;
        var ui = new Progress<(string Text, double Part)>(x => { if (_stop == stop) { _info.Text = $"{x.Text} … {x.Part:P0}"; _bar.Value = x.Part; } });
        // Bei 100.000 Fotos würden Einzelmeldungen die Oberfläche zustopfen.
        var progress = new Throttle(x => { long now = clock.ElapsedMilliseconds; if (now - Interlocked.Read(ref last) > 100) { Interlocked.Exchange(ref last, now); ((IProgress<(string, double)>)ui).Report(x); } });
        try
        {
            var r = await Task.Run(() => Duplicates.Find(photos, similar, Albums, progress, stop.Token));
            if (_closed) return;
            var items = new Dictionary<Photo, DupItem>();
            foreach (var (list, exact) in r.Exact.Select(g => (g, true)).Concat(r.Similar.Select(g => (g, false))))
            {
                var g = new DupGroup(exact);
                foreach (var p in list)
                {
                    if (!items.TryGetValue(p, out var i))
                        items[p] = i = new DupItem(p, Albums(p)) { Toggled = Count, Refused = () => _info.Text = "Mindestens ein Foto jeder Gruppe bleibt immer erhalten." };
                    i.Groups.Add(g);
                    g.Items.Add(i);
                }
                Groups.Add(g);
            }
            _stop = null;
            Suggest();
            _list.ItemsSource = Groups;
            if (Groups.Count == 0) _info.Text = similar ? "Keine doppelten oder ähnlichen Fotos gefunden." : "Keine doppelten Dateien gefunden.";
            if (r.Unread > 0) _info.Text += $" {r.Unread:N0} Dateien konnten nicht verglichen werden (nicht verbunden, nur in der Cloud oder nicht lesbar).";
        }
        catch (OperationCanceledException) { _info.Text = "Suche abgebrochen."; }
        finally
        {
            _stop = null;
            _search.Content = "Suchen";
            _bar.Visibility = Visibility.Collapsed;
        }
    }

    sealed class Throttle(Action<(string, double)> a) : IProgress<(string Text, double Part)> { public void Report((string Text, double Part) x) => a(x); }

    /// <summary>Wählt nur vollständig gleiche Dateien aus, nie bloß ähnliche.</summary>
    void Suggest()
    {
        _quiet = true;
        foreach (var i in Items()) i.Selected = false;
        foreach (var g in Groups.Where(g => g.Exact)) foreach (var i in g.Items.Skip(1)) i.Selected = true;
        _quiet = false;
        Count();
    }

    bool _quiet;
    void Count()
    {
        if (_quiet) return;
        var sel = Items().Where(i => i.Selected).ToList();
        _delete.IsEnabled = sel.Count > 0;
        _info.Text = $"{Groups.Count(g => g.Exact):N0} Gruppen gleicher Dateien, {Groups.Count(g => !g.Exact):N0} Gruppen ähnlicher Fotos. Ausgewählt: {sel.Count:N0} ({DupItem.Mb(sel.Sum(i => i.Photo.Size))}).";
    }

    /// <summary>Prüft unmittelbar vor dem Löschen noch einmal, dass das behaltene Foto da und bei gleichen Dateien wirklich gleich ist.</summary>
    public async Task<int> DeleteAsync(bool ask)
    {
        var sel = Items().Where(i => i.Selected).ToList();
        if (sel.Count == 0 || _deleting || _stop is not null) return 0;
        if (ask && MessageBox.Show(this, $"{sel.Count:N0} Dateien ({DupItem.Mb(sel.Sum(i => i.Photo.Size))}) in den Papierkorb verschieben?\n\nVon jeder Gruppe bleibt mindestens ein Foto. Bei gleichen Dateien übernimmt es Sterne, Kategorien und Albumplätze.",
            "Doppelte Fotos", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return 0;
        _deleting = true;
        IsEnabled = false;
        _info.Text = "Prüfe die Auswahl …";
        try
        {
            var plan = sel.Select(i => (Item: i, Keep: i.Groups.Select(g => (g.Exact, Photos: g.Items.Where(x => !x.Selected).Select(x => x.Photo).ToList())).ToList())).ToList();
            var safe = await Task.Run(() => plan.Select(x => (x.Item, Ok: Verify(x.Item.Photo, x.Keep, out var heir), Heir: heir)).Where(x => x.Ok).ToList());
            int n = _lib.Recycle(safe.Select(x => x.Item.Photo).ToList(), new WindowInteropHelper(this).Handle, out var note);
            _lib.Inherit(safe.Where(x => x.Item.Photo.Missing && x.Heir is not null).Select(x => (x.Item.Photo, x.Heir!)).ToList());
            foreach (var g in Groups) g.Items.RemoveAll(i => i.Photo.Missing);
            foreach (var g in Groups.Where(g => g.Items.Count < 2)) foreach (var i in g.Items) i.Groups.Remove(g);
            Groups = Groups.Where(g => g.Items.Count > 1).ToList();
            _list.ItemsSource = Groups;
            Count();
            _info.Text = $"{n:N0} Dateien in den Papierkorb verschoben." + (safe.Count < sel.Count ? $" {sel.Count - safe.Count:N0} übersprungen, weil sich Dateien seit der Suche geändert haben." : "") + (note == "" ? "" : " " + note);
            return n;
        }
        finally { _deleting = false; IsEnabled = true; }
    }

    static bool Verify(Photo p, List<(bool Exact, List<Photo> Photos)> keep, out Photo? heir)
    {
        heir = null;
        try
        {
            var me = Duplicates.FileId(p.FullPath);
            if (new FileInfo(p.FullPath).Length != p.Size) return false;
            foreach (var (exact, photos) in keep)
            {
                var stay = photos.FirstOrDefault(k => File.Exists(k.FullPath) && Duplicates.FileId(k.FullPath) != me && (!exact || Dialogs.SameContent(p.FullPath, k.FullPath)));
                if (stay is null) return false;
                if (exact) heir = stay;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
