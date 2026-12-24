using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FotoStudio;

public class Layer(string name, FrameworkElement element) : INotifyPropertyChanged
{
    string _name = name;
    public string Name { get => _name; set { _name = value; PropertyChanged?.Invoke(this, new(nameof(Name))); } }
    public FrameworkElement Element { get; } = element;
    public bool Visible
    {
        get => Element.Visibility == Visibility.Visible;
        set { Element.Visibility = value ? Visibility.Visible : Visibility.Hidden; PropertyChanged?.Invoke(this, new(nameof(Visible))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class EditorView : UserControl
{
    record StripItem(string Name, BitmapSource Thumb, Effect Effect);
    record Tool(string Name, string Glyph, string Color, string[] Options, string Hint);

    static readonly Tool[] ToolSet =
    [
        new("Verschieben", "\uE8B0", "#333333", [], "Texte mit der Maus verschieben"),
        new("Auswahl", "\uEF20", "#333333", ["Breite", "Höhe", "Weiche Kante"], "Rechteck aufziehen"),
        new("Zauberstab", "\u2726", "#333333", ["Toleranz", "Weiche Kante"], "Ähnliche Farben anklicken"),
        new("Zuschneiden", "\uE7A8", "#1E5FA8", ["Breite", "Höhe"], "Bildausschnitt aufziehen"),
        new("Horizont", "\uE7AD", "#1E5FA8", ["Winkel"], "Linie entlang des Horizonts ziehen"),
        new("Text", "\uE8D2", "#111111", ["Größe"], "Ins Bild klicken, um Text einzufügen"),
        new("Rote Augen", "\uE7B3", "#C0392B", ["Pinselgröße"], "Rotes Auge anklicken"),
        new("Weichzeichnen/Schärfen", "\uEB42", "#2A8FD0", ["Pinselgröße", "Stärke"], "Über die Stelle malen"),
        new("Aufhellen/Abdunkeln", "\uE706", "#C78A00", ["Pinselgröße", "Stärke"], "Über die Stelle malen"),
        new("Klonpinsel", "\uE8C8", "#2C6B2F", ["Pinselgröße", "Weiche Kante"], "Alt+Klick wählt die Quelle, dann malen"),
        new("Pinsel", "\uE790", "#C0392B", ["Pinselgröße", "Deckkraft"], "Mit der gewählten Farbe malen"),
        new("Pipette", "\uEF3C", "#333333", [], "Farbe aus dem Bild aufnehmen"),
    ];

    readonly ObservableCollection<Layer> _layers = [];
    readonly Stack<BitmapSource> _undo = new(), _redo = new();
    BitmapSource _original = null!, _image = null!;
    Photo? _photo;
    Tool _tool = ToolSet[0];
    double _textSize = 48;
    bool _filling;

    List<Photo> _siblings = [];

    public event Action? CloseRequested;
    public event Action<Photo>? PhotoPicked;

    public EditorView()
    {
        InitializeComponent();
        LayerList.ItemsSource = _layers;
        foreach (var t in ToolSet)
        {
            var b = new RadioButton { Style = (Style)FindResource("ToolToggle"), GroupName = "tools", ToolTip = t.Name, Tag = t,
                Content = new TextBlock { Style = (Style)FindResource("Ic"), Text = t.Glyph, Foreground = (Brush)new BrushConverter().ConvertFromString(t.Color)! } };
            System.Windows.Automation.AutomationProperties.SetName(b, t.Name);
            b.Checked += (_, _) => PickTool(t);
            Tools.Children.Add(b);
        }
        foreach (var fx in Effects.All)
        {
            var m = new MenuItem { Header = fx.Name };
            m.Click += (_, _) => Apply(fx);
            EffectMenu.Items.Add(m);
        }
        SelectTool("Verschieben");
    }

    public void SelectTool(string name) => Tools.Children.OfType<RadioButton>().First(b => ((Tool)b.Tag).Name == name).IsChecked = true;

    public void Load(Photo p, BitmapSource image, List<Photo> siblings)
    {
        _photo = p;
        _siblings = siblings;
        _original = _image = image;
        _undo.Clear();
        _redo.Clear();
        _layers.Clear();
        Overlay.Children.Clear();
        _layers.Add(new Layer("Hintergrund", Picture) { Visible = true });
        LayerList.SelectedIndex = 0;
        Picture.Opacity = 1;
        Display(image);
        if (ShowEffects.IsChecked == true) FillStrip(); else ShowEffects.IsChecked = true;
        Dispatcher.BeginInvoke(Fit, DispatcherPriority.Loaded);
    }

    // ---- Bild, Rückgängig ----

    void Display(BitmapSource img)
    {
        Picture.Source = _image = img;
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    void Change(BitmapSource next)
    {
        _undo.Push(_image);
        _redo.Clear();
        Display(next);
    }

    void Apply(Effect fx) { Change(fx.Apply(_image)); Status.Text = $"Effekt „{fx.Name}“ angewendet"; }

    void OneClick(object s, RoutedEventArgs e) { Change(Effects.Adjust(_image, 6, 18, 22)); Status.Text = "Bild automatisch verbessert"; }

    void UndoClick(object s, RoutedEventArgs e) => Undo();
    void RedoClick(object s, RoutedEventArgs e) => Redo();
    public void Undo() { if (_undo.TryPop(out var b)) { _redo.Push(_image); Display(b); Status.Text = "Rückgängig"; } }
    public void Redo() { if (_redo.TryPop(out var b)) { _undo.Push(_image); Display(b); Status.Text = "Wiederholt"; } }

    // ---- Werkzeuge ----

    void PickTool(Tool t)
    {
        _tool = t;
        Options.Children.Clear();
        Options.Children.Add(new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 14, 0) });
        foreach (var o in t.Options)
        {
            Options.Children.Add(new TextBlock { Text = o + ":", VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 4, 0) });
            var sl = new Slider { Width = 90, Minimum = 0, Maximum = 100, Value = 48, VerticalAlignment = VerticalAlignment.Center };
            if (t.Name == "Text") { sl.Minimum = 12; sl.Maximum = 160; sl.Value = _textSize; sl.ValueChanged += (_, e) => SetTextSize(e.NewValue); }
            Options.Children.Add(sl);
        }
        Options.Children.Add(new TextBlock { Text = t.Hint, VerticalAlignment = VerticalAlignment.Center, Margin = new(16, 0, 0, 0), Foreground = Brushes.DimGray });
        Status.Text = t.Name;
    }

    void SetTextSize(double v)
    {
        _textSize = v;
        if (LayerList.SelectedItem is Layer { Element: TextBox t }) t.FontSize = v;
    }

    void OverlayClick(object s, MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Overlay)) return;
        if (_tool.Name == "Text") AddText("Text", e.GetPosition(Overlay));
        else if (_tool.Name != "Verschieben") Status.Text = $"{_tool.Name}: im Entwurf noch ohne Funktion";
    }

