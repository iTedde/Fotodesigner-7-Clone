using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FotoStudio;

public record FolderInfo(string Path, string Name, DateTime Date, int Count, Photo Cover, Root Root)
{
    public string Info => $"{Date:dd.MM.yyyy} · {Count:N0} Bilder" + (Root.Online ? "" : "\nnicht verbunden");
}

public record PersonInfo(Person Who, string Name, string Info, Face? Cover);

public partial class ManagerView : UserControl
{
    /// <summary>Was in der Mitte gezeigt wird. Get wird bei jeder Änderung des Bestands neu ausgewertet.</summary>
    record Source(string Title, string Path, Func<IEnumerable<Photo>> Get, bool Ordered = false, Album? Album = null, Category? Category = null, Person? Person = null);

    readonly Stack<Source> _history = new();
    readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Dictionary<Photo, PhotoEdit> _edits = [];
    Library _lib = null!;
    Source _source = new("Alle Fotos", "", () => []);
    ICollectionView? _view;
    CancellationTokenSource _loading = new();
    BitmapSource? _shown;        // aktuelles Bild in Anzeigegröße, ohne Optimierung
    Photo? _shownPhoto;
    bool _updating;

    public event Action<Photo>? EditRequested;

    public Photo? Current => _view?.CurrentItem as Photo;
    public Album? CurrentAlbum => AlbumBox.SelectedItem as Album;
    public IReadOnlyList<Photo> Visible => (IReadOnlyList<Photo>?)Strip.ItemsSource ?? [];

