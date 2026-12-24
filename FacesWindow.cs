using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace FotoStudio;

/// <summary>Zeigt ähnliche Gesichter und fragt nach dem Namen, eine Person nach der anderen.</summary>
public class FacesWindow : Window
{
    const int MaxShown = 18;
    readonly Library _lib;
    readonly TextBlock _title = new() { Text = "Wer ist das?", FontSize = 22, FontWeight = FontWeights.SemiBold };
    readonly TextBlock _hint = new() { Text = "Gehört ein Gesicht nicht dazu? Dann klicke es an.", Margin = new(0, 2, 0, 8) };
    readonly WrapPanel _faces = new();
    readonly TextBlock _more = new() { Margin = new(4, 2, 0, 0) };
    readonly Button _yes = new() { Padding = new(16, 6, 16, 6), Margin = new(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Left, FontSize = 15, Visibility = Visibility.Collapsed };
    readonly ComboBox _name = new() { IsEditable = true, FontSize = 16, MinWidth = 260, VerticalContentAlignment = VerticalAlignment.Center };
    readonly Button _save = new() { Content = "Speichern", IsDefault = true, Padding = new(20, 6, 20, 6), Margin = new(8, 0, 0, 0) };
    readonly Button _skip = new() { Content = "Weiß ich nicht", Padding = new(14, 6, 14, 6), Margin = new(8, 0, 0, 0) };
    readonly Button _never = new() { Content = "Unwichtig", Padding = new(14, 6, 14, 6), Margin = new(8, 0, 0, 0), ToolTip = "Fremde Leute oder kein Gesicht: nicht mehr danach fragen" };
    readonly Button _close = new() { Content = "Fertig", IsCancel = true, Padding = new(20, 6, 20, 6) };
    readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _ask;
    readonly CancellationTokenSource _stop = new();
    readonly List<Face>? _only;
    List<List<Face>> _groups = [];
    int _at = -1;
    Person? _guess;

    public bool Changed { get; private set; }
    public bool Ready { get; private set; }
    public int Questions => _groups.Count - _at;
    public string Status => _status.Text;
    internal IReadOnlyList<Face> Shown => _faces.Children.OfType<ToggleButton>().Select(b => (Face)b.DataContext).ToList();

    /// <summary>only: genau diese Gesichter einzeln abfragen, sonst alle unbekannten.</summary>
    public FacesWindow(Library lib, List<Face>? only = null)
    {
        _lib = lib;
        _only = only;
        Title = "Personen benennen";
        Width = 760; Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var row = new WrapPanel { Children = { new TextBlock { Text = "Name:", FontSize = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) }, _name, _save, _skip, _never } };
        _ask = new StackPanel { Margin = new(0, 10, 0, 0), Children = { _yes, row } };
        var bottom = new DockPanel { Margin = new(0, 14, 0, 0) };
        DockPanel.SetDock(_close, Dock.Right);
        bottom.Children.Add(_close); bottom.Children.Add(_status);
        var root = new DockPanel { Margin = new(16) };
        DockPanel.SetDock(bottom, Dock.Bottom); DockPanel.SetDock(_ask, Dock.Bottom);
        foreach (var e in new UIElement[] { _title, _hint }) DockPanel.SetDock(e, Dock.Top);
        root.Children.Add(bottom); root.Children.Add(_ask); root.Children.Add(_title); root.Children.Add(_hint);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new StackPanel { Children = { _faces, _more } } });
        Content = root;
        _ask.IsEnabled = false;
        _hint.Visibility = Visibility.Hidden;
        _status.Text = "Ähnliche Gesichter werden zusammengestellt …";
        Loaded += async (_, _) =>
        {
            try { _groups = _only?.Select(f => new List<Face> { f }).ToList() ?? await _lib.GroupFacesAsync(_stop.Token); }
            catch (OperationCanceledException) { return; }
            Next();
            Ready = true;
        };
        _save.Click += (_, _) => Save(_name.Text);
        _yes.Click += (_, _) => { if (_guess is { } g) Save(g.Name); };
        _skip.Click += (_, _) => Next();
        _never.Click += (_, _) => { if (Chosen() is { Count: > 0 } f) { _lib.IgnoreFaces(f); Changed = true; } Next(); };
        _close.Click += (_, _) => Close();
        Closed += (_, _) => _stop.Cancel();
    }

    List<Face> Chosen() => _faces.Children.OfType<ToggleButton>().Where(b => b.IsChecked != true).Select(b => (Face)b.DataContext).ToList();

    internal void Save(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) { _status.Text = "Bitte einen Namen eintippen."; _name.Focus(); return; }
        // Nur gezeigte Gesichter gelten als bestätigt; ähnliche ordnet das Programm danach selbst zu.
        if (Chosen() is { Count: > 0 } faces) { _lib.NameFaces(faces, name); Changed = true; }
        Next();
    }

    void Next()
    {
        _at++;
        _faces.Children.Clear();
        _guess = null;
        if (_at >= _groups.Count)
        {
            _ask.Visibility = _hint.Visibility = _more.Visibility = Visibility.Collapsed;
            _title.Text = _groups.Count == 0 ? "Keine unbekannten Gesichter" : "Das waren alle";
            _status.Text = "";
            _close.IsDefault = true;
            return;
        }
        var group = _groups[_at];
        foreach (var f in group.Take(MaxShown)) _faces.Children.Add(Tile(f));
        _more.Text = group.Count > MaxShown ? $"und {group.Count - MaxShown:N0} weitere, die sehr ähnlich aussehen" : "";
        _hint.Visibility = group.Count > 1 ? Visibility.Visible : Visibility.Hidden;
        _guess = _lib.Suggest(group);
        _yes.Content = $"Ja, das ist {_guess?.Name.Replace("_", "__")}";
        _yes.Visibility = _guess is null ? Visibility.Collapsed : Visibility.Visible;
        _name.ItemsSource = _lib.Persons.Select(p => p.Name).ToList();
        _name.Text = "";
        _ask.IsEnabled = true;
        int left = _groups.Count - _at;
        _status.Text = left == 1 ? "Das ist die letzte Frage." : $"Noch {left:N0} Fragen. Du kannst jederzeit aufhören und später weitermachen.";
        _name.Focus();
    }

    static ToggleButton Tile(Face f)
    {
        var img = new Image { Width = 100, Height = 100, Stretch = Stretch.UniformToFill };
        img.SetBinding(Image.SourceProperty, new Binding(nameof(Face.Image)));
        var cross = new TextBlock { Text = "✕", FontSize = 56, Foreground = Brushes.Red, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var b = new ToggleButton { DataContext = f, Margin = new(3), Padding = new(3), Content = new Grid { Children = { img, cross } }, ToolTip = $"{f.Photo.Name}, {f.Photo.Date:dd.MM.yyyy}\nAnklicken, wenn es jemand anderes ist" };
        b.Checked += (_, _) => { img.Opacity = 0.3; cross.Visibility = Visibility.Visible; };
        b.Unchecked += (_, _) => { img.Opacity = 1; cross.Visibility = Visibility.Collapsed; };
        return b;
    }
}
