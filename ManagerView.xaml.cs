using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

public partial class ManagerView : UserControl
{
    record Selection(string Title, List<Photo> Photos);

    readonly Stack<Selection> _history = new();
    Selection _current = new("", []);
    ICollectionView? _view;
    Photo? _optimizing;
    BitmapSource? _optimizeBase;
    bool _resetting;

    public event Action<Photo>? EditRequested;

    public Photo? Current => _view?.CurrentItem as Photo;

    public ManagerView()
    {
        InitializeComponent();
        BuildAccordion();
        FillNavigation();
        BuildStars();
        AlbumList.ItemsSource = Demo.Album;
        Demo.Album.CollectionChanged += (_, _) => UpdateAlbumInfo();
        UpdateAlbumInfo();
        FolderList.SelectedIndex = 0;
        PhotosHeader.IsChecked = true;
        Status.Text = "Entwurf mit Beispielbildern";
    }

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

    static TreeViewItem Node(string text, IEnumerable<Photo>? photos = null, params TreeViewItem[] children)
    {
        var n = new TreeViewItem { Header = text, IsExpanded = true, Tag = photos?.ToList() };
        foreach (var c in children) n.Items.Add(c);
        return n;
    }

    void FillNavigation()
    {
        var all = Demo.All;
        FolderList.ItemsSource = Demo.Folders.ToList();

        TreeViewItem FolderNode(string f) => Node(f, all.Where(p => p.Folder == f));
        FolderTree.Items.Add(Node("Dieser PC", null,
            Node("Bilder (C:)", all.Where(p => !p.Offline), FolderNode("Sommerurlaub"), FolderNode("Wanderung"), FolderNode("Abende am See")),
            Node("Externe Platte (E:) – nicht verbunden", all.Where(p => p.Offline), FolderNode("Archiv (Platte E:)"))));

        foreach (var y in all.GroupBy(p => p.Date.Year).OrderByDescending(g => g.Key))
            CalendarTree.Items.Add(Node($"{y.Key}", y,
                y.GroupBy(p => p.Date.Month).Select(m => Node($"{m.First().Date:MMMM}", m,
                    m.GroupBy(p => p.Date.Day).Select(d => Node($"{d.First().Date:dd. MMMM}", d)).ToArray())).ToArray()));

        CategoryTree.Items.Add(Node("Meine Wertung", null,
            Enumerable.Range(1, 5).Reverse().Select(r => Node(new string('★', r), all.Where(p => p.Rating == r))).ToArray()));
        foreach (var c in all.GroupBy(p => p.Category)) CategoryTree.Items.Add(Node(c.Key, c));

        DbTree.Items.Add(Node("Alle Fotos", all));
        DbTree.Items.Add(Node("Ohne Wertung", all.Where(p => p.Rating == 0)));
        AlbumTree.Items.Add(new TreeViewItem { Header = "Meine Besten", Tag = Demo.Album });
    }

    void FolderPicked(object s, SelectionChangedEventArgs e)
    {
        if (FolderList.SelectedItem is FolderInfo f) Show(f.Name, Demo.All.Where(p => p.Folder == f.Name));
    }

