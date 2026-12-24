using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace FotoStudio;

public partial class EditorView : UserControl
{
    record ArtItem(string Name, BitmapSource Thumb, ArtFilter Filter);
    record StripItem(string Name, BitmapSource Thumb, Effect Effect);
    /// <summary>Zeile der Ebenenliste; Id leer = Hintergrund.</summary>
    record LayerRow(Guid Id, string Title, bool Visible, bool CanHide);
    record Tool(string Name, string Glyph, string Color, string Hint, string EasyHint = "");

    static readonly Tool[] ToolSet =
    [
        new("Verschieben", "\uE8B0", "#333333", "Texte und eingefügte Bilder mit der Maus verschieben, Doppelklick ändert einen Text", "Links auswählen, was du machen möchtest."),
        new("Auswahl", "\uEF20", "#333333", "Rechteck aufziehen. Effekte und Pinsel wirken danach nur dort."),
        new("Zauberstab", "\u2726", "#333333", "Fläche mit ähnlicher Farbe anklicken"),
        new("Zuschneiden", "\uE7A8", "#1E5FA8", "Ausschnitt aufziehen, dann „Zuschneiden“ oder Eingabetaste", "Mit gedrückter Maustaste einen Rahmen um den Ausschnitt ziehen, dann auf „Zuschneiden“ klicken."),
        new("Horizont", "\uE7AD", "#1E5FA8", "Linie entlang des Horizonts oder einer senkrechten Kante ziehen", "Mit gedrückter Maustaste eine Linie ziehen, die eigentlich gerade sein müsste, zum Beispiel am Horizont."),
        new("Text", "\uE8D2", "#111111", "Ins Bild klicken und schreiben. Texte lassen sich mit der Maus verschieben.", "Ins Bild klicken und schreiben. Danach neben den Text klicken. Verschieben: Text mit der Maus ziehen."),
        new("Rote Augen", "\uE7B3", "#C0392B", "Kreis über die rote Pupille legen und klicken", "Den Kreis genau über das rote Auge halten und klicken."),
        new("Fleck entfernen", "\uE75C", "#2C6B2F", "Kreis über den Fleck legen und klicken, die Umgebung füllt ihn auf", "Den Kreis über den Fleck halten und klicken. Der Kreis soll etwas größer als der Fleck sein."),
        new("Objekt entfernen", "\uED60", "#C0392B", "Großzügig übermalen oder umranden, auch den Schatten, dann „Entfernen“ oder Eingabetaste", "Mit gedrückter Maustaste übermalen, was weg soll, auch den Schatten."),
        new("Weichzeichnen/Schärfen", "\uEB42", "#2A8FD0", "Über die Stelle malen"),
        new("Aufhellen/Abdunkeln", "\uE706", "#C78A00", "Über die Stelle malen"),
        new("Klonpinsel", "\uE8C8", "#2C6B2F", "Alt + Klick auf eine saubere Stelle, dann über den Fleck malen"),
        new("Pinsel", "\uE790", "#C0392B", "Mit der gewählten Farbe malen"),
        new("Pipette", "\uEF3C", "#333333", "Farbe aus dem Bild aufnehmen"),
    ];