    public void AddText(string text, Point at)
    {
        var box = new TextBox { Text = text, FontSize = _textSize, Foreground = Brushes.White, Background = Brushes.Transparent, BorderThickness = new(0),
            CaretBrush = Brushes.White, FontWeight = FontWeights.Bold, Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 2 } };
        Canvas.SetLeft(box, at.X);
        Canvas.SetTop(box, at.Y);
        var layer = new Layer($"Text: {text}", box);
        box.TextChanged += (_, _) => layer.Name = $"Text: {box.Text}";
        box.GotKeyboardFocus += (_, _) => LayerList.SelectedItem = layer;

        // Mit "Verschieben" wird gezogen, mit "Text" geschrieben.
        Point grip = default;
        box.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_tool.Name == "Text") return;
            LayerList.SelectedItem = layer;
            grip = e.GetPosition(box);
            box.CaptureMouse();
            e.Handled = true;
        };
        box.PreviewMouseMove += (_, e) =>
        {
            if (_tool.Name == "Text" || !box.IsMouseCaptured) return;
            var p = e.GetPosition(Overlay);
            Canvas.SetLeft(box, p.X - grip.X);
            Canvas.SetTop(box, p.Y - grip.Y);
        };
        box.PreviewMouseLeftButtonUp += (_, _) => { if (_tool.Name != "Text") box.ReleaseMouseCapture(); };

        Overlay.Children.Add(box);
        _layers.Insert(0, layer);
        LayerList.SelectedItem = layer;
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    // ---- Ebenen ----

    void AddLayer(object s, RoutedEventArgs e) { SelectTool("Text"); AddText("Text", new Point(_image.PixelWidth * 0.3, _image.PixelHeight * 0.4)); }

    void RemoveLayer(object s, RoutedEventArgs e)
    {
        if (LayerList.SelectedItem is not Layer l) return;
        if (l.Element == Picture) { Status.Text = "Der Hintergrund kann nicht entfernt werden"; return; }
        Overlay.Children.Remove(l.Element);
        _layers.Remove(l);
        LayerList.SelectedIndex = 0;
    }

    void LayerPicked(object s, SelectionChangedEventArgs e)
    {
        if (LayerList.SelectedItem is Layer l) Transparency.Value = 100 - l.Element.Opacity * 100;
    }

    void TransparencyChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LayerList?.SelectedItem is Layer l) l.Element.Opacity = 1 - e.NewValue / 100;
    }

    // ---- Untere Leiste ----

    void StripMode(object s, RoutedEventArgs e) { if (_photo is not null) FillStrip(); }

    void FillStrip()
    {
        _filling = true;
        if (ShowEffects.IsChecked == true)
        {
            var small = new TransformedBitmap(_original, new ScaleTransform(160.0 / _original.PixelWidth, 160.0 / _original.PixelWidth));
            StripList.ItemsSource = Effects.All.Select(f => new StripItem(f.Name, f.Apply(small), f)).ToList();
        }
        else StripList.ItemsSource = _siblings;
        _filling = false;
    }

    void StripPicked(object s, SelectionChangedEventArgs e)
    {
        if (_filling || StripList.SelectedItem is not { } it) return;
        StripList.SelectedIndex = -1;
        if (it is StripItem fx) Apply(fx.Effect);
        else if (it is Photo p && p != _photo)
        {
            if ((_undo.Count > 0 || _layers.Count > 1) && MessageBox.Show(Window.GetWindow(this),
                "Die Änderungen an diesem Bild gehen verloren. Trotzdem wechseln?", "Bild wechseln", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            PhotoPicked?.Invoke(p);
        }
    }

    // ---- Ansicht ----

    void PanelsChanged(object s, RoutedEventArgs e)
    {
        BottomStrip.Visibility = StripToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LayerPanel.Visibility = LayerToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    void ZoomChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ZoomText is null || Scale is null) return;
        Scale.ScaleX = Scale.ScaleY = Zoom.Value / 100;
        ZoomText.Text = $"{Zoom.Value:0} %";
    }

    void Zoom100(object s, RoutedEventArgs e) => Zoom.Value = 100;
    void ZoomFit(object s, RoutedEventArgs e) => Fit();

    void Fit()
    {
        if (Scroller.ActualWidth < 50) return;
        Zoom.Value = 100 * Math.Min((Scroller.ActualWidth - 30) / _image.PixelWidth, (Scroller.ActualHeight - 30) / _image.PixelHeight);
    }

    void WorkMove(object s, MouseEventArgs e)
    {
        var p = e.GetPosition(Picture);
        Status.Text = $"{_tool.Name}   ({p.X:0}, {p.Y:0})";
    }

    void CloseEditor(object s, RoutedEventArgs e)
    {
        if ((_undo.Count > 0 || _layers.Count > 1) && MessageBox.Show(Window.GetWindow(this),
            "Speichern ist im Entwurf noch nicht möglich, die Änderungen gehen verloren. Zurück zum Verwalten?", "Zurück", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        CloseRequested?.Invoke();
    }

    void Later(object s, RoutedEventArgs e)
    {
        string? name = s is MenuItem m ? m.Header as string : (s as FrameworkElement)?.Tag as string;
        Status.Text = $"{name?.TrimEnd('…')}: im Entwurf noch ohne Funktion";
    }

    void Keys(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.Z) { Undo(); e.Handled = true; }
        else if (e.Key == Key.Y) { Redo(); e.Handled = true; }
    }
}