    void TreePicked(object s, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeViewItem { Tag: IEnumerable<Photo> photos } n) Show((string)n.Header, photos);
    }

    void Show(string title, IEnumerable<Photo> photos, bool remember = true)
    {
        if (remember && _current.Title != "") _history.Push(_current);
        _current = new(title, photos.ToList());
        Refresh();
    }

    void Refresh()
    {
        if (Sort is null || ViewTitle is null) return;
        string q = Search.Text.Trim();
        // Eine Suche geht immer über den gesamten Bestand.
        IEnumerable<Photo> list = q == "" ? _current.Photos : Demo.All.Where(p =>
            $"{p.Name} {p.Folder} {p.Category}".Contains(q, StringComparison.CurrentCultureIgnoreCase));
        list = Sort.SelectedIndex switch
        {
            1 => list.OrderBy(p => p.Date),
            2 => list.OrderByDescending(p => p.Rating),
            _ => list.OrderBy(p => p.Name),
        };
        var items = list.ToList();
        if (_view is not null) _view.CurrentChanged -= CurrentChanged;
        _view = CollectionViewSource.GetDefaultView(items);
        _view.CurrentChanged += CurrentChanged;
        Strip.ItemsSource = Tiles.ItemsSource = Details.ItemsSource = items;
        _view.MoveCurrentToFirst();

        ViewTitle.Text = q == "" ? _current.Title : $"Suche nach „{q}“";
        ViewInfo.Text = items.Count == 0 ? "Keine Fotos gefunden" : $"{items.Count} Bilder | {items.Min(p => p.Date):MMMM yyyy}";
        PathBox.Text = $"Bilder › {ViewTitle.Text}";
        CurrentChanged(this, EventArgs.Empty);
    }

    void Back(object s, RoutedEventArgs e)
    {
        if (_history.TryPop(out var h)) Show(h.Title, h.Photos, remember: false);
    }

    void SearchChanged(object s, TextChangedEventArgs e) => Refresh();
    void SortChanged(object s, SelectionChangedEventArgs e) => Refresh();

    // ---- Anzeige ----

    void CurrentChanged(object? s, EventArgs e)
    {
        var p = Current;
        if (p != _optimizing) BeginOptimize(p);
        ShowImage(p?.Image);
        OfflineNote.Visibility = p?.OfflineVisibility ?? Visibility.Collapsed;
        InfoText.Text = p is null ? "" :
            $"Name: {p.Name}\nAbmessungen: {p.Dimensions}\nAufgenommen: {p.Date:dd.MM.yyyy HH:mm}\nOrdner: {p.Folder}\nKategorie: {p.Category}\nWertung: {(p.Rating == 0 ? "keine" : p.Stars)}";
        UpdateStars();
        if (p is not null) Strip.ScrollIntoView(p);
    }

    void ShowImage(BitmapSource? img) => Big.Source = SmallPreview.Source = img;

    void ViewMode(object s, RoutedEventArgs e)
    {
        if (Details is null) return; // Oberfläche wird noch aufgebaut
        SetMode(ModeTiles.IsChecked == true ? 1 : ModeList.IsChecked == true ? 2 : 0);
    }

    void MenuView(object s, RoutedEventArgs e) =>
        new[] { ModeStrip, ModeTiles, ModeList }[int.Parse((string)((FrameworkElement)s).Tag)].IsChecked = true;

    void SetMode(int m)
    {
        FrameworkElement[] views = [StripView, Tiles, Details];
        for (int i = 0; i < 3; i++) views[i].Visibility = i == m ? Visibility.Visible : Visibility.Collapsed;
    }

    void Previous(object s, RoutedEventArgs e) => Move(-1);
    void Next(object s, RoutedEventArgs e) => Move(1);

    void Move(int d)
    {
        if (_view is null) return;
        int i = _view.CurrentPosition + d;
        if (i >= 0 && i < Strip.Items.Count) _view.MoveCurrentToPosition(i);
    }

    void Rotate(object s, RoutedEventArgs e)
    {
        if (Current is not { } p) return;
        var r = new TransformedBitmap(p.Image, new RotateTransform(double.Parse((string)((FrameworkElement)s).Tag)));
        r.Freeze();
        p.Image = r;
        BeginOptimize(p);
        ShowImage(r);
    }

    // ---- Wertung und Album ----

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

    void Rate(int n)
    {
        foreach (var p in Selected()) p.Rating = n;
        CurrentChanged(this, EventArgs.Empty);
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

    List<Photo> Selected()
    {
        ListBox active = Tiles.IsVisible ? Tiles : Details.IsVisible ? Details : Strip;
        var sel = active.SelectedItems.Cast<Photo>().ToList();
        return sel.Count > 0 || Current is null ? sel : [Current];
    }

    void ToAlbum(object s, RoutedEventArgs e) => AddToAlbum();

    public void AddToAlbum()
    {
        var fresh = Selected().Where(p => !Demo.Album.Contains(p)).ToList();
        foreach (var p in fresh) Demo.Album.Add(p);
        Status.Text = fresh.Count == 0 ? "Schon im Album" : $"{fresh.Count} Bild(er) ins Album gelegt";
        if (fresh.Count > 0) AlbumList.ScrollIntoView(fresh[^1]);
    }

    void UpdateAlbumInfo() => AlbumInfo.Text = $"{Demo.Album.Count} Bilder";

    void AlbumVisible(object s, RoutedEventArgs e)
    {
        bool on = AlbumToggle.IsChecked == true;
        AlbumCol.Width = new GridLength(on ? 170 : 0);
        AlbumSplit.Width = new GridLength(on ? 5 : 0);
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
    }

    void BeginOptimize(Photo? p)
    {
        _optimizing = p;
        _optimizeBase = p?.Image;
        SetSliders(0, 0, 0);
    }

    void SetSliders(double b, double c, double s)
    {
        _resetting = true;
        OBright.Value = b; OContrast.Value = c; OSat.Value = s;
        _resetting = false;
    }

    void OptimizeSlider(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_resetting) ApplyOptimize();
    }

    void ApplyOptimize()
    {
        if (_optimizing is null || _optimizeBase is null) return;
        _optimizing.Image = Effects.Adjust(_optimizeBase, OBright.Value, OContrast.Value, OSat.Value);
        ShowImage(_optimizing.Image);
    }

    void AutoOptimize(object s, RoutedEventArgs e) { SetSliders(6, 18, 22); ApplyOptimize(); }

    void ResetOptimize(object s, RoutedEventArgs e) { SetSliders(0, 0, 0); ApplyOptimize(); }

    // ---- Sonstiges ----

    void AdvancedChanged(object s, RoutedEventArgs e)
    {
        // Wie im Original: der einfache Modus blendet Datenbank, Kategorien und Dateiinformation aus.
        var v = Advanced.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        foreach (var h in new[] { CategoryHeader, DbHeader, InfoHeader })
        {
            h.Visibility = v;
            if (v == Visibility.Collapsed) h.IsChecked = false;
        }
        DbMenu.Visibility = v;
    }

    void StartSlideshow(object s, RoutedEventArgs e)
    {
        var items = Strip.Items.Cast<Photo>().ToList();
        if (items.Count > 0) new Slideshow(items, Math.Max(0, _view!.CurrentPosition)) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    void OpenInEditor(object s, RoutedEventArgs e) { if (Current is { } p) EditRequested?.Invoke(p); }

    void ItemDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement((ItemsControl)s, (DependencyObject)e.OriginalSource) is ListBoxItem) OpenInEditor(s, e);
    }

    void BigClick(object s, MouseButtonEventArgs e) { if (e.ClickCount == 2) OpenInEditor(s, e); }

    void Later(object s, RoutedEventArgs e)
    {
        string? name = s is MenuItem m ? m.Header as string : (s as FrameworkElement)?.Tag as string;
        Status.Text = $"{name?.TrimEnd('…')}: im Entwurf noch ohne Funktion";
    }

    void ShowKeys(object s, RoutedEventArgs e) => MessageBox.Show(Window.GetWindow(this),
        "S – ins Album\n1 bis 5 – Sterne vergeben, 0 – entfernen\nEingabe – im Editor öffnen\nF5 – Diashow, Esc beendet sie", "Tastenkürzel");

    void Exit(object s, RoutedEventArgs e) => Window.GetWindow(this)?.Close();

    void Keys(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (e.Key == Key.S) AddToAlbum();
        else if (e.Key == Key.F5) StartSlideshow(s, e);
        else if (e.Key is >= Key.D0 and <= Key.D5) Rate(e.Key - Key.D0);
        else if (e.Key is >= Key.NumPad0 and <= Key.NumPad5) Rate(e.Key - Key.NumPad0);
        else if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem) OpenInEditor(s, e);
        else e.Handled = false;
    }
}