    readonly DispatcherTimer _adjustTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly Border _colorSwatch = new() { Width = 26, Height = 22, BorderBrush = Brushes.Black, BorderThickness = new(1) };
    EditorDoc _doc = new(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null));
    WriteableBitmap _screen = null!;
    List<Photo> _siblings = [];
    Photo? _photo;
    string _source = "", _lastSaved = "";
    DateTime _taken;
    Tool _tool = ToolSet[0];
    bool _filling, _busy, _failed;

    // Einstellungen der Werkzeuge
    double _brush = 25, _objectBrush = 45, _soft = 40, _strength = 60, _tolerance = 20, _feather, _textPercent = 7;
    int _selectMode, _aspect;
    bool _second; // Schärfen statt Weichzeichnen, Abdunkeln statt Aufhellen
    string _font = "Segoe UI";
    bool _bold = true, _shadow = true;
    Color _color = Colors.White;

    public event Action? CloseRequested;
    public event Action<Photo>? PhotoPicked;
    /// <summary>Neue Bilddatei gespeichert.</summary>
    public event Action<string>? Saved;

    public EditorDoc Doc => _doc;
    public bool IsDirty => _doc.Dirty || _textBox is not null || Pending;
    /// <summary>Im einfachen Modus gilt, was man sieht: Eine offene Vorschau wird beim Speichern und Drucken übernommen.</summary>
    bool Pending => Easy && (ArtPanel.Visibility == Visibility.Visible || AdjustPanel.Visibility == Visibility.Visible && (ABright.Value != 0 || AContrast.Value != 0 || ASat.Value != 0 || ASharp.Value != 0));
    public bool IsBusy => _busy;

    Window Win => Window.GetWindow(this)!;

    public EditorView()
    {
        InitializeComponent();
        foreach (var t in ToolSet)
        {
            var b = new RadioButton { Style = (Style)FindResource("ToolToggle"), GroupName = "tools", ToolTip = t.Name, Tag = t,
                Content = new TextBlock { Style = (Style)FindResource("Ic"), Text = t.Glyph, Foreground = (Brush)new BrushConverter().ConvertFromString(t.Color)! } };
            if (t.Name == "Zauberstab") ((TextBlock)b.Content).FontFamily = new FontFamily("Segoe UI Symbol");
            AutomationProperties.SetName(b, t.Name);
            b.Checked += (_, _) => PickTool(t);
            Tools.Children.Add(b);
        }
        var color = new Button { Content = _colorSwatch, Style = (Style)FindResource("Flat"), ToolTip = "Farbe wählen", Margin = new(0, 6, 0, 0) };
        color.Click += (_, _) => OpenPalette(color);
        Tools.Children.Add(color);
        SetColor(_color);
        foreach (var fx in Effects.All)
        {
            var m = new MenuItem { Header = fx.Name };
            m.Click += async (_, _) => await ApplyEffect(fx);
            EffectMenu.Items.Add(m);
        }
        BuildEasyTools();
        _adjustTimer.Tick += (_, _) => { _adjustTimer.Stop(); ShowAdjustPreview(); };
        SelectTool("Verschieben");
    }

    // ---- Einfacher Modus ----

    void BuildEasyTools()
    {
        void Add(string text, string glyph, Action click, string? tool = null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Width = 144 };
            content.Children.Add(new TextBlock { Style = (Style)FindResource("Ic"), Text = glyph, Width = 30, Foreground = Brushes.SteelBlue });
            content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            ButtonBase b = tool is null ? new ToggleButton() : new RadioButton { GroupName = "easy", Tag = tool };
            b.Style = (Style)FindResource("EasyTool");
            if (glyph == "\u2220") ((TextBlock)content.Children[0]).FontFamily = new FontFamily("Segoe UI Symbol");
            b.Content = content;
            AutomationProperties.SetName(b, text);
            b.Click += (_, _) => { if (tool is null) ((ToggleButton)b).IsChecked = false; click(); };
            EasyTools.Children.Add(b);
        }
        void Pick(string name) { CloseAdjust(); SelectTool(name); }
        Add("Heller, Farbe", "\uE706", OpenAdjustPanel);
        Add("Zuschneiden", "\uE7A8", () => Pick("Zuschneiden"), "Zuschneiden");
        Add("Drehen", "\uE7AD", () => Direct("Gedreht", () => _doc.Turn(90)));
        Add("Gerade rücken", "\u2220", () => Pick("Horizont"), "Horizont");
        Add("Rote Augen", "\uE7B3", () => Pick("Rote Augen"), "Rote Augen");
        Add("Fleck entfernen", "\uE75C", () => Pick("Fleck entfernen"), "Fleck entfernen");
        Add("Etwas entfernen", "\uE8F8", () => Pick("Objekt entfernen"), "Objekt entfernen");
        Add("Text schreiben", "\uE8D2", () => Pick("Text"), "Text");
        Add("Als Gemälde", "\uE771", OpenArtPanel);
        Add("Effekte", "\uE790", () => { BottomStrip.Visibility = BottomStrip.IsVisible ? Visibility.Collapsed : Visibility.Visible; Dispatcher.BeginInvoke(Fit, DispatcherPriority.Loaded); });
    }

    static bool Easy => !Settings.Current.Advanced;

    public void ApplyMode()
    {
        EndTextEdit();
        Visibility more = Easy ? Visibility.Collapsed : Visibility.Visible;
        MenuBar.Visibility = IconBar.Visibility = StripSwitch.Visibility = more;
        EasyBar.Visibility = Easy ? Visibility.Visible : Visibility.Collapsed;
        OptionRow.MinHeight = Easy ? 46 : 34; // gleich hoch bei allen Werkzeugen, damit nichts springt
        CloseAdjust();
        PanelsChanged(this, new());
        SelectTool("Verschieben");
        BuildOptions();
    }

    void Nearer(object s, RoutedEventArgs e) => Zoom.Value = Math.Min(400, Zoom.Value * 1.5);

    public string LastSaved => _lastSaved;

    /// <summary>Speichert ohne Rückfrage neben dem Original; mehrfaches Speichern aktualisiert dieselbe neue Datei.</summary>
    public async Task<bool> SaveEasy()
    {
        if (Pending) { await ApplyAdjust(); if (_failed) return false; }
        if (ObjectMarks.Children.Count > 0) { Status.Text = "Noch nicht gespeichert: Bitte erst oben auf „Jetzt entfernen“ oder „Neu markieren“ klicken"; return false; }
        var path = _lastSaved != "" ? _lastSaved : Images.FreeName(SourceFolder, Path.GetFileNameWithoutExtension(_source) + "_bearbeitet.jpg");
        if (!await SaveTo(path)) return false;
        Status.Text = $"Gespeichert als „{Path.GetFileName(path)}“. Dein Original ist unverändert.";
        return true;
    }

    public void SelectTool(string name) => Tools.Children.OfType<RadioButton>().First(b => ((Tool)b.Tag).Name == name).IsChecked = true;

    // ---- Laden ----

    public void Load(Photo p, BitmapSource image, List<Photo> siblings)
    {
        _photo = p;
        _siblings = siblings;
        Open(new EditorDoc(image), p.FullPath, p.Date);
    }

    void Open(EditorDoc doc, string source, DateTime taken)
    {
        EndTextEdit();
        CloseAdjust();
        _doc = doc;
        _source = source;
        _taken = taken;
        _lastSaved = "";
        _cloneSource = null;
        doc.PixelsChanged += r => { if (doc == _doc) _screen.WritePixels(r, doc.Px, doc.W * 4, r.X, r.Y); };
        doc.Replaced += () => { if (doc == _doc) { NewScreen(); Fit(); } };
        doc.LayersChanged += () => { if (doc == _doc) ShowLayers(); };
        doc.MaskChanged += () => { if (doc == _doc) ShowMask(); };
        NewScreen();
        ShowLayers();
        ShowMask();
        if (ShowEffects.IsChecked == true) FillStrip(); else ShowEffects.IsChecked = true;
        PickTool(_tool);
        Status.Text = Path.GetFileName(source);
        Dispatcher.BeginInvoke(() => { Fit(); Focus(); }, DispatcherPriority.Loaded);
    }

    void NewScreen()
    {
        _screen = new WriteableBitmap(_doc.W, _doc.H, 96, 96, PixelFormats.Bgra32, null);
        _screen.WritePixels(new Int32Rect(0, 0, _doc.W, _doc.H), _doc.Px, _doc.W * 4, 0);
        Picture.Source = _screen;
        Work.Width = _doc.W;
        Work.Height = _doc.H;
        DragRect.Visibility = DragLine.Visibility = Visibility.Collapsed;
        ClearMarks();
        _crop = null;
    }

    void UpdateButtons()
    {
        UndoButton.IsEnabled = EasyUndo.IsEnabled = _doc.UndoName is not null || ObjectMarks.Children.Count > 0;
        RedoButton.IsEnabled = _doc.RedoName is not null;
        UndoButton.ToolTip = $"Rückgängig: {_doc.UndoName ?? "nichts"} (Strg+Z)";
        RedoButton.ToolTip = $"Wiederholen: {_doc.RedoName ?? "nichts"} (Strg+Y)";
    }

    /// <summary>Rechnet im Hintergrund und übernimmt das Ergebnis danach auf dem UI-Thread. Die Bedienung ist so lange gesperrt.</summary>
    async Task Compute(string what, Func<Action> work)
    {
        if (_busy) return;
        EndTextEdit();
        _busy = true;
        _failed = false;
        IsEnabled = false;
        Mouse.OverrideCursor = Cursors.Wait;
        Status.Text = $"{what} …";
        try
        {
            var commit = await Task.Run(work);
            commit();
            Status.Text = what;
        }
        catch (Exception x) when (x is OutOfMemoryException or IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or OverflowException)
        {
            _failed = true;
            Status.Text = $"{what}: fehlgeschlagen";
            Mouse.OverrideCursor = null;
            MessageBox.Show(Win, x is OutOfMemoryException ? "Der Arbeitsspeicher reicht dafür nicht aus." : x.Message, what, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            IsEnabled = true;
            _busy = false;
            UpdateButtons();
            Focus();
        }
    }

    // ---- Effekte und Bildkorrektur ----

    Task Filter(string name, Func<BitmapSource, BitmapSource> f)
    {
        var doc = _doc;
        return Compute(name, () => { var px = doc.Filter(f); return () => doc.Replace(name, px, doc.W, doc.H); });
    }

    public Task ApplyEffect(Effect fx) => Filter($"Effekt „{fx.Name}“", fx.Apply);

    async void OneClick(object s, RoutedEventArgs e) => await OneClick();

    public async Task OneClick()
    {
        if (PanelOpen) await ApplyAdjust(); // sonst verdeckt die Vorschau das Ergebnis
        await Filter("1 Klick", Batch.Improve);
    }

    BitmapSource? _small;
    byte[]? _smallMask;

    void OpenAdjust(object s, RoutedEventArgs e) => OpenAdjustPanel();

    public void OpenAdjustPanel()
    {
        if (AdjustPanel.Visibility == Visibility.Visible) return;
        ABright.Value = AContrast.Value = ASat.Value = ASharp.Value = 0;
        AdjustScope.Text = OpenPanel(AdjustPanel);
    }

    void OpenArt(object s, RoutedEventArgs e) => OpenArtPanel();

    public void OpenArtPanel()
    {
        if (_busy || ArtPanel.Visibility == Visibility.Visible) return;
        ArtScope.Text = OpenPanel(ArtPanel);
        Status.Text = ArtTitle.Text = Easy ? "Als Gemälde" : "Kunstfilter";
        ArtScope.Visibility = Easy ? Visibility.Collapsed : Visibility.Visible;
        var thumb = Shrink(_small!, 220.0 / Math.Max(_small!.PixelWidth, _small.PixelHeight));
        ArtList.ItemsSource = Art.All.Select(a => new ArtItem(a.Name, a.Apply(thumb), a)).ToList();
        ArtCoarse.Value = 50;
        ArtStrength.Value = 100;
        ArtList.SelectedIndex = 0; // zeigt gleich, was passiert
    }

    void ArtPicked(object s, SelectionChangedEventArgs e) 
    {
        if (!PanelOpen) return;
        if (ArtList.SelectedItem is null) ArtList.SelectedItem = e.RemovedItems[0]; // Strg + Klick darf nicht abwählen
        else ShowAdjustPreview();
    }

    bool PanelOpen => AdjustPanel.Visibility == Visibility.Visible || ArtPanel.Visibility == Visibility.Visible;

    /// <summary>Zeigt eine Aufgabe links anstelle der Werkzeuge und bereitet die verkleinerte Vorschau vor; liefert den Hinweis zum Wirkungsbereich.</summary>
    string OpenPanel(Border panel)
    {
        EndTextEdit();
        CloseAdjust();
        ClearMarks();
        double k = Math.Min(1, 1400.0 / Math.Max(_doc.W, _doc.H));
        _small = Shrink(_doc.ToBitmap(), k);
        _smallMask = null;
        if (_doc.Mask is { } m)
        {
            int w = _small.PixelWidth, h = _small.PixelHeight;
            _smallMask = new byte[w * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) _smallMask[y * w + x] = m[(int)((long)y * _doc.H / h) * _doc.W + (int)((long)x * _doc.W / w)];
        }
        ToolColumn.Visibility = EasyColumn.Visibility = Options.Visibility = Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
        return Easy ? "" : _doc.Mask is null ? "Wirkt auf das ganze Bild. Mit „Auswahl“ oder „Zauberstab“ kannst du es vorher eingrenzen." : "Wirkt nur auf den ausgewählten Bereich.";
    }

    static BitmapSource Shrink(BitmapSource b, double k)
    {
        if (k >= 1) return b;
        var c = new CachedBitmap(new TransformedBitmap(b, new ScaleTransform(k, k)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        c.Freeze();
        return c;
    }

    void AdjustChanged(object s, RoutedPropertyChangedEventArgs<double> e) { if (_small is not null && PanelOpen) _adjustTimer.Start(); }

    Func<BitmapSource, BitmapSource> AdjustFilter()
    {
        if (ArtPanel.Visibility == Visibility.Visible)
        {
            var art = ((ArtItem)ArtList.SelectedItem).Filter;
            double coarse = ArtCoarse.Value, strength = ArtStrength.Value;
            return img => art.Apply(img, coarse, strength);
        }
        double b = ABright.Value, c = AContrast.Value, sat = ASat.Value, sharp = ASharp.Value;
        return img =>
        {
            if (b != 0 || c != 0 || sat != 0) img = Effects.Adjust(img, b, c, sat);
            return sharp != 0 ? Effects.Sharpen(img, sharp) : img;
        };
    }

    void ShowAdjustPreview()
    {
        if (_small is null) return;
        var img = AdjustFilter()(_small);
        if (_smallMask is not null)
        {
            var (d, stride) = Effects.Read(img);
            EditorDoc.Blend(Effects.Read(_small).Data, d, _smallMask);
            img = Effects.Write(img.PixelWidth, img.PixelHeight, d, stride);
        }
        PreviewImage.Source = img;
        PreviewImage.Visibility = Visibility.Visible;
    }

    async void ApplyAdjust(object s, RoutedEventArgs e) => await ApplyAdjust();

    public async Task ApplyAdjust()
    {
        var f = AdjustFilter();
        if (ArtPanel.Visibility == Visibility.Visible)
        {
            var name = ((ArtItem)ArtList.SelectedItem).Name;
            CloseAdjust();
            await Filter($"Kunstfilter „{name}“", f);
            return;
        }
        bool any = ABright.Value != 0 || AContrast.Value != 0 || ASat.Value != 0 || ASharp.Value != 0;
        CloseAdjust();
        if (any) await Filter("Helligkeit, Farbe und Schärfe", f);
    }

    void CancelAdjust(object s, RoutedEventArgs e) => CloseAdjust();

    void CloseAdjust()
    {
        _adjustTimer.Stop();
        _small = null;
        PreviewImage.Source = null;
        PreviewImage.Visibility = AdjustPanel.Visibility = ArtPanel.Visibility = Visibility.Collapsed;
        ArtList.ItemsSource = null;
        Options.Visibility = Visibility.Visible;
        ToolColumn.Visibility = Easy ? Visibility.Collapsed : Visibility.Visible;
        EasyColumn.Visibility = Easy ? Visibility.Visible : Visibility.Collapsed;
    }

    // Diese Schritte messen Ebenen aus und laufen deshalb auf dem UI-Thread.
    void Direct(string name, Action a)
    {
        if (_busy) return;
        EndTextEdit();
        CloseAdjust();
        Mouse.OverrideCursor = Cursors.Wait;
        try { a(); Status.Text = name; }
        catch (OutOfMemoryException) { MessageBox.Show(Win, "Der Arbeitsspeicher reicht dafür nicht aus.", name); }
        finally { Mouse.OverrideCursor = null; UpdateButtons(); }
    }

    void Turn(object s, RoutedEventArgs e) => Direct("Gedreht", () => _doc.Turn(int.Parse((string)((FrameworkElement)s).Tag)));
    void Mirror(object s, RoutedEventArgs e) => Direct("Gespiegelt", _doc.Mirror);

    void Resize(object s, RoutedEventArgs e)
    {
        var text = Dialogs.Ask(Win, "Größe ändern", $"Neue Breite in Bildpunkten (jetzt {_doc.W} × {_doc.H}, das Seitenverhältnis bleibt):", $"{_doc.W}");
        if (text is null) return;
        if (!int.TryParse(text, out int w) || w < 16 || w > 20000 || (long)w * w * _doc.H / _doc.W > 150_000_000) { Status.Text = "Größe ändern: ungültige Breite"; return; }
        if (w != _doc.W) Direct("Größe geändert", () => _doc.Resize(w, Math.Max(1, (int)Math.Round((double)w * _doc.H / _doc.W))));
    }

    void UndoClick(object s, RoutedEventArgs e) => Undo();
    void RedoClick(object s, RoutedEventArgs e) => Redo();
    public void Undo()
    {
        if (_busy || _stroke is not null) return;
        if (ObjectMarks.Children.Count > 0) { ObjectMarks.Children.RemoveAt(ObjectMarks.Children.Count - 1); _down = null; Status.Text = "Markierung zurückgenommen"; UpdateButtons(); return; }
        EndTextEdit(); CloseAdjust(); if (_doc.Undo() is { } n) Status.Text = $"Rückgängig: {n}"; UpdateButtons(); }
    public void Redo() { if (_busy || _stroke is not null) return; EndTextEdit(); CloseAdjust(); if (_doc.Redo() is { } n) Status.Text = $"Wiederholt: {n}"; UpdateButtons(); }

    // ---- Werkzeugoptionen ----

    void PickTool(Tool t)
    {
        EndTextEdit();
        _tool = t;
        ClearMarks();
        foreach (var r in EasyTools.Children.OfType<RadioButton>()) r.IsChecked = (string)r.Tag == t.Name;
        DragRect.Visibility = BrushRing.Visibility = SourceRing.Visibility = Visibility.Collapsed;
        _crop = null;
        Work.Cursor = t.Name switch { "Verschieben" => null, "Text" => Cursors.IBeam, _ => Cursors.Cross };
        BuildOptions();
        Status.Text = t.Name;
    }

    void BuildOptions()
    {
        Options.Children.Clear();
        if (Easy) Options.Children.Add(new TextBlock { Text = _tool.EasyHint, FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 3, 14, 3) });
        else Options.Children.Add(new TextBlock { Text = _tool.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 14, 0) });
        switch (_tool.Name)
        {
            case "Verschieben" when SelectedLayer is { } l: LayerOptions(l); break;
            case "Auswahl": SelectOptions(); break;
            case "Zauberstab": Slide("Toleranz", 0, 100, _tolerance, v => _tolerance = v); SelectOptions(); break;
            case "Zuschneiden":
                if (!Easy) Choice(["Freies Format", "Wie Original", "1 : 1", "4 : 3", "3 : 2 (10 × 15 cm)", "16 : 9"], _aspect, i => _aspect = i);
                Press("Zuschneiden", ApplyCrop);
                break;
            case "Text": TextOptions(); break;
            case "Rote Augen" or "Fleck entfernen": BrushSlider(); break;
            case "Objekt entfernen": BrushSlider(); Press(Easy ? "Jetzt entfernen" : "Entfernen", async () => await RemoveMarked()); Press("Neu markieren", ClearMarks); break;
            case "Weichzeichnen/Schärfen": Choice(["Weichzeichnen", "Schärfen"], _second ? 1 : 0, i => _second = i == 1); BrushSlider(); Slide("Stärke", 5, 100, _strength, v => _strength = v); break;
            case "Aufhellen/Abdunkeln": Choice(["Aufhellen", "Abdunkeln"], _second ? 1 : 0, i => _second = i == 1); BrushSlider(); Slide("Stärke", 5, 100, _strength, v => _strength = v); break;
            case "Klonpinsel": BrushSlider(); Slide("Weiche Kante", 0, 100, _soft, v => _soft = v); break;
            case "Pinsel": BrushSlider(); Slide("Weiche Kante", 0, 100, _soft, v => _soft = v); Slide("Deckkraft", 5, 100, _strength, v => _strength = v); break;
        }
        if (!Easy) Options.Children.Add(new TextBlock { Text = _tool.Hint, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0), Foreground = Brushes.DimGray });
    }

    void Slide(string label, double min, double max, double value, Action<double> set)
    {
        Options.Children.Add(new TextBlock { Text = label + ":", VerticalAlignment = VerticalAlignment.Center, Margin = new(6, 0, 4, 0) });
        var s = new Slider { Width = 90, Minimum = min, Maximum = max, Value = value, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(s, label);
        s.ValueChanged += (_, e) => set(e.NewValue);
        Options.Children.Add(s);
    }

    void Choice(string[] items, int selected, Action<int> set)
    {
        var c = new ComboBox { ItemsSource = items, SelectedIndex = selected, Margin = new(0, 0, 6, 0), MinWidth = 100, VerticalAlignment = VerticalAlignment.Center };
        c.SelectionChanged += (_, _) => { set(c.SelectedIndex); Focus(); };
        Options.Children.Add(c);
    }

    void Press(string text, Action a)
    {
        var b = new Button { Content = text, Padding = new(12, 2, 12, 2), Margin = new(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        if (Easy) (b.FontSize, b.Padding) = (15, new(14, 5, 14, 5));
        b.Click += (_, _) => a();
        Options.Children.Add(b);
    }

    void Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = value, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 0, 0) };
        c.Click += (_, _) => set(c.IsChecked == true);
        Options.Children.Add(c);
    }

    void BrushSlider() => Slide(Easy ? "Größe des Kreises" : "Pinselgröße", 1, 100, BrushSize, v => { if (ObjectTool) _objectBrush = v; else _brush = v; });

    void SelectOptions()
    {
        Choice(["Neue Auswahl", "Hinzufügen", "Abziehen"], _selectMode, i => _selectMode = i);
        Slide("Weiche Kante", 0, 100, _feather, v => _feather = v);
        Press("Aufheben", () => _doc.SetMask(null));
    }

    void TextOptions()
    {
        if (Easy)
        {
            Slide("Größe", 1, 40, _textPercent, v => { _textPercent = v; ChangeText("Textgröße", l => l with { Size = TextSize }, "size"); });
            foreach (var (name, c) in new[] { ("Weiß", Colors.White), ("Schwarz", Colors.Black), ("Gelb", Colors.Gold), ("Rot", Colors.Red), ("Blau", Colors.RoyalBlue) })
            {
                var b = new Button { Width = 26, Height = 26, Margin = new(3, 0, 0, 0), Background = new SolidColorBrush(c), ToolTip = name };
                AutomationProperties.SetName(b, name);
                b.Click += (_, _) => UseColor(c);
                Options.Children.Add(b);
            }
            Press("Text entfernen", () => RemoveLayer(this, new()));
            return;
        }
        var fonts = Fonts.SystemFontFamilies.Select(f => f.Source).Order().ToArray();
        Choice(fonts, Array.IndexOf(fonts, _font), i => { _font = fonts[i]; ChangeText("Schriftart", l => l with { Font = _font }); });
        Slide("Größe", 1, 40, _textPercent, v => { _textPercent = v; ChangeText("Textgröße", l => l with { Size = TextSize }, "size"); });
        Check("Fett", _bold, v => { _bold = v; ChangeText("Fett", l => l with { Bold = v }); });
        Check("Schatten", _shadow, v => { _shadow = v; ChangeText("Schatten", l => l with { Shadow = v }); });
    }

    void LayerOptions(LayerData l)
    {
        if (l.Image is null) { TextOptions(); return; }
        Slide("Bildgröße", 2, 200, l.Width / _doc.W * 100, v => ChangeLayer("Bildgröße", x => x with { Width = _doc.W * v / 100 }, "width"));
    }

    double TextSize => Math.Max(6, _doc.H * _textPercent / 100);
    /// <summary>Radius in Bildpunkten; quadratisch, damit kleine Pinsel fein einstellbar sind.</summary>
    double BrushRadius => 1 + _doc.W * 0.15 * (BrushSize / 100) * (BrushSize / 100);
    bool ObjectTool => _tool.Name == "Objekt entfernen";
    /// <summary>Zum Entfernen ein eigener, breiterer Pinsel: bleibt der Rand eines Objekts stehen, sieht man ihn.</summary>
    double BrushSize => ObjectTool ? _objectBrush : _brush;

    // ---- Farbe ----

    void SetColor(Color c) { _color = c; _colorSwatch.Background = new SolidColorBrush(c); }

    void OpenPalette(UIElement at)
    {
        string[] colors = ["#FFFFFF", "#C0C0C0", "#808080", "#404040", "#000000", "#7A3E00", "#C0392B", "#FF0000", "#FF7F00", "#FFD000", "#FFFF60", "#F5D7B0",
            "#1B5E20", "#2FA52F", "#9BE15D", "#008080", "#40C8E0", "#A8D8F8", "#12308A", "#1F78D6", "#6A3FB5", "#C050C8", "#FF60A0", "#FFC0D0"];
        var grid = new UniformGrid { Columns = 6 };
        var pop = new Popup { PlacementTarget = at, Placement = PlacementMode.Right, StaysOpen = false };
        foreach (var c in colors)
        {
            var col = (Color)ColorConverter.ConvertFromString(c);
            var b = new Button { Width = 26, Height = 26, Margin = new(1), Background = new SolidColorBrush(col), ToolTip = c };
            b.Click += (_, _) => { pop.IsOpen = false; UseColor(col); };
            grid.Children.Add(b);
        }
        var more = new Button { Content = "Weitere Farben…", Padding = new(4), Margin = new(1, 4, 1, 1) };
        more.Click += (_, _) => { pop.IsOpen = false; if (AskColor(_color) is { } c) UseColor(c); };
        pop.Child = new Border { Background = Brushes.WhiteSmoke, BorderBrush = Brushes.Gray, BorderThickness = new(1), Padding = new(6), Child = new StackPanel { Children = { grid, more } } };
        pop.IsOpen = true;
    }

    void UseColor(Color c) { SetColor(c); ChangeText("Textfarbe", l => l with { Color = c }); }

    [StructLayout(LayoutKind.Sequential)]
    struct CHOOSECOLOR { public int size; public IntPtr owner, instance; public int rgb; public IntPtr custom; public int flags; public IntPtr data, hook, template; }
    [DllImport("comdlg32.dll")] static extern bool ChooseColor(ref CHOOSECOLOR c);

    Color? AskColor(Color start)
    {
        var custom = Marshal.AllocHGlobal(64);
        try
        {
            for (int i = 0; i < 16; i++) Marshal.WriteInt32(custom, i * 4, 0xFFFFFF);
            var c = new CHOOSECOLOR { size = Marshal.SizeOf<CHOOSECOLOR>(), owner = new WindowInteropHelper(Win).Handle, rgb = start.R | start.G << 8 | start.B << 16, custom = custom, flags = 3 };
            return ChooseColor(ref c) ? Color.FromRgb((byte)c.rgb, (byte)(c.rgb >> 8), (byte)(c.rgb >> 16)) : null;
        }
        finally { Marshal.FreeHGlobal(custom); }
    }

    // ---- Maus ----

    Point? _down;
    EditorDoc.Stroke? _stroke;
    Point? _cloneSource;
    Vector? _cloneOffset;
    Int32Rect? _crop;
    (LayerData Layer, FrameworkElement Element, Vector Grip)? _moving;

    async void WorkDown(object s, MouseButtonEventArgs e)
    {
        if (_textBox?.IsMouseOver == true) return;
        var done = PointerDown(e.GetPosition(Overlay), e.ClickCount, Keyboard.Modifiers == ModifierKeys.Alt);
        if (_down is not null || _moving is not null) Work.CaptureMouse(); // Ziehen auch über den Bildrand hinaus
        await done;
    }

    async void WorkMove(object s, MouseEventArgs e)
    {
        var p = e.GetPosition(Overlay);
        // Taste losgelassen, ohne dass wir es erfahren haben, etwa nach einem Fensterwechsel.
        if (e.LeftButton == MouseButtonState.Released && (_down is not null || _moving is not null)) await PointerUp(p);
        PointerMove(p);
    }

    async void WorkUp(object s, MouseButtonEventArgs e) => await PointerUp(e.GetPosition(Overlay));

    /// <summary>Punkte sind immer Bildpunkte des Fotos, unabhängig vom Zoom.</summary>
    public async Task PointerDown(Point p, int clicks = 1, bool alt = false)
    {
        if (_busy || PanelOpen) return;
        bool wasEditing = _textBox is not null;
        EndTextEdit();
        Focus();
        var hit = LayerAt(p);
        switch (_tool.Name)
        {
            case "Verschieben":
                if (hit is null) { LayerList.SelectedIndex = LayerList.Items.Count - 1; return; }
                SelectLayer(hit.Id);
                if (clicks == 2 && hit.Image is null) { EditText(hit); return; }
                var el = Overlay.Children.OfType<FrameworkElement>().First(x => (Guid)x.Tag == hit.Id);
                _moving = (hit, el, p - new Point(hit.X, hit.Y));
                return;
            case "Text":
                if (hit is { Image: null })
                {
                    // Ziehen verschiebt den Text, ein einfacher Klick öffnet ihn beim Loslassen.
                    SelectLayer(hit.Id);
                    _moving = (hit, Overlay.Children.OfType<FrameworkElement>().First(x => (Guid)x.Tag == hit.Id), p - new Point(hit.X, hit.Y));
                }
                else if (!wasEditing) AddText("", p); // der erste Klick daneben beendet nur das Schreiben
                return;
            case "Zauberstab":
                if (Inside(p)) await Wand(p);
                return;
            case "Pipette":
                if (Inside(p)) { int i = ((int)p.Y * _doc.W + (int)p.X) * 4; SetColor(Color.FromRgb(_doc.Px[i + 2], _doc.Px[i + 1], _doc.Px[i])); Status.Text = $"Farbe {_color.R}, {_color.G}, {_color.B} aufgenommen"; }
                return;
            case "Rote Augen":
                Status.Text = _doc.RedEye(p, BrushRadius) ? "Rotes Auge korrigiert" : "Hier ist nichts Rotes – Kreis genauer über die Pupille legen";
                UpdateButtons();
                return;
            case "Fleck entfernen":
                Status.Text = _doc.Heal(p, BrushRadius) ? "Fleck entfernt" : "Hier geht es nicht, bitte einen kleineren Kreis nehmen";
                UpdateButtons();
                return;
            case "Klonpinsel" when alt:
                _cloneSource = p;
                _cloneOffset = null;
                Status.Text = "Quelle gesetzt – jetzt über den Fleck malen";
                return;
            case "Klonpinsel" when _cloneSource is null:
                Status.Text = "Bitte zuerst mit Alt + Klick eine saubere Stelle als Quelle wählen";
                return;
        }
        _down = p;
        if (ObjectTool)
        {
            // Der zweite Punkt sorgt dafür, dass auch ein einzelner Klick sichtbar ist.
            ObjectMarks.Children.Add(new Polyline { Points = [p, p + new Vector(0.01, 0)], Stroke = Brushes.Red, StrokeThickness = 2 * BrushRadius,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round });
            UpdateButtons();
            return;
        }
        if (StartStroke(p) is { } st) { _stroke = st; st.To(p); }
    }

    EditorDoc.Stroke? StartStroke(Point p)
    {
        double r = BrushRadius, hard = 1 - _soft / 100, strength = _strength / 100;
        switch (_tool.Name)
        {
            case "Pinsel": return new(_doc, BrushKind.Paint, r, hard, strength, _color);
            case "Weichzeichnen/Schärfen": return new(_doc, _second ? BrushKind.Sharpen : BrushKind.Blur, r, 0.3, strength);
            case "Aufhellen/Abdunkeln": return new(_doc, _second ? BrushKind.Darken : BrushKind.Lighten, r, 0, strength * 0.8);
            case "Klonpinsel":
                _cloneOffset ??= _cloneSource!.Value - p; // bleibt für weitere Striche gleich, wie im Original
                return new(_doc, BrushKind.Clone, r, hard, 1, default, _cloneOffset.Value);
            default: return null;
        }
    }

    bool Inside(Point p) => p.X >= 0 && p.Y >= 0 && p.X < _doc.W && p.Y < _doc.H;

    LayerData? LayerAt(Point p)
    {
        var el = Overlay.Children.OfType<FrameworkElement>().LastOrDefault(x => x.IsVisible && new Rect(Canvas.GetLeft(x), Canvas.GetTop(x), x.ActualWidth, x.ActualHeight).Contains(p));
        return el is null ? null : _doc.Layers.FirstOrDefault(l => l.Id == (Guid)el.Tag);
    }

    public void PointerMove(Point p)
    {
        Position.Text = $"{p.X:0}, {p.Y:0}   ({_doc.W} × {_doc.H})";
        ShowRing(p);
        if (_moving is { } m) { Canvas.SetLeft(m.Element, p.X - m.Grip.X); Canvas.SetTop(m.Element, p.Y - m.Grip.Y); return; }
        if (_down is not { } a) return;
        if (_stroke is not null) { _stroke.To(p); return; }
        if (ObjectTool && ObjectMarks.Children.Count > 0)
        {
            var line0 = (Polyline)ObjectMarks.Children[^1];
            if ((p - line0.Points[^1]).Length > line0.StrokeThickness / 16) line0.Points.Add(p);
            return;
        }
        double line = 2 / Scale.ScaleX;
        if (_tool.Name == "Horizont")
        {
            (DragLine.X1, DragLine.Y1, DragLine.X2, DragLine.Y2, DragLine.StrokeThickness) = (a.X, a.Y, p.X, p.Y, line);
            DragLine.Visibility = Visibility.Visible;
        }
        else if (_tool.Name is "Auswahl" or "Zuschneiden")
        {
            var r = DragArea(a, p);
            Canvas.SetLeft(DragRect, r.X); Canvas.SetTop(DragRect, r.Y);
            DragRect.Width = r.Width; DragRect.Height = r.Height; DragRect.StrokeThickness = line;
            DragRect.Visibility = Visibility.Visible;
        }
    }

    Int32Rect DragArea(Point a, Point b)
    {
        a = new(Math.Clamp(a.X, 0, _doc.W), Math.Clamp(a.Y, 0, _doc.H));
        b = new(Math.Clamp(b.X, 0, _doc.W), Math.Clamp(b.Y, 0, _doc.H));
        double w = Math.Abs(b.X - a.X), h = Math.Abs(b.Y - a.Y);
        if (_tool.Name == "Zuschneiden" && _aspect > 0 && w > 0 && h > 0)
        {
            double k = _aspect switch { 1 => (double)_doc.W / _doc.H, 2 => 1, 3 => 4.0 / 3, 4 => 1.5, _ => 16.0 / 9 };
            if (_aspect > 2 && h > w) k = 1 / k; // Hochformat, wenn hochkant gezogen wird
            if (w / h > k) w = h * k; else h = w / k;
        }
        double x = b.X < a.X ? a.X - w : a.X, y = b.Y < a.Y ? a.Y - h : a.Y;
        int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
        return new(ix, iy, Math.Min(_doc.W - ix, (int)Math.Round(w)), Math.Min(_doc.H - iy, (int)Math.Round(h)));
    }

    public async Task PointerUp(Point p)
    {
        if (Work.IsMouseCaptured) Work.ReleaseMouseCapture();
        if (_moving is { } m)
        {
            _moving = null;
            var to = p - m.Grip;
            if ((to - new Point(m.Layer.X, m.Layer.Y)).Length > 0.5) _doc.UpdateLayer("Verschieben", m.Layer.Id, l => l with { X = to.X, Y = to.Y });
            else if (_tool.Name == "Text") EditText(m.Layer);
            UpdateButtons();
            return;
        }
        if (_down is not { } a) return;
        _down = null;
        if (_stroke is { } st) { _stroke = null; st.End(_tool.Name); UpdateButtons(); return; }
        if (ObjectTool) { Status.Text = Easy ? "Weiter übermalen oder oben auf „Jetzt entfernen“ klicken" : "Weiter markieren oder auf „Entfernen“ klicken"; return; }
        DragLine.Visibility = Visibility.Collapsed;
        if (_tool.Name == "Horizont")
        {
            if ((p - a).Length > 20 / Scale.ScaleX) Level(a, p);
            return;
        }
        var r = DragArea(a, p);
        if (r.Width < 3 || r.Height < 3) { DragRect.Visibility = Visibility.Collapsed; _crop = null; if (_tool.Name == "Auswahl" && _selectMode == 0) _doc.SetMask(null); return; }
        if (_tool.Name == "Zuschneiden") { _crop = r; Status.Text = Easy ? "Jetzt oben auf „Zuschneiden“ klicken" : $"Ausschnitt {r.Width} × {r.Height} – Eingabetaste zum Zuschneiden"; return; }
        DragRect.Visibility = Visibility.Collapsed;
        await SelectShape("Auswahl", () => _doc.RectMask(r));
    }

    void WorkLeave(object s, MouseEventArgs e) { BrushRing.Visibility = SourceRing.Visibility = Visibility.Collapsed; Position.Text = ""; }

    void ShowRing(Point p)
    {
        bool brush = _tool.Name is "Rote Augen" or "Fleck entfernen" or "Objekt entfernen" or "Weichzeichnen/Schärfen" or "Aufhellen/Abdunkeln" or "Klonpinsel" or "Pinsel";
        Place(BrushRing, brush ? p : null);
        Place(SourceRing, _tool.Name != "Klonpinsel" || _cloneSource is null ? null : _cloneOffset is { } o ? p + o : _cloneSource);

        void Place(Ellipse ring, Point? at)
        {
            ring.Visibility = at is null ? Visibility.Collapsed : Visibility.Visible;
            if (at is not { } c) return;
            double r = BrushRadius;
            ring.Width = ring.Height = 2 * r;
            ring.StrokeThickness = 1.5 / Scale.ScaleX;
            Canvas.SetLeft(ring, c.X - r); Canvas.SetTop(ring, c.Y - r);
        }
    }

    /// <summary>Dreht so, dass die gezogene Linie waagerecht oder senkrecht wird.</summary>
    public void Level(Point a, Point b)
    {
        double angle = Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;
        double off = angle - Math.Round(angle / 90) * 90;
        if (Math.Abs(off) > 0.05) Direct($"Um {-off:0.0}° gedreht", () => _doc.Straighten(-off));
    }

    public void ApplyCrop()
    {
        if (_crop is { } r) Direct("Zugeschnitten", () => _doc.Crop(r));
        else Status.Text = "Bitte zuerst im Bild einen Ausschnitt aufziehen";
    }

    // ---- Objekt entfernen ----

    void ClearMarks() { ObjectMarks.Children.Clear(); UpdateButtons(); }

    public Task RemoveMarked()
    {
        if (ObjectMarks.Children.Count == 0) { Status.Text = "Bitte zuerst im Bild markieren, was verschwinden soll"; return Task.CompletedTask; }
        var strokes = ObjectMarks.Children.OfType<Polyline>().Select(l => (l.Points.ToArray(), l.StrokeThickness / 2)).ToList();
        return RemoveArea(doc => doc.RemoveObject(doc.MarkMask(strokes), doc.Mask), false);
    }

    async void RemoveSelected(object s, RoutedEventArgs e) => await RemoveSelected();

    public Task RemoveSelected()
    {
        if (_doc.Mask is not { } m) { Status.Text = "Bitte zuerst mit „Auswahl“ oder „Zauberstab“ etwas auswählen"; return Task.CompletedTask; }
        return RemoveArea(doc => doc.RemoveObject(Array.ConvertAll(m, v => v > 127 ? (byte)255 : (byte)0)), true);
    }

    async Task RemoveArea(Func<EditorDoc, Action?> work, bool clearSelection)
    {
        var doc = _doc;
        bool ok = false;
        CloseAdjust();
        await Compute("Objekt entfernen", () =>
        {
            var commit = work(doc);
            return () =>
            {
                if (commit is null) return;
                commit();
                ClearMarks();
                if (clearSelection) doc.SetMask(null);
                ok = true;
            };
        });
        Status.Text = ok ? Easy ? "Entfernt. Reste einfach noch einmal übermalen. „Rückgängig“ holt alles zurück." : "Entfernt. Reste einfach noch einmal markieren, Strg+Z nimmt es zurück." : "Hier geht es nicht: Es ist zu viel vom Bild markiert";
    }

    // ---- Auswahl ----

    public Task Wand(Point p) => SelectShape("Zauberstab", () => _doc.WandMask((int)p.X, (int)p.Y, _tolerance));

    Task SelectShape(string name, Func<byte[]> shape)
    {
        var doc = _doc;
        int mode = _selectMode, feather = (int)(doc.W * 0.05 * _feather / 100);
        return Compute(name, () => { var m = shape(); return () => doc.Select(m, mode, feather); });
    }

    void InvertSelection(object s, RoutedEventArgs e) => _doc.InvertMask();
    void ClearSelection(object s, RoutedEventArgs e) => _doc.SetMask(null);

    // Nicht ausgewählte Bereiche werden abgedunkelt, die Grenze ist weiß.
    void ShowMask()
    {
        if (_doc.Mask is not { } m) { MaskImage.Visibility = Visibility.Collapsed; MaskImage.Source = null; return; }
        double k = Math.Min(1, 1600.0 / Math.Max(_doc.W, _doc.H));
        int w = Math.Max(1, (int)(_doc.W * k)), h = Math.Max(1, (int)(_doc.H * k)), dw = _doc.W, dh = _doc.H;
        var d = new byte[w * h * 4];
        byte At(int x, int y) => m[(int)((long)y * dh / h) * dw + (int)((long)x * dw / w)];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                byte v = At(x, y);
                int i = (y * w + x) * 4;
                bool edge = (x + 1 < w && At(x + 1, y) > 127 != v > 127) || (y + 1 < h && At(x, y + 1) > 127 != v > 127);
                if (edge) d[i] = d[i + 1] = d[i + 2] = d[i + 3] = 255;
                else { d[i] = 60; d[i + 3] = (byte)((255 - v) * 0.5); }
            }
        });
        MaskImage.Source = Effects.Write(w, h, d, w * 4);
        MaskImage.Visibility = Visibility.Visible;
    }

    // ---- Ebenen ----

    LayerData? SelectedLayer => LayerList.SelectedItem is LayerRow r ? _doc.Layers.FirstOrDefault(l => l.Id == r.Id) : null;

    void ShowLayers()
    {
        var keep = (LayerList.SelectedItem as LayerRow)?.Id ?? Guid.Empty;
        Overlay.Children.Clear();
        foreach (var l in _doc.Layers)
        {
            var e = l.Build();
            e.Tag = l.Id;
            if (l.Id == _editing?.Id) e.Visibility = Visibility.Hidden;
            Overlay.Children.Add(e);
        }
        _filling = true;
        LayerList.ItemsSource = _doc.Layers.Reverse().Select(l => new LayerRow(l.Id, l.Title, l.Visible, true)).Append(new LayerRow(Guid.Empty, "Hintergrund", true, false)).ToList();
        _filling = false;
        SelectLayer(keep);
        UpdateButtons();
    }

    void SelectLayer(Guid id) => LayerList.SelectedItem = LayerList.Items.Cast<LayerRow>().FirstOrDefault(r => r.Id == id) ?? LayerList.Items[^1];

    void LayerPicked(object s, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        var l = SelectedLayer;
        _filling = true;
        Transparency.IsEnabled = l is not null;
        Transparency.Value = 100 - (l?.Opacity ?? 1) * 100;
        _filling = false;
        if (l is { Image: null })
        {
            _font = l.Font; _bold = l.Bold; _shadow = l.Shadow; _textPercent = l.Size / _doc.H * 100;
            SetColor(l.Color);
        }
        // Optionen nicht mitten im Ziehen eines Reglers neu aufbauen.
        if (_tool.Name is "Verschieben" or "Text" && !Options.IsMouseCaptureWithin) BuildOptions();
    }

    void ChangeLayer(string name, Func<LayerData, LayerData> f, string? merge = null)
    {
        if (SelectedLayer is { } l) _doc.UpdateLayer(name, l.Id, f, merge is null ? null : $"{merge} {l.Id}");
    }

    void ChangeText(string name, Func<LayerData, LayerData> f, string? merge = null)
    {
        if (SelectedLayer is { Image: null }) ChangeLayer(name, f, merge);
        if (_textBox is not null && _editing is not null) StyleBox(f(_editing));
    }

    void TransparencyChanged(object s, RoutedPropertyChangedEventArgs<double> e) { if (!_filling) ChangeLayer("Transparenz", l => l with { Opacity = 1 - e.NewValue / 100 }, "opacity"); }

    void LayerVisible(object s, RoutedEventArgs e)
    {
        if (((FrameworkElement)s).DataContext is LayerRow r) _doc.UpdateLayer("Sichtbarkeit", r.Id, l => l with { Visible = !l.Visible });
    }

    void LayerUp(object s, RoutedEventArgs e) => MoveLayer(1);
    void LayerDown(object s, RoutedEventArgs e) => MoveLayer(-1);

    void MoveLayer(int d)
    {
        if (SelectedLayer is not { } l) { Status.Text = "Bitte rechts einen Text oder ein Bild wählen"; return; }
        var list = _doc.Layers.ToList();
        int i = list.IndexOf(l);
        if (i + d < 0 || i + d >= list.Count) return;
        list.RemoveAt(i);
        list.Insert(i + d, l);
        _doc.SetLayers("Reihenfolge", list);
    }

    void RemoveLayer(object s, RoutedEventArgs e)
    {
        EndTextEdit();
        if (SelectedLayer is { } l) _doc.SetLayers("Ebene entfernen", _doc.Layers.Where(x => x.Id != l.Id));
        else Status.Text = "Der Hintergrund kann nicht entfernt werden";
    }

    void AddTextLayer(object s, RoutedEventArgs e) { SelectTool("Text"); AddText("", new Point(_doc.W * 0.1, _doc.H * 0.1)); }

    public void AddText(string text, Point at)
    {
        if (_busy) return;
        var l = new LayerData { Text = text, Font = _font, Size = TextSize, Bold = _bold, Shadow = _shadow, Color = _color, X = at.X, Y = at.Y };
        if (text == "") { EditText(l); return; }
        _doc.SetLayers("Text", [.. _doc.Layers, l]);
        SelectLayer(l.Id);
    }

    async void AddImageLayer(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Title = "Bild einfügen", Filter = ImageFilter, InitialDirectory = SourceFolder };
        if (d.ShowDialog(Win) == true) await AddImage(d.FileName);
    }

    public Task AddImage(string path)
    {
        var doc = _doc;
        return Compute("Bild einfügen", () =>
        {
            var img = Images.Load(path, 4000);
            return () =>
            {
                double w = Math.Min(doc.W * 0.5, doc.H * 0.5 * img.PixelWidth / img.PixelHeight);
                var l = new LayerData { Image = img, ImageName = Path.GetFileName(path), Width = w, X = doc.W * 0.1, Y = doc.H * 0.1 };
                doc.SetLayers("Bild einfügen", [.. doc.Layers, l]);
                SelectTool("Verschieben");
                SelectLayer(l.Id);
            };
        });
    }

    // Geschrieben wird in einem Textfeld genau über der Ebene; erst beim Beenden entsteht ein Rückgängig-Schritt.
    TextBox? _textBox;
    LayerData? _editing;

    void EditText(LayerData l)
    {
        EndTextEdit();
        _editing = l;
        foreach (var e in Overlay.Children.OfType<FrameworkElement>().Where(e => (Guid)e.Tag == l.Id)) e.Visibility = Visibility.Hidden;
        _textBox = new TextBox { Text = l.Text, AcceptsReturn = true, BorderThickness = new(0), Padding = new(0), MinWidth = l.Size, Background = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)) };
        StyleBox(l);
        Canvas.SetLeft(_textBox, l.X - 2); // eigener Innenabstand des Textfelds
        Canvas.SetTop(_textBox, l.Y);
        EditCanvas.Children.Add(_textBox);
        var box = _textBox;
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
        Status.Text = "Text schreiben, danach neben den Text klicken oder Esc drücken";
    }

    void StyleBox(LayerData l)
    {
        _editing = l;
        _textBox!.FontFamily = new FontFamily(l.Font);
        _textBox.FontSize = l.Size;
        _textBox.FontWeight = l.Bold ? FontWeights.Bold : FontWeights.Normal;
        _textBox.Foreground = _textBox.CaretBrush = new SolidColorBrush(l.Color);
    }

    void EndTextEdit()
    {
        if (_textBox is null || _editing is null) return;
        var (text, l) = (_textBox.Text.TrimEnd(), _editing);
        EditCanvas.Children.Remove(_textBox);
        _textBox = null;
        _editing = null;
        bool exists = _doc.Layers.Any(x => x.Id == l.Id);
        if (text == "" && exists) _doc.SetLayers("Text entfernen", _doc.Layers.Where(x => x.Id != l.Id));
        else if (text != "" && !exists) _doc.SetLayers("Text", [.. _doc.Layers, l with { Text = text }]);
        else if (exists && _doc.Layers.First(x => x.Id == l.Id).Text != text) _doc.UpdateLayer("Text ändern", l.Id, x => x with { Text = text });
        else ShowLayers();
        if (text != "") SelectLayer(l.Id);
    }

    // ---- Untere Leiste ----

    void StripMode(object s, RoutedEventArgs e) { if (_screen is not null) FillStrip(); }

    void FillStrip()
    {
        _filling = true;
        if (ShowEffects.IsChecked == true)
        {
            var small = Shrink(_doc.ToBitmap(), 160.0 / _doc.W);
            StripList.ItemsSource = Effects.All.Select(f => new StripItem(f.Name, f.Apply(small), f)).ToList();
        }
        else
        {
            StripList.ItemsSource = _siblings;
            if (_photo is not null) StripList.ScrollIntoView(_photo);
        }
        _filling = false;
    }

    async void StripPicked(object s, SelectionChangedEventArgs e)
    {
        if (_filling || StripList.SelectedItem is not { } it) return;
        StripList.SelectedIndex = -1;
        if (it is StripItem fx) { CloseAdjust(); await ApplyEffect(fx.Effect); }
        else if (it is Photo p && p != _photo && await AskLeave()) PhotoPicked?.Invoke(p);
    }

    // ---- Öffnen, Speichern, Drucken ----

    static readonly string ImageFilter = "Bilder|*.jpg;*.jpeg;*.png;*.heic;*.heif;*.webp;*.bmp;*.tif;*.tiff;*.gif;" + Raw.Pattern;
    string SourceFolder => Path.GetDirectoryName(_source) is { } d && Directory.Exists(d) ? d : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

    async void OpenFile(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Title = "Foto oder Projekt öffnen", InitialDirectory = SourceFolder,
            Filter = "Fotos und Projekte|*.jpg;*.jpeg;*.png;*.heic;*.heif;*.webp;*.bmp;*.tif;*.tiff;*.gif;*.fotoprojekt;" + Raw.Pattern + "|Foto-Studio-Projekte|*.fotoprojekt|" + ImageFilter };
        if (d.ShowDialog(Win) != true || !await AskLeave()) return;
        if (d.FileName.EndsWith(".fotoprojekt", StringComparison.OrdinalIgnoreCase)) await OpenProject(d.FileName);
        else PhotoPicked?.Invoke(Photo.FromFile(new Root { Path = Path.GetDirectoryName(d.FileName)!, Online = true }, new FileInfo(d.FileName)));
    }

    public Task OpenProject(string path) => Compute("Projekt öffnen", () =>
    {
        var (doc, source, taken) = EditorDoc.LoadProject(path);
        return () => { _photo = null; Open(doc, source, taken); };
    });

    async void SaveImage(object s, RoutedEventArgs e) => await (Easy ? SaveEasy() : SaveWithDialog());

    async Task<bool> SaveWithDialog()
    {
        EndTextEdit();
        var folder = SourceFolder;
        var proposal = _lastSaved != "" ? _lastSaved : Images.FreeName(folder, Path.GetFileNameWithoutExtension(_source) + "_bearbeitet.jpg");
        var d = new SaveFileDialog { Title = "Als neue Datei speichern", InitialDirectory = Path.GetDirectoryName(proposal), FileName = Path.GetFileName(proposal),
            Filter = "JPEG-Bild|*.jpg|PNG-Bild (verlustfrei)|*.png", FilterIndex = proposal.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? 2 : 1, DefaultExt = ".jpg", AddExtension = true, OverwritePrompt = false };
        while (true)
        {
            if (d.ShowDialog(Win) != true) return false;
            if (Path.GetExtension(d.FileName).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png")) { MessageBox.Show(Win, "Bitte als .jpg oder .png speichern.", "Speichern"); continue; }
            if (!File.Exists(d.FileName)) break;
            // Überschreiben nur bei selbst erzeugten Bearbeitungen, nie bei Originalen.
            if (!MayOverwrite(d.FileName)) MessageBox.Show(Win, "Vorhandene Fotos werden nicht überschrieben. Bitte einen anderen Namen wählen.", "Speichern", MessageBoxButton.OK, MessageBoxImage.Information);
            else if (MessageBox.Show(Win, $"„{Path.GetFileName(d.FileName)}“ durch die neue Bearbeitung ersetzen?", "Speichern", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) break;
        }
        return await SaveTo(d.FileName);
    }

    bool MayOverwrite(string path) => !path.Equals(_source, StringComparison.OrdinalIgnoreCase)
        && (path.Equals(_lastSaved, StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(path).Contains("_bearbeitet", StringComparison.OrdinalIgnoreCase));

    public async Task<bool> SaveTo(string path)
    {
        EndTextEdit();
        if (File.Exists(path) && !MayOverwrite(path)) return false;
        var img = _doc.Flatten();
        var (source, taken, doc) = (_source, _taken, _doc);
        bool ok = false;
        await Compute("Gespeichert", () =>
        {
            // Erst vollständig unter vorläufigem Namen schreiben, dann umbenennen.
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Images.SavePng(img, tmp);
                else Images.SaveJpeg(img, tmp, source, taken);
                Images.Replace(tmp, path);
            }
            finally { File.Delete(tmp); }
            return () => { doc.Dirty = false; _lastSaved = path; ok = true; };
        });
        if (!ok) return false;
        Status.Text = $"Gespeichert: {path}";
        Saved?.Invoke(path);
        return true;
    }

    async void SaveProject(object s, RoutedEventArgs e)
    {
        EndTextEdit();
        var d = new SaveFileDialog { Title = "Projekt speichern", Filter = "Foto-Studio-Projekt|*.fotoprojekt", InitialDirectory = SourceFolder, FileName = Path.GetFileNameWithoutExtension(_source) + ".fotoprojekt" };
        if (d.ShowDialog(Win) == true) await SaveProject(d.FileName);
    }

    public Task SaveProject(string path)
    {
        if (!path.EndsWith(".fotoprojekt", StringComparison.OrdinalIgnoreCase)) path = Images.FreeName(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".fotoprojekt");
        EndTextEdit();
        var (doc, source, taken) = (_doc, _source, _taken);
        return Compute("Projekt gespeichert", () => { doc.SaveProject(path, source, taken); return () => doc.Dirty = false; });
    }

    async void Print(object s, RoutedEventArgs e)
    {
        if (Pending) { await ApplyAdjust(); if (_failed) return; }
        EndTextEdit();
        var img = _doc.Flatten();
        new PrintWindow([_ => img]) { Owner = Win }.ShowDialog();
    }

    /// <summary>Fragt bei ungespeicherten Änderungen nach; true = der Editor darf verlassen werden.</summary>
    public async Task<bool> AskLeave()
    {
        if (_busy) return false;
        EndTextEdit();
        if (!_doc.Dirty && !Pending) return true;
        switch (MessageBox.Show(Win, $"Möchtest du deine Änderungen speichern?\n\nSie werden als neues Foto gespeichert. Das Original „{Path.GetFileName(_source)}“ bleibt erhalten.", "Bearbeiten", MessageBoxButton.YesNoCancel, MessageBoxImage.Question))
        {
            case MessageBoxResult.Yes: return await (Easy ? SaveEasy() : SaveWithDialog());
            case MessageBoxResult.No: return true;
            default: return false;
        }
    }

    async void CloseEditor(object s, RoutedEventArgs e) { if (await AskLeave()) { CloseAdjust(); _doc.Dirty = false; CloseRequested?.Invoke(); } }

    // ---- Ansicht ----

    void PanelsChanged(object s, RoutedEventArgs e)
    {
        BottomStrip.Visibility = StripToggle.IsChecked == true && !Easy ? Visibility.Visible : Visibility.Collapsed;
        LayerPanel.Visibility = LayerToggle.IsChecked == true && !Easy ? Visibility.Visible : Visibility.Collapsed;
    }

    void ZoomChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ZoomText is null || Scale is null) return;
        Scale.ScaleX = Scale.ScaleY = Zoom.Value / 100;
        ZoomText.Text = $"{Zoom.Value:0} %";
        DragRect.StrokeThickness = 2 / Scale.ScaleX;
        // Beim Vergrößern einzelne Bildpunkte scharf zeigen.
        RenderOptions.SetBitmapScalingMode(Picture, Zoom.Value >= 200 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    void WheelZoom(object s, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        // Der Punkt unter der Maus bleibt an seiner Stelle.
        var p = e.GetPosition(Overlay);
        var at = e.GetPosition(Scroller);
        Zoom.Value *= e.Delta > 0 ? 1.2 : 1 / 1.2;
        Scroller.UpdateLayout();
        var now = Overlay.TranslatePoint(p, Scroller);
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset + now.X - at.X);
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + now.Y - at.Y);
    }

    void Zoom100(object s, RoutedEventArgs e) => Zoom.Value = 100;
    void ZoomFit(object s, RoutedEventArgs e) => Fit();

    void Fit()
    {
        if (Scroller.ActualWidth < 50) return;
        Zoom.Value = Math.Min(100, 100 * Math.Min((Scroller.ActualWidth - 30) / _doc.W, (Scroller.ActualHeight - 30) / _doc.H));
    }

    void Task_Click(object s, RoutedEventArgs e)
    {
        CloseAdjust();
        var name = (string)((FrameworkElement)s).Tag;
        if (name == "Aufhellen/Abdunkeln") _second = false;
        SelectTool(name);
        BuildOptions();
    }

    void Keys(object s, KeyEventArgs e)
    {
        if (_textBox is not null && _textBox.IsKeyboardFocused)
        {
            if (e.Key == Key.Escape) { EndTextEdit(); Focus(); e.Handled = true; }
            return; // Tasten gehören dem Textfeld
        }
        e.Handled = true;
        if (Keyboard.Modifiers == ModifierKeys.Control)
            switch (e.Key)
            {
                case Key.Z: Undo(); return;
                case Key.Y: Redo(); return;
                case Key.S: SaveImage(s, e); return;
                case Key.O: OpenFile(s, e); return;
                case Key.P: Print(s, e); return;
                case Key.I: _doc.InvertMask(); return;
            }
        else if (Keyboard.Modifiers == ModifierKeys.None)
            switch (e.Key)
            {
                case Key.Enter when _crop is not null: ApplyCrop(); return;
                case Key.Enter when ObjectMarks.Children.Count > 0: _ = RemoveMarked(); return;
                case Key.Escape:
                    if (PanelOpen) CloseAdjust();
                    else if (ObjectMarks.Children.Count > 0) ClearMarks();
                    else if (_crop is not null) { _crop = null; DragRect.Visibility = Visibility.Collapsed; }
                    else _doc.SetMask(null);
                    return;
                case Key.Delete when SelectedLayer is not null: RemoveLayer(s, e); return;
            }
        e.Handled = false;
    }
}