    public ManagerView()
    {
        InitializeComponent();
        BuildAccordion();
        BuildStars();
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); Refresh(); };
    }

    public void Attach(Library lib)
    {
        _lib = lib;
        _source = AllPhotos;
        lib.Changed += () => { FillNavigation(); Refresh(); ShowReminder(); };
        lib.Progress += t => Status.Text = t;
        lib.FacesChanged += () => { FillPersons(); if (_source.Person is not null || Search.Text != "") Refresh(); else if (Current is { } p) InfoText.Text = InfoFor(p, ""); };
        FillFolderTree();
        FillNavigation();
        AlbumBox.SelectedIndex = 0;
        PhotosHeader.IsChecked = true;
        Refresh();
    }

    Source AllPhotos => new("Alle Fotos", "Datenbank › Alle Fotos", () => _lib.Photos);

    Window Win => Window.GetWindow(this)!;

    // ---- Navigation links ----

    void BuildAccordion()
    {
        for (int i = 0; i < Accordion.Children.Count; i++)
        {
            Accordion.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(Accordion.Children[i], i);
            if (Accordion.Children[i] is not ToggleButton header) continue;
            int content = i + 1;
            header.Checked += (_, _) =>
            {
                foreach (var other in Accordion.Children.OfType<ToggleButton>())
                    if (other != header) other.IsChecked = false;
                Accordion.Children[content].Visibility = Visibility.Visible;
                Accordion.RowDefinitions[content].Height = new GridLength(1, GridUnitType.Star);
            };
            header.Unchecked += (_, _) => Collapse(content);
        }
        for (int i = 1; i < Accordion.Children.Count; i += 2) Collapse(i);

        void Collapse(int row)
        {
            Accordion.Children[row].Visibility = Visibility.Collapsed;
            Accordion.RowDefinitions[row].Height = GridLength.Auto;
        }
    }

    static TreeViewItem Node(string text, object? tag, bool expanded = false) => new() { Header = text, Tag = tag, IsExpanded = expanded };

    void FillNavigation()
    {
        _updating = true;
        var photos = _lib.Photos;

        var selected = (FolderList.SelectedItem as FolderInfo)?.Path;
        var folders = photos.GroupBy(p => (p.Root, p.RelFolder)).Select(g =>
        {
            var first = g.First();
            return new FolderInfo(first.Folder, first.FolderName, g.Max(p => p.Date), g.Count(), first, first.Root);
        }).OrderByDescending(f => f.Date).ToList();
        FolderList.ItemsSource = folders;
        FolderList.SelectedItem = folders.FirstOrDefault(f => f.Path == selected);

        var open = CalendarTree.Items.OfType<TreeViewItem>().Where(n => n.IsExpanded).Select(n => (string)n.Header).ToHashSet();
        CalendarTree.Items.Clear();
        foreach (var y in photos.GroupBy(p => p.Date.Year).OrderByDescending(g => g.Key))
        {
            int year = y.Key;
            var yn = Node($"{year}", new Source($"{year}", $"Kalender › {year}", () => _lib.Photos.Where(p => p.Date.Year == year)), open.Contains($"{year}"));
            foreach (var m in y.GroupBy(p => p.Date.Month).OrderBy(g => g.Key))
            {
                var month = new DateTime(year, m.Key, 1);
                var mn = Node($"{month:MMMM}", new Source($"{month:MMMM yyyy}", $"Kalender › {year} › {month:MMMM}", () => _lib.Photos.Where(p => p.Date.Year == year && p.Date.Month == month.Month)));
                foreach (var day in m.Select(p => p.Date.Date).Distinct().Order())
                    mn.Items.Add(Node($"{day:dd. MMMM}", new Source($"{day:d. MMMM yyyy}", $"Kalender › {year} › {day:dd. MMMM}", () => _lib.Photos.Where(p => p.Date.Date == day))));
                yn.Items.Add(mn);
            }
            CalendarTree.Items.Add(yn);
        }

        DbTree.Items.Clear();
        DbTree.Items.Add(Node("Alle Fotos und Videos", AllPhotos));
        DbTree.Items.Add(Node("Nur Fotos", new Source("Nur Fotos", "Datenbank › Fotos", () => _lib.Photos.Where(p => !p.IsVideo))));
        DbTree.Items.Add(Node("Nur Videos", new Source("Nur Videos", "Datenbank › Videos", () => _lib.Photos.Where(p => p.IsVideo))));
        DbTree.Items.Add(Node("Ohne Wertung", new Source("Ohne Wertung", "Datenbank › Ohne Wertung", () => _lib.Photos.Where(p => p.Rating == 0))));
        DbTree.Items.Add(Node("Ohne Kategorie", new Source("Ohne Kategorie", "Datenbank › Ohne Kategorie", () => _lib.Photos.Where(p => p.Cats is not { Count: > 0 }))));
        var roots = Node("Aufgenommene Ordner", null, true);
        foreach (var r in _lib.Roots)
            roots.Items.Add(Node(r.Path + (r.Online ? "" : " – nicht verbunden"), new Source(r.Path, r.Path, () => _lib.Photos.Where(p => p.Root == r))));
        DbTree.Items.Add(roots);

        FillCategories();
        FillAlbums();
        FillPersons();
        _updating = false;
    }

    void FillCategories()
    {
        CategoryTree.Items.Clear();
        var stars = Node("Meine Wertung", null, true);
        for (int i = 5; i >= 1; i--)
        {
            int n = i;
            stars.Items.Add(Node(new string('★', n), new Source(n == 1 ? "1 Stern" : $"{n} Sterne", $"Kategorien › {n} Sterne", () => _lib.Photos.Where(p => p.Rating == n))));
        }
        CategoryTree.Items.Add(stars);
        foreach (var c in _lib.Categories)
            CategoryTree.Items.Add(Node(c.Name, new Source(c.Name, $"Kategorien › {c.Name}", () => _lib.Photos.Where(p => p.Cats?.Contains(c) == true), Category: c)));
    }

    void FillAlbums()
    {
        var keep = CurrentAlbum;
        AlbumTree.Items.Clear();
        foreach (var a in _lib.Albums) AlbumTree.Items.Add(Node(a.Name, new Source(a.Name, $"Alben › {a.Name}", () => a.Shown, Ordered: true, Album: a)));
        AlbumBox.ItemsSource = _lib.Albums.ToList();
        AlbumBox.SelectedItem = keep is not null && _lib.Albums.Contains(keep) ? keep : _lib.Albums.FirstOrDefault();
        UpdateAlbumInfo();
    }

    // Echte Ordner des PCs; Unterordner werden erst beim Aufklappen gelesen.
    void FillFolderTree()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (pictures != "") FolderTree.Items.Add(FolderNode("Bilder", pictures));
        FolderTree.Items.Add(FolderNode("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
        foreach (var d in Environment.GetLogicalDrives()) FolderTree.Items.Add(FolderNode($"Laufwerk {d}", d));
    }

    static TreeViewItem FolderNode(string text, string path)
    {
        var n = Node(text, path);
        n.Items.Add(new TreeViewItem()); // Platzhalter, damit der Pfeil zum Aufklappen erscheint
        return n;
    }

    async void FolderExpanded(object s, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { Tag: string path } n || n.Items.Count != 1 || ((TreeViewItem)n.Items[0]).Tag is not null) return;
        var dirs = await Task.Run(() =>
        {
            try { return new DirectoryInfo(path).GetDirectories("*", new EnumerationOptions { AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }).Select(d => d.FullName).Order().ToList(); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return []; }
        });
        n.Items.Clear();
        foreach (var d in dirs) n.Items.Add(FolderNode(System.IO.Path.GetFileName(d), d));
    }

    async void FolderTreePicked(object s, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem { Tag: string path }) return;
        var root = _lib.RootOf(path);
        IncludeButton.Visibility = root is null ? Visibility.Visible : Visibility.Collapsed;
        var title = System.IO.Path.GetFileName(path) is { Length: > 0 } n ? n : path;
        if (root is not null)
        {
            Show(new(title, path, () => _lib.Photos.Where(p => p.Root == root && p.Folder.Equals(path, StringComparison.OrdinalIgnoreCase))));
            return;
        }
        // Nicht aufgenommene Ordner kann man ansehen, aber nicht bewerten.
        var temp = new Root { Path = path, Online = true };
        var files = await Task.Run(() => Library.Enumerate(path, false, null).Select(f => Photo.FromFile(temp, f)).ToList());
        if ((FolderTree.SelectedItem as TreeViewItem)?.Tag as string == path) Show(new(title, path, () => files));
    }

    async void IncludeFolder(object s, RoutedEventArgs e)
    {
        if ((FolderTree.SelectedItem as TreeViewItem)?.Tag is string path) await AddRoot(path);
    }

    void FolderPicked(object s, SelectionChangedEventArgs e)
    {
        if (!_updating && FolderList.SelectedItem is FolderInfo f)
            Show(new(f.Name, f.Path, () => _lib.Photos.Where(p => p.Root == f.Root && p.Folder == f.Path)));
    }

    void TreePicked(object s, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_updating || e.NewValue is not TreeViewItem { Tag: Source src }) return;
        if (src.Album is not null) AlbumBox.SelectedItem = src.Album;
        Show(src);
    }

    // ---- Anzeige in der Mitte ----

    void Show(Source src, bool remember = true)
    {
        if (remember) _history.Push(_source);
        _source = src;
        if (Search.Text != "") { Search.Text = ""; _searchTimer.Stop(); }
        Refresh(toStart: true);
    }

    public void Refresh(bool toStart = false)
    {
        if (_lib is null) return;
        var words = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Eine Suche geht immer über den gesamten Bestand.
        var list = words.Length == 0 ? _source.Get() : _lib.Photos.Where(p =>
        {
            var text = $"{p.Name} {p.Folder} {p.CategoryText} {p.PersonText} {p.Camera} {p.Date:dd.MM.yyyy MMMM}";
            return words.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));
        });
        if (!(_source.Ordered && words.Length == 0))
            list = Sort.SelectedIndex switch
            {
                1 => list.OrderBy(p => p.Date),
                2 => list.OrderByDescending(p => p.Date),
                3 => list.OrderByDescending(p => p.Rating).ThenBy(p => p.Date),
                _ => list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            };
        var items = list.ToList();
        var keep = toStart ? null : Current;
        int position = _view?.CurrentPosition ?? 0;

        if (_view is not null) _view.CurrentChanged -= CurrentChanged;
        _view = CollectionViewSource.GetDefaultView(items);
        Strip.ItemsSource = Tiles.ItemsSource = Details.ItemsSource = items;
        // Nach dem Löschen steht das nächste Bild an derselben Stelle.
        if (keep is null || !_view.MoveCurrentTo(keep)) _view.MoveCurrentToPosition(items.Count == 0 ? -1 : toStart ? 0 : Math.Clamp(position, 0, items.Count - 1));
        _view.CurrentChanged += CurrentChanged;

        ViewTitle.Text = words.Length == 0 ? _source.Title : $"Suche nach „{Search.Text.Trim()}“";
        PathBox.Text = words.Length == 0 ? _source.Path : "Suche in allen Fotos";
        ViewInfo.Text = items.Count == 0 ? "Keine Fotos" : !Settings.Current.Advanced ? (items.Count == 1 ? "1 Foto" : $"{items.Count:N0} Fotos") : $"{items.Count:N0} {(items.Count == 1 ? "Datei" : "Dateien")} | {items.Sum(p => p.Size) / 1048576.0:N0} MB | {items.Min(p => p.Date):MMMM yyyy} bis {items.Max(p => p.Date):MMMM yyyy}";
        Welcome.Visibility = _lib.Roots.Count == 0 && items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CurrentChanged(this, EventArgs.Empty);
    }

    void Back(object s, RoutedEventArgs e) { if (_history.TryPop(out var h)) Show(h, remember: false); }
    void SearchChanged(object s, TextChangedEventArgs e) { _searchTimer.Stop(); _searchTimer.Start(); }
    void SortChanged(object s, SelectionChangedEventArgs e) => Refresh();

    async void CurrentChanged(object? s, EventArgs e)
    {
        var p = Current;
        UpdateStars();
        if (p is not null)
        {
            if (Strip.IsVisible) Strip.ScrollIntoView(p);
            else if (Tiles.IsVisible) Tiles.ScrollIntoView(p);
        }
        OfflineNote.Visibility = p?.OfflineVisibility ?? Visibility.Collapsed;
        PlayMark.Visibility = p?.VideoVisibility ?? Visibility.Collapsed;
        await LoadCurrent(p);
    }

    public async Task LoadCurrent(Photo? p)
    {
        _loading.Cancel();
        var token = (_loading = new()).Token;
        InfoText.Text = p is null ? "" : InfoFor(p, "");
        if (p != _shownPhoto) { _shown = null; _shownPhoto = null; }
        ShowEditValues(p);
        if (p is null) { Big.Source = SmallPreview.Source = null; return; }
        if (_shown is null) Big.Source = SmallPreview.Source = p.Thumb;

        int rotation = p.Rotation;
        try
        {
            // Beim schnellen Blättern nur das Bild laden, bei dem man stehen bleibt.
            await Task.Delay(60, token);
            var (img, details) = await Task.Run(() =>
            {
                if (!p.Root.Online || !File.Exists(p.FullPath)) return (null, "");
                if (p.IsVideo) return (Images.ShellThumb(p.FullPath, 1024), "");
                return (Images.Load(p.FullPath, 1920, rotation), Images.Details(p.FullPath));
            }, token);
            if (token.IsCancellationRequested) return;
            InfoText.Text = InfoFor(p, details);
            if (img is null) { Big.Source = SmallPreview.Source = p.Thumb; return; }
            _shown = img;
            _shownPhoto = p;
            Preview();
        }
        catch (OperationCanceledException) { }
        catch (Exception x) when (x is IOException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested) Status.Text = $"{p.Name} kann nicht angezeigt werden";
        }
    }

    static string InfoFor(Photo p, string details)
    {
        var l = new List<string> { $"Name: {p.Name}", $"Größe: {p.Size / 1048576.0:N1} MB" };
        if (p.Dimensions != "") l.Add($"Abmessungen: {p.Dimensions}");
        l.Add($"Aufgenommen: {p.Date:dd.MM.yyyy HH:mm}");
        if (p.Camera != "") l.Add($"Kamera: {p.Camera}");
        if (details != "") l.Add(details);
        l.Add($"Wertung: {(p.Rating == 0 ? "keine" : p.Stars)}");
        l.Add($"Kategorien: {(p.CategoryText == "" ? "keine" : p.CategoryText)}");
        if (p.PersonText != "") l.Add($"Personen: {p.PersonText}");
        l.Add($"Ordner: {p.Folder}");
        return string.Join("\n", l);
    }

    void ViewMode(object s, RoutedEventArgs e)
    {
        if (Details is null) return; // Oberfläche wird noch aufgebaut
        int m = ModeTiles.IsChecked == true ? 1 : ModeList.IsChecked == true ? 2 : 0;
        ListBox from = Active;
        var sel = from.SelectedItems.Cast<Photo>().ToList();
        FrameworkElement[] views = [StripView, Tiles, Details];
        ListBox[] lists = [Strip, Tiles, Details];
        for (int i = 0; i < 3; i++) views[i].Visibility = i == m ? Visibility.Visible : Visibility.Collapsed;
        if (from != lists[m] && sel.Count is > 1 and < 5000) foreach (var p in sel) if (!lists[m].SelectedItems.Contains(p)) lists[m].SelectedItems.Add(p);
        if (m != 0 && OptimizeToggle.IsChecked == true) { OptimizeToggle.IsChecked = false; OptimizeChanged(s, e); }
        if (Current is { } c) Dispatcher.BeginInvoke(() => lists[m].ScrollIntoView(c), DispatcherPriority.Loaded);
    }

    void MenuView(object s, RoutedEventArgs e) =>
        new[] { ModeStrip, ModeTiles, ModeList }[int.Parse((string)((FrameworkElement)s).Tag)].IsChecked = true;

    void Previous(object s, RoutedEventArgs e) => Move(-1);
    void Next(object s, RoutedEventArgs e) => Move(1);

    // Mausrad über Bild und Filmstreifen blättert.
    void WheelMove(object s, MouseWheelEventArgs e) { Move(e.Delta > 0 ? -1 : 1); e.Handled = true; }

    void Move(int d)
    {
        if (_view is null) return;
        int i = _view.CurrentPosition + d;
        if (i >= 0 && i < Visible.Count) _view.MoveCurrentToPosition(i);
    }

    // ---- Auswahl ----

    ListBox Active => Tiles.Visibility == Visibility.Visible ? Tiles : Details.Visibility == Visibility.Visible ? Details : Strip;

    public List<Photo> Selected()
    {
        var sel = Active.SelectedItems.Cast<Photo>().ToList();
        return sel.Count > 0 || Current is null ? sel : [Current];
    }

    /// <summary>Ausgewählte Fotos, die in der Datenbank stehen.</summary>
    List<Photo> SelectedKnown()
    {
        var all = Selected();
        var known = all.Where(p => p.Id != 0).ToList();
        if (known.Count < all.Count) Status.Text = "Dieser Ordner ist noch nicht in der Datenbank – bitte zuerst aufnehmen";
        return known;
    }

    void SelectAll(object s, RoutedEventArgs e) { Active.SelectAll(); Active.Focus(); }

    void SelectInvert(object s, RoutedEventArgs e)
    {
        var old = Active.SelectedItems.Cast<Photo>().ToHashSet();
        if (Visible.Count - old.Count > 5000) { Status.Text = "Zu viele Fotos zum Umkehren (höchstens 5.000)"; return; }
        Active.UnselectAll();
        foreach (var p in Visible.Where(p => !old.Contains(p))) Active.SelectedItems.Add(p);
    }

    void SelectionInfo(object s, SelectionChangedEventArgs e)
    {
        if (s == Active && Active.SelectedItems.Count > 1) Status.Text = $"{Active.SelectedItems.Count:N0} Dateien ausgewählt";
    }

    // ---- Wertung, Drehen, Löschen ----

    void BuildStars()
    {
        for (int i = 1; i <= 5; i++)
        {
            int n = i;
            var b = new Button { Style = (Style)FindResource("Flat"), Padding = new(2, 3, 2, 3), Margin = new(0), ToolTip = $"{n} Sterne (Taste {n})",
                Content = new TextBlock { Style = (Style)FindResource("Ic") } };
            b.Click += (_, _) => Rate(Current?.Rating == n ? 0 : n);
            StarBar.Children.Add(b);
        }
    }

    public void Rate(int n)
    {
        var sel = SelectedKnown();
        if (sel.Count == 0) return;
        _lib.SetRating(sel, n);
        UpdateStars();
        if (Current is { } p) InfoText.Text = InfoFor(p, "");
        Status.Text = $"{sel.Count:N0} Datei(en): {(n == 0 ? "Wertung entfernt" : new string('★', n))}";
    }

    void UpdateStars()
    {
        for (int i = 0; i < StarBar.Children.Count; i++)
        {
            var t = (TextBlock)((Button)StarBar.Children[i]).Content;
            bool on = i < (Current?.Rating ?? 0);
            t.Text = on ? "\uE735" : "\uE734";
            t.Foreground = on ? Brushes.DarkOrange : Brushes.Black;
        }
    }

    async void Rotate(object s, RoutedEventArgs e)
    {
        var sel = SelectedKnown().Where(p => !p.IsVideo).ToList();
        if (sel.Any(_edits.ContainsKey)) { Status.Text = "Bitte zuerst die Optimierung speichern oder zurücksetzen"; return; }
        _lib.Rotate(sel, int.Parse((string)((FrameworkElement)s).Tag));
        _shown = null;
        await LoadCurrent(Current);
    }

    void Delete(object s, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        var what = sel.Count == 1 ? $"„{sel[0].Name}“" : $"{sel.Count:N0} Dateien";
        if (MessageBox.Show(Win, $"{what} in den Papierkorb verschieben?\n\nAus dem Papierkorb lässt sich das Foto wieder zurückholen.", "Löschen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        int n = _lib.Recycle(sel, new WindowInteropHelper(Win).Handle, out var note);
        if (sel.Any(p => p.Id == 0))
        {
            var left = _source.Get().Where(p => !p.Missing).ToList();
            _source = _source with { Get = () => left };
            Refresh();
        }
        Status.Text = $"{n:N0} Datei(en) im Papierkorb";
        if (note != "") MessageBox.Show(Win, note, "Löschen", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---- Kategorien ----

    Category? PickedCategory()
    {
        if ((CategoryTree.SelectedItem as TreeViewItem)?.Tag is Source { Category: { } c }) return c;
        Status.Text = "Bitte zuerst links eine Kategorie anklicken";
        return null;
    }

    void NewCategory(object s, RoutedEventArgs e)
    {
        if (Dialogs.Ask(Win, "Neue Kategorie", "Name der Kategorie:") is not { } name) return;
        _lib.AddCategory(name);
        FillCategories();
    }

    void RenameCategory(object s, RoutedEventArgs e)
    {
        if (PickedCategory() is not { } c || Dialogs.Ask(Win, "Kategorie umbenennen", "Neuer Name:", c.Name) is not { } name) return;
        _lib.RenameCategory(c, name);
        FillCategories();
    }

    void DeleteCategory(object s, RoutedEventArgs e)
    {
        if (PickedCategory() is not { } c) return;
        if (MessageBox.Show(Win, $"Kategorie „{c.Name}“ löschen? Die Fotos bleiben erhalten.", "Kategorie löschen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _lib.DeleteCategory(c);
        FillCategories();
        if (_source.Category == c) Show(AllPhotos, remember: false);
    }

    void AssignCategory(object s, RoutedEventArgs e) { if (PickedCategory() is { } c) Assign(SelectedKnown(), c, true); }

    void Assign(List<Photo> photos, Category c, bool on)
    {
        if (photos.Count == 0) return;
        _lib.Assign(photos, c, on);
        Status.Text = $"{photos.Count:N0} Datei(en) {(on ? "in" : "aus")} „{c.Name}“{(on ? "" : " entfernt")}";
        if (Current is { } p) InfoText.Text = InfoFor(p, "");
        if (_source.Category == c) Refresh();
    }

    // ---- Personen ----

    void FillPersons()
    {
        bool before = _updating;
        _updating = true;
        var keep = (PersonList.SelectedItem as PersonInfo)?.Who;
        var faces = _lib.Faces.ToList();
        var by = faces.Where(f => f.Person is not null).ToLookup(f => f.Person!);
        var list = _lib.Persons.Select(p =>
        {
            int n = by[p].Select(f => f.Photo).Distinct().Count();
            return new PersonInfo(p, p.Name, n == 1 ? "1 Foto" : $"{n:N0} Fotos", by[p].OrderBy(f => f.State).ThenByDescending(f => f.Pixels).FirstOrDefault());
        }).ToList();
        PersonList.ItemsSource = list;
        PersonList.SelectedItem = list.FirstOrDefault(p => p.Who == keep);
        FacesButton.Content = _lib.FacesRunning ? "Suche anhalten" : "Gesichter suchen";
        int open = faces.Count(f => f.State == FaceState.Unknown);
        WhoButton.IsEnabled = open > 0;
        FacesInfo.Text = faces.Count == 0 ? "Sucht in deinen Fotos nach Gesichtern. Alles bleibt auf diesem Computer." : $"{faces.Count:N0} Gesichter, davon {open:N0} ohne Namen";
        _updating = before;
    }

    Source PersonSource(Person p) => new(p.Name, $"Personen › {p.Name}", () => _lib.PhotosOf(p), Person: p);

    void PersonPicked(object s, SelectionChangedEventArgs e) { if (!_updating && PersonList.SelectedItem is PersonInfo p) Show(PersonSource(p.Who)); }

    async void FindFaces(object s, RoutedEventArgs e)
    {
        if (_lib.FacesRunning)
        {
            Settings.Current.Faces = false;
            Settings.Save();
            _lib.StopFaces();
            return;
        }
        int photos = _lib.Photos.Count(_lib.FacesPending);
        if (!Settings.Current.Faces)
        {
            if (MessageBox.Show(Win, $"Das Programm sucht jetzt in {photos:N0} Fotos nach Gesichtern. Danach kannst du ihnen Namen geben.\n\nAlles bleibt auf diesem Computer, nichts wird ins Internet geschickt. Du kannst währenddessen weiterarbeiten. Neue Fotos werden später von selbst durchsucht.\n\nJetzt starten?",
                "Gesichter suchen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            Settings.Current.Faces = true;
            Settings.Save();
        }
        if (await _lib.FindFacesAsync() is { } problem)
        {
            Settings.Current.Faces = false;
            Settings.Save();
            MessageBox.Show(Win, problem, "Gesichter suchen", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else if (Settings.Current.Faces) Status.Text = photos == 0 ? "Alle Fotos sind schon durchsucht" : WhoButton.IsEnabled ? "Fertig. Klicke jetzt auf „Wer ist das?“" : "Fertig, keine unbekannten Gesichter";
    }

    async void NameFaces(object s, RoutedEventArgs e) => await AskNames(null);

    async Task AskNames(List<Face>? only)
    {
        var w = new FacesWindow(_lib, only) { Owner = Win };
        w.ShowDialog();
        if (!w.Changed) return;
        FillPersons();
        await _lib.AssignFacesAsync();
        Status.Text = "Namen gespeichert, ähnliche Gesichter sind zugeordnet";
    }

    Person? PickedPerson()
    {
        if (PersonList.SelectedItem is PersonInfo p) return p.Who;
        Status.Text = "Bitte zuerst links eine Person anklicken";
        return null;
    }

    void RenamePerson(object s, RoutedEventArgs e)
    {
        if (PickedPerson() is not { } p || Dialogs.Ask(Win, "Person umbenennen", "Neuer Name:", p.Name) is not { } name || string.IsNullOrWhiteSpace(name)) return;
        if (_lib.Persons.Any(o => o != p && o.Name.Equals(name.Trim(), StringComparison.CurrentCultureIgnoreCase))
            && MessageBox.Show(Win, $"„{name.Trim()}“ gibt es schon. Beide zu einer Person zusammenlegen?", "Person umbenennen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Show(PersonSource(_lib.RenamePerson(p, name)), remember: false);
    }

    void DeletePerson(object s, RoutedEventArgs e)
    {
        if (PickedPerson() is not { } p) return;
        if (MessageBox.Show(Win, $"„{p.Name}“ aus der Personenliste entfernen? Die Fotos bleiben erhalten.", "Person entfernen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _lib.DeletePerson(p);
        if (_source.Person == p) Show(AllPhotos, remember: false);
    }

    async void ClearFaces(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(Win, "Alle gefundenen Gesichter und alle Personennamen löschen? Die Fotos bleiben erhalten.\n\nAuch in den automatischen Sicherungen der Datenbank stehen Gesichter und Namen. Sie werden nach und nach durch neue ersetzt.",
            "Gesichter und Namen löschen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        Settings.Current.Faces = false;
        Settings.Save();
        try { await _lib.ClearFacesAsync(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { MessageBox.Show(Win, x.Message, "Gesichter und Namen löschen", MessageBoxButton.OK, MessageBoxImage.Warning); }
        if (_source.Person is not null) Show(AllPhotos, remember: false);
        Status.Text = "Gesichter und Namen sind gelöscht";
    }

    // ---- Alben ----

    void AlbumPicked(object s, SelectionChangedEventArgs e) { AlbumList.ItemsSource = CurrentAlbum?.Shown; UpdateAlbumInfo(); }
    void UpdateAlbumInfo() => AlbumInfo.Text = CurrentAlbum is { } a ? $"{a.Shown.Count:N0} Dateien" : "Kein Album";

    void NewAlbum(object s, RoutedEventArgs e)
    {
        if (Dialogs.Ask(Win, "Neues Album", "Name des Albums:") is not { } name) return;
        var a = _lib.AddAlbum(name);
        FillAlbums();
        AlbumBox.SelectedItem = a;
    }

    void RenameAlbum(object s, RoutedEventArgs e)
    {
        if (CurrentAlbum is not { } a || Dialogs.Ask(Win, "Album umbenennen", "Neuer Name:", a.Name) is not { } name) return;
        _lib.RenameAlbum(a, name);
        FillAlbums();
    }

    void DeleteAlbum(object s, RoutedEventArgs e)
    {
        if (CurrentAlbum is not { } a) return;
        if (MessageBox.Show(Win, $"Album „{a.Name}“ löschen? Die Fotos bleiben erhalten.", "Album löschen", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _lib.DeleteAlbum(a);
        FillAlbums();
        if (_source.Album == a) Show(AllPhotos, remember: false);
    }

    void ToAlbum(object s, RoutedEventArgs e) => AddToAlbum(SelectedKnown());

    public void AddToAlbum(List<Photo> photos)
    {
        if (photos.Count == 0) return;
        if (CurrentAlbum is not { } a) { Status.Text = "Bitte zuerst links unter „Alben“ ein Album anlegen"; return; }
        int n = _lib.AddToAlbum(a, photos);
        Status.Text = n == 0 ? $"Schon im Album „{a.Name}“" : $"{n:N0} Datei(en) in „{a.Name}“ gelegt";
        AlbumChanged(a);
        if (n > 0 && a.Shown.Count > 0) AlbumList.ScrollIntoView(a.Shown[^1]);
    }

    void AlbumChanged(Album a) { UpdateAlbumInfo(); if (_source.Album == a) Refresh(); }

    void RemoveFromAlbum(object s, RoutedEventArgs e)
    {
        if (CurrentAlbum is not { } a) return;
        var sel = AlbumList.SelectedItems.Cast<Photo>().ToList();
        if (sel.Count == 0) { Status.Text = "Bitte rechts im Album Fotos auswählen"; return; }
        _lib.RemoveFromAlbum(a, sel);
        AlbumChanged(a);
    }

    void AlbumVisible(object s, RoutedEventArgs e)
    {
        bool on = AlbumToggle.IsChecked == true && Settings.Current.Advanced;
        AlbumPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        AlbumCol.Width = new GridLength(on ? 170 : 0);
        AlbumSplit.Width = new GridLength(on ? 5 : 0);
    }

    // ---- Ziehen und Ablegen ----

    const string DragFormat = "FotoStudio.Photos";
    Point _dragStart;
    ListBoxItem? _dragItem;
    bool _keepSelection;

    void DragDown(object s, MouseButtonEventArgs e)
    {
        var list = (ListBox)s;
        _dragItem = ItemsControl.ContainerFromElement(list, (DependencyObject)e.OriginalSource) as ListBoxItem;
        _dragStart = e.GetPosition(this);
        // Klick auf ein bereits markiertes Foto darf die Mehrfachauswahl nicht aufheben, sonst ließe sie sich nicht ziehen.
        _keepSelection = _dragItem?.IsSelected == true && list.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1;
        if (_keepSelection) e.Handled = true;
    }

    void DragMove(object s, MouseEventArgs e)
    {
        if (_dragItem is null || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(this) - _dragStart;
        if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;
        var photos = ((ListBox)s).SelectedItems.Cast<Photo>().ToList();
        _dragItem = null;
        if (photos.Count > 0) DragDrop.DoDragDrop((DependencyObject)s, new DataObject(DragFormat, (s == AlbumList, photos)), DragDropEffects.Copy | DragDropEffects.Move);
    }

    void DragUp(object s, MouseButtonEventArgs e)
    {
        if (_keepSelection && _dragItem is not null) { ((ListBox)s).UnselectAll(); _dragItem.IsSelected = true; }
        _dragItem = null;
        _keepSelection = false;
    }

    static (bool FromAlbum, List<Photo> Photos)? Dragged(DragEventArgs e) => e.Data.GetDataPresent(DragFormat) ? ((bool, List<Photo>))e.Data.GetData(DragFormat) : null;

    static Category? CategoryUnder(DragEventArgs e)
    {
        for (var o = e.OriginalSource as DependencyObject; o is not null; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o))
            if (o is TreeViewItem t) return (t.Tag as Source)?.Category;
        return null;
    }

    void CategoryDragOver(object s, DragEventArgs e) { e.Effects = Dragged(e) is not null && CategoryUnder(e) is not null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    void CategoryDrop(object s, DragEventArgs e) { if (Dragged(e) is { } d && CategoryUnder(e) is { } c) Assign(d.Photos.Where(p => p.Id != 0).ToList(), c, true); }
    void AlbumDragOver(object s, DragEventArgs e) { e.Effects = Dragged(e) is null ? DragDropEffects.None : DragDropEffects.Copy | DragDropEffects.Move; e.Handled = true; }

    void AlbumDrop(object s, DragEventArgs e)
    {
        if (Dragged(e) is not { } d || CurrentAlbum is not { } a) return;
        if (!d.FromAlbum) { AddToAlbum(d.Photos.Where(p => p.Id != 0).ToList()); return; }
        var before = (ItemsControl.ContainerFromElement(AlbumList, (DependencyObject)e.OriginalSource) as ListBoxItem)?.DataContext as Photo;
        if (before is not null && d.Photos.Contains(before)) return;
        foreach (var p in d.Photos) _lib.MoveInAlbum(a, p, before);
        AlbumChanged(a);
    }

    // ---- Optimieren ----

    void ToggleOptimize(object s, RoutedEventArgs e)
    {
        OptimizeToggle.IsChecked = OptimizeToggle.IsChecked != true;
        OptimizeChanged(s, e);
    }

    void OptimizeChanged(object s, RoutedEventArgs e)
    {
        bool on = OptimizeToggle.IsChecked == true;
        OptimizePanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Accordion.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) ModeStrip.IsChecked = true;
        CropToggle.IsChecked = RedEyeToggle.IsChecked = false;
        UpdateHint();
        Preview();
    }

    PhotoEdit? EditOf(Photo? p) => p is not null && _edits.TryGetValue(p, out var e) ? e : null;

    /// <summary>Einstellungen des aktuellen Bildes; null, solange es nicht geladen ist.</summary>
    PhotoEdit? EnsureEdit()
    {
        if (_shown is null || _shownPhoto is not { IsVideo: false } p) { Status.Text = "Dieses Bild kann gerade nicht optimiert werden"; return null; }
        if (!_edits.TryGetValue(p, out var e)) _edits[p] = e = new();
        return e;
    }

    void ShowEditValues(Photo? p)
    {
        var e = EditOf(p);
        _updating = true;
        OBright.Value = e?.Brightness ?? 0; OContrast.Value = e?.Contrast ?? 0; OSat.Value = e?.Saturation ?? 0; OAngle.Value = e?.Angle ?? 0;
        _updating = false;
        AngleText.Text = $"Horizont ausrichten: {OAngle.Value:0.0}°";
        SaveEditButton.IsEnabled = e is { IsEmpty: false };
    }

    void OptimizeSlider(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating || _lib is null || EnsureEdit() is not { } x) return;
        x.Brightness = OBright.Value; x.Contrast = OContrast.Value; x.Saturation = OSat.Value; x.Angle = Math.Round(OAngle.Value, 1);
        AfterEdit();
    }

    void AfterEdit()
    {
        if (_shownPhoto is { } p && EditOf(p) is { IsEmpty: true }) _edits.Remove(p);
        ShowEditValues(_shownPhoto);
        Preview();
    }

    void Preview()
    {
        if (_shown is null) return;
        Big.Source = SmallPreview.Source = OptimizeToggle.IsChecked == true && EditOf(_shownPhoto) is { } e ? e.Apply(_shown) : _shown;
    }

    void AutoOptimize(object s, RoutedEventArgs e) { if (EnsureEdit() is { } x) { x.Auto(_shown!); AfterEdit(); } }
    void ResetOptimize(object s, RoutedEventArgs e) { if (_shownPhoto is { } p) { _edits.Remove(p); AfterEdit(); } }

    void ToolToggled(object s, RoutedEventArgs e)
    {
        if (s == CropToggle) RedEyeToggle.IsChecked = false; else CropToggle.IsChecked = false;
        UpdateHint();
    }

    void UpdateHint()
    {
        OptimizeHint.Text = CropToggle.IsChecked == true ? "Im Bild den gewünschten Ausschnitt aufziehen."
            : RedEyeToggle.IsChecked == true ? "In die Augenmitte klicken und nach außen ziehen, bis der Kreis das Rote umfasst." : "";
        Big.Cursor = OptimizeHint.Text == "" ? null : Cursors.Cross;
    }

    Point? _down;

    void BigDown(object s, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && CropToggle.IsChecked != true && RedEyeToggle.IsChecked != true) { OpenInEditor(s, e); return; }
        if (OptimizeToggle.IsChecked != true || (CropToggle.IsChecked != true && RedEyeToggle.IsChecked != true) || _shown is null) return;
        _down = e.GetPosition(Big);
        Big.CaptureMouse();
    }

    void BigMove(object s, MouseEventArgs e)
    {
        if (_down is not { } a) return;
        var b = Clamp(e.GetPosition(Big));
        var off = Big.TranslatePoint(new(0, 0), BigOverlay);
        Shape((FrameworkElement)(CropToggle.IsChecked == true ? CropRect : EyeCircle),
            CropToggle.IsChecked == true ? new Rect(a, b) : new Rect(a.X - (b - a).Length, a.Y - (b - a).Length, 2 * (b - a).Length, 2 * (b - a).Length));

        void Shape(FrameworkElement f, Rect r)
        {
            Canvas.SetLeft(f, off.X + r.X); Canvas.SetTop(f, off.Y + r.Y);
            f.Width = r.Width; f.Height = r.Height;
            f.Visibility = Visibility.Visible;
        }
    }

    Point Clamp(Point p) => new(Math.Clamp(p.X, 0, Big.ActualWidth), Math.Clamp(p.Y, 0, Big.ActualHeight));

    void BigUp(object s, MouseButtonEventArgs e)
    {
        if (_down is not { } a) return;
        _down = null;
        Big.ReleaseMouseCapture();
        CropRect.Visibility = EyeCircle.Visibility = Visibility.Collapsed;
        var b = Clamp(e.GetPosition(Big));
        double w = Big.ActualWidth, h = Big.ActualHeight;
        if (CropToggle.IsChecked == true) CropTo(new Rect(new Point(a.X / w, a.Y / h), new Point(b.X / w, b.Y / h)));
        else FixRedEye(new(a.X / w, a.Y / h), Math.Max(6, (b - a).Length) / w);
    }

    public void CropTo(Rect r)
    {
        if (r.Width < 0.03 || r.Height < 0.03 || EnsureEdit() is not { } x) return;
        x.AddCrop(r);
        CropToggle.IsChecked = false;
        UpdateHint();
        AfterEdit();
    }

    public void FixRedEye(Point center, double radius)
    {
        if (EnsureEdit() is not { } x) return;
        x.AddRedEye(center, radius, (double)_shown!.PixelWidth / _shown.PixelHeight);
        AfterEdit();
    }

    async void SaveOptimized(object s, RoutedEventArgs e) => await SaveCurrentEdit();

    /// <summary>Rechnet die Einstellungen in voller Auflösung in eine neue Datei neben dem Original.</summary>
    public async Task<string?> SaveCurrentEdit()
    {
        if (_shownPhoto is not { } p || EditOf(p) is not { } edit) return null;
        SaveEditButton.IsEnabled = false;
        Status.Text = "Speichere …";
        try
        {
            var target = await Task.Run(() =>
            {
                var t = Images.FreeName(p.Folder, System.IO.Path.GetFileNameWithoutExtension(p.Name) + "_bearbeitet.jpg");
                Images.SaveJpeg(edit.Apply(Images.Load(p.FullPath, 0, p.Rotation)), t, p.FullPath, p.Date);
                return t;
            });
            _edits.Remove(p);
            AfterEdit();
            if (p.Id != 0) await _lib.ScanAsync(p.Root);
            Status.Text = $"Gespeichert: {System.IO.Path.GetFileName(target)}";
            return target;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or NotSupportedException or OutOfMemoryException)
        {
            Status.Text = "Nicht gespeichert";
            SaveEditButton.IsEnabled = true;
            MessageBox.Show(Win, $"Das Bild konnte nicht gespeichert werden:\n{x.Message}", "Speichern", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    public bool ConfirmClose() => _edits.Count == 0 || MessageBox.Show(Win,
        $"{_edits.Count} optimierte(s) Foto(s) sind noch nicht gespeichert. Trotzdem beenden?", "Foto Studio", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    // ---- Datenbank ----

    async void AddFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Ordner mit Fotos wählen", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) };
        if (d.ShowDialog(Win) == true) await AddRoot(d.FolderName);
    }

    async Task AddRoot(string path)
    {
        if (System.IO.Path.GetPathRoot(Environment.SystemDirectory)!.Equals(System.IO.Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) && System.IO.Path.GetPathRoot(path) == path)
        {
            MessageBox.Show(Win, "Das ganze Windows-Laufwerk enthält tausende Bilder von Programmen. Bitte einen Ordner mit Fotos wählen.", "Ordner hinzufügen", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var root = await _lib.AddRootAsync(path);
        IncludeButton.Visibility = Visibility.Collapsed;
        Show(new(root.Path, root.Path, () => _lib.Photos.Where(p => p.Root == root)));
    }

    void RemoveRootOpened(object s, RoutedEventArgs e)
    {
        RemoveRootMenu.Items.Clear();
        foreach (var r in _lib.Roots)
        {
            var m = new MenuItem { Header = r.Path.Replace("_", "__") };
            m.Click += async (_, _) =>
            {
                int n = _lib.Photos.Count(p => p.Root == r);
                if (MessageBox.Show(Win, $"{r.Path} mit {n:N0} Dateien aus der Datenbank entfernen?\n\nSterne, Kategorien und Albumplätze dieser Fotos gehen verloren. Vorher wird eine Sicherung angelegt. Die Dateien selbst bleiben erhalten.",
                    "Ordner entfernen", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) await _lib.RemoveRootAsync(r);
            };
            RemoveRootMenu.Items.Add(m);
        }
        if (_lib.Roots.Count == 0) RemoveRootMenu.Items.Add(new MenuItem { Header = "Keine Ordner aufgenommen", IsEnabled = false });
    }

    async void Rescan(object s, RoutedEventArgs e) { foreach (var r in _lib.Roots.Where(r => r.Online).ToList()) await _lib.ScanAsync(r); }

    void BackupDb(object s, RoutedEventArgs e) => SaveTo("Datenbank sichern", $"FotoStudio-Sicherung {DateTime.Now:yyyy-MM-dd}.db", "Sicherung|*.db", _lib.BackupTo);
    void ExportCsv(object s, RoutedEventArgs e) => SaveTo("Exportieren", $"FotoStudio {DateTime.Now:yyyy-MM-dd}.csv", "Tabelle (CSV)|*.csv", _lib.ExportCsv);

    void SaveTo(string title, string name, string filter, Action<string> write)
    {
        var d = new SaveFileDialog { Title = title, FileName = name, Filter = filter };
        if (d.ShowDialog(Win) != true) return;
        try { write(d.FileName); Status.Text = $"Gespeichert: {d.FileName}"; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { MessageBox.Show(Win, x.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    void RestoreDb(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Title = "Sicherung wählen", Filter = "Sicherung|*.db", InitialDirectory = Directory.Exists(_lib.BackupDir) ? _lib.BackupDir : "" };
        if (d.ShowDialog(Win) != true) return;
        if (MessageBox.Show(Win, "Sterne, Kategorien und Alben auf den Stand dieser Sicherung zurücksetzen?\n\nDer jetzige Stand wird aufgehoben. Fotodateien sind nicht betroffen. Das Programm wird danach beendet, bitte starte es dann neu.",
            "Wiederherstellen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { _lib.StageRestore(d.FileName); Win.Close(); }
        catch (Exception x) when (x is IOException or Microsoft.Data.Sqlite.SqliteException) { MessageBox.Show(Win, "Diese Datei ist keine gültige Sicherung.", "Wiederherstellen", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // ---- Import, Export, Drucken, Diashow ----

    async void Import(object s, RoutedEventArgs e)
    {
        var w = new ImportWindow(_lib) { Owner = Win };
        if (w.ShowDialog() != true || w.Target is null) return;
        await AddRoot(w.Target);
        Status.Text = w.Summary;
    }

    void OpenBackup(object s, RoutedEventArgs e) { new BackupWindow(_lib) { Owner = Win }.ShowDialog(); ShowReminder(); }

    /// <summary>Leiste statt Meldungsfenster: stört nicht beim Ansehen der Fotos.</summary>
    public void ShowReminder()
    {
        var c = Settings.Current;
        RemindMenu.IsChecked = c.BackupReminder;
        BackupNote.Visibility = _lib.Photos.Count > 0 && c.BackupDue(DateTime.Now) ? Visibility.Visible : Visibility.Collapsed;
        BackupNoteText.Text = c.LastBackup is { } d ? $"Deine Fotos wurden zuletzt am {d:d. MMMM yyyy} gesichert. Es ist Zeit für eine neue Sicherung."
            : "Deine Fotos sind noch nicht vollständig gesichert. Geht der Computer kaputt, sind sie weg.";
    }

    void RemindLater(object s, RoutedEventArgs e) { Settings.Current.RemindBackup = DateTime.Now.AddDays(7); Settings.Save(); ShowReminder(); }
    void RemindToggled(object s, RoutedEventArgs e) { Settings.Current.BackupReminder = RemindMenu.IsChecked; Settings.Save(); ShowReminder(); }

    void FindDuplicates(object s, RoutedEventArgs e) => new DuplicateWindow(_lib) { Owner = Win }.ShowDialog();

    void Export(object s, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count > 0) new ExportWindow(sel) { Owner = Win }.ShowDialog();
    }

    async void OpenBatch(object s, RoutedEventArgs e)
    {
        var chosen = Selected().ToHashSet();
        if (chosen.Count == 0) { Status.Text = "Bitte zuerst Fotos auswählen (Strg+A wählt alle)"; return; }
        // Nummern folgen der angezeigten Reihenfolge, nicht der des Anklickens.
        var w = new BatchWindow(Visible.Where(chosen.Contains).ToList()) { Owner = Win };
        w.ShowDialog();
        foreach (var root in w.Results.Select(f => _lib.RootOf(System.IO.Path.GetDirectoryName(f)!)).OfType<Root>().Distinct().ToList()) await _lib.ScanAsync(root);
        if (w.Results.Count > 0) Status.Text = $"Stapelverarbeitung: {w.Results.Count:N0} neue Dateien";
    }

    async void OpenPanorama(object s, RoutedEventArgs e)
    {
        var chosen = Selected().Where(p => !p.IsVideo && p.Root.Online).ToHashSet();
        if (chosen.Count is < 2 or > Panorama.MaxPhotos)
        {
            MessageBox.Show(Win, $"Bitte 2 bis {Panorama.MaxPhotos} Fotos auswählen, die sich überlappen.\n\nHalte dazu die Strg-Taste gedrückt und klicke die Fotos nacheinander an.", "Panorama erstellen", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var w = new PanoramaWindow(Visible.Where(chosen.Contains).ToList()) { Owner = Win };
        w.ShowDialog();
        if (w.Result is not { } file) return;
        if (_lib.RootOf(System.IO.Path.GetDirectoryName(file)!) is { } root) await _lib.ScanAsync(root);
        ShowPhoto(file);
        Status.Text = $"Panorama gespeichert: {System.IO.Path.GetFileName(file)}";
    }

    async void OpenCollage(object s, RoutedEventArgs e)
    {
        var chosen = Selected().Where(p => !p.IsVideo && p.Root.Online).ToHashSet();
        if (!Settings.Current.Advanced) { await EasyCollageAsync(chosen); return; }
        if (chosen.Count is < 2 or > Collage.MaxPhotos)
        {
            MessageBox.Show(Win, $"Bitte 2 bis {Collage.MaxPhotos} Fotos auswählen.\n\nHalte dazu die Strg-Taste gedrückt und klicke die Fotos nacheinander an.", "Collage erstellen", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var w = new CollageWindow(Visible.Where(chosen.Contains).ToList()) { Owner = Win };
        w.ShowDialog();
        if (w.Result is { } file) await ShowCollageAsync(file);
    }

    /// <summary>Einfacher Modus: Fotos in einem eigenen Fenster anklicken, ohne Strg-Taste. „Zurück“ führt wieder zur Auswahl.</summary>
    async Task EasyCollageAsync(HashSet<Photo> chosen)
    {
        var all = Visible.Where(p => !p.IsVideo && p.Root.Online).ToList();
        if (all.Count < 2) { MessageBox.Show(Win, "Für eine Collage braucht es mindestens 2 Fotos.\n\nBitte zuerst links einen Ordner mit mehreren Fotos anklicken.", "Collage", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (chosen.Count < 2) chosen = []; // nur das gerade gezeigte Foto ist keine bewusste Auswahl
        while (true)
        {
            var pick = new PickWindow(all, chosen) { Owner = Win };
            pick.ShowDialog();
            if (pick.Result is not { } photos) return;
            chosen = [.. photos];
            var w = new CollageWindow(photos, "Zurück") { Owner = Win };
            w.ShowDialog();
            if (w.Result is { } file) { await ShowCollageAsync(file); return; }
        }
    }

    async Task ShowCollageAsync(string file)
    {
        if (_lib.RootOf(System.IO.Path.GetDirectoryName(file)!) is { } root) await _lib.ScanAsync(root);
        ShowPhoto(file);
        Status.Text = $"Collage gespeichert: {System.IO.Path.GetFileName(file)}";
    }

    void Print(object s, RoutedEventArgs e)
    {
        var sel = Selected().Where(p => !p.IsVideo && p.Root.Online).ToList();
        if (sel.Count == 0) { Status.Text = "Keine druckbaren Fotos ausgewählt"; return; }
        new PrintWindow(sel.Select(PhotoPaginator.Loader).ToList()) { Owner = Win }.ShowDialog();
    }

    void StartSlideshow(object s, RoutedEventArgs e)
    {
        var sel = Selected();
        var items = (sel.Count > 1 ? sel : [.. Visible]).Where(p => !p.IsVideo).ToList();
        if (items.Count > 0) new Slideshow(items, Math.Max(0, Current is { } c ? items.IndexOf(c) : 0)) { Owner = Win }.ShowDialog();
    }

    void OpenInEditor(object s, RoutedEventArgs e)
    {
        if (Current is not { } p) return;
        if (!p.Root.Online) { Status.Text = "Die Platte mit diesem Foto ist nicht verbunden"; return; }
        if (!p.IsVideo) { EditRequested?.Invoke(p); return; }
        try { Process.Start(new ProcessStartInfo(p.FullPath) { UseShellExecute = true }); }
        catch (Win32Exception x) { Status.Text = $"Video lässt sich nicht öffnen: {x.Message}"; }
    }

    void ItemDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && ItemsControl.ContainerFromElement((ItemsControl)s, (DependencyObject)e.OriginalSource) is ListBoxItem) OpenInEditor(s, e);
    }

    void PhotoMenuOpened(object s, RoutedEventArgs e)
    {
        var menu = (ContextMenu)s;
        menu.Items.Clear();
        var sel = Selected();
        if (sel.Count == 0) { menu.IsOpen = false; return; }
        void Add(string text, RoutedEventHandler h, ItemsControl? to = null, bool check = false) { var m = new MenuItem { Header = text.Replace("_", "__"), IsChecked = check }; m.Click += h; (to ?? menu).Items.Add(m); }
        menu.FontSize = 12 * Settings.Current.Scale;
        if (!Settings.Current.Advanced)
        {
            Add(sel[0].IsVideo ? "Abspielen" : "Bearbeiten", OpenInEditor);
            Add("Drucken", Print);
            Add("Löschen", Delete);
            return;
        }
        Add(sel[0].IsVideo ? "Abspielen" : "Im Editor öffnen", OpenInEditor);
        Add("Im Explorer zeigen", (_, _) => { if (File.Exists(sel[0].FullPath)) Process.Start("explorer.exe", $"/select,\"{sel[0].FullPath}\""); });
        menu.Items.Add(new Separator());
        var cats = new MenuItem { Header = "Kategorie" };
        foreach (var c in _lib.Categories)
        {
            bool all = sel.All(p => p.Cats?.Contains(c) == true);
            Add(c.Name, (_, _) => Assign(SelectedKnown(), c, !all), cats, all);
        }
        menu.Items.Add(cats);
        var stars = new MenuItem { Header = "Wertung" };
        for (int i = 5; i >= 0; i--) { int n = i; Add(n == 0 ? "Keine" : new string('★', n), (_, _) => Rate(n), stars); }
        menu.Items.Add(stars);
        Add("Ins Album", ToAlbum);
        if (_source.Person is { } who) Add($"Das ist nicht {who.Name}", async (_, _) => { _lib.NotPerson(sel, who); await _lib.AssignFacesAsync(); });
        var nameless = sel.Take(20).SelectMany(p => p.Faces ?? []).Where(f => f.Person is null).ToList();
        if (nameless.Count > 0) Add("Wer ist das?", async (_, _) => await AskNames(nameless));
        menu.Items.Add(new Separator());
        Add("Stapelverarbeitung…", OpenBatch);
        if (sel.Count(p => !p.IsVideo) > 1) { Add("Panorama erstellen…", OpenPanorama); Add("Collage erstellen…", OpenCollage); }
        Add("Exportieren…", Export);
        Add("Drucken…", Print);
        Add("Löschen", Delete);
    }

    // ---- Sonstiges ----

    /// <summary>Umgeschaltet: Modus oder Anzeigegröße.</summary>
    public event Action? ModeChanged;

    void AdvancedChanged(object s, RoutedEventArgs e) => SetAdvanced(Advanced.IsChecked == true);
    void MoreFunctions(object s, RoutedEventArgs e) => SetAdvanced(true);

    public void SetAdvanced(bool on)
    {
        Settings.Current.Advanced = on;
        Settings.Save();
        ModeChanged?.Invoke();
    }

    void PickScale(object s, RoutedEventArgs e)
    {
        Settings.Current.Scale = double.Parse((string)((FrameworkElement)s).Tag, System.Globalization.CultureInfo.InvariantCulture);
        Settings.Save();
        ModeChanged?.Invoke();
    }

    /// <summary>Der einfache Modus zeigt nur große Knöpfe, die Ordnerliste, den Kalender und das Foto.</summary>
    public void ApplyMode()
    {
        bool on = Settings.Current.Advanced;
        Advanced.IsChecked = on;
        Visibility more = on ? Visibility.Visible : Visibility.Collapsed, easy = on ? Visibility.Collapsed : Visibility.Visible;
        MenuBar.Visibility = IconBar.Visibility = PathBar.Visibility = ToolBottom.Visibility = more;
        EasyBar.Visibility = EasyBottom.Visibility = easy;
        foreach (var h in new[] { FoldersHeader, CategoryHeader, PersonsHeader, DbHeader, AlbumsHeader, InfoHeader, PreviewHeader }) h.Visibility = more;
        if (!on)
        {
            // Nichts darf versteckt weiterwirken: Suche, Optimieren und andere Ansichten zurücknehmen.
            if (OptimizeToggle.IsChecked == true) { OptimizeToggle.IsChecked = false; OptimizeChanged(this, new()); }
            ModeStrip.IsChecked = true;
            if (Search.Text != "") Search.Text = "";
            if (CalendarHeader.IsChecked != true) PhotosHeader.IsChecked = true;
        }
        AlbumVisible(this, new());
        Refresh();
    }

    void ShowHelp(object s, RoutedEventArgs e) => new HelpWindow { Owner = Win }.ShowDialog();

    async void AddPictures(object s, RoutedEventArgs e) => await AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));

    /// <summary>Zeigt ein gerade gespeichertes Foto, damit man das Ergebnis sofort sieht.</summary>
    public void ShowPhoto(string path)
    {
        if (Visible.FirstOrDefault(p => p.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } p) _view?.MoveCurrentTo(p);
    }

    void ShowKeys(object s, RoutedEventArgs e) => MessageBox.Show(Win,
        "S – ins Album\n1 bis 5 – Sterne vergeben, 0 – entfernen\nEingabe – im Editor öffnen\nO – Optimieren\nEntf – in den Papierkorb\nStrg+A – alles auswählen\nStrg+P – drucken\nF5 – Diashow, Esc beendet sie", "Tastenkürzel");

    void Exit(object s, RoutedEventArgs e) => Win.Close();

    void Keys(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox || _lib is null) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.P) { Print(s, e); e.Handled = true; return; }
        if (Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is TreeViewItem or ComboBox or ComboBoxItem) return;
        // Im einfachen Modus sollen versehentlich gedrückte Buchstaben und Ziffern nichts auslösen.
        if (!Settings.Current.Advanced && e.Key is not (Key.F5 or Key.Delete or Key.Enter)) return;
        e.Handled = true;
        if (e.Key == Key.S) ToAlbum(s, e);
        else if (e.Key == Key.O) ToggleOptimize(s, e);
        else if (e.Key == Key.F5) StartSlideshow(s, e);
        else if (e.Key == Key.Delete) { if (AlbumList.IsKeyboardFocusWithin) RemoveFromAlbum(s, e); else Delete(s, e); }
        else if (e.Key is >= Key.D0 and <= Key.D5) Rate(e.Key - Key.D0);
        else if (e.Key is >= Key.NumPad0 and <= Key.NumPad5) Rate(e.Key - Key.NumPad0);
        else if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem) OpenInEditor(s, e);
        else e.Handled = false;
    }
}
