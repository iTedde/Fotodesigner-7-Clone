using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FotoStudio;

/// <summary>Bedienung: einfacher oder erweiterter Modus und Anzeigegröße. Neu eingerichtet startet das Programm einfach und groß.</summary>
public class Settings
{
    public bool Advanced { get; set; }
    public double Scale { get; set; } = 1.25;
    /// <summary>Neue Fotos nach Gesichtern durchsuchen; erst nach dem ersten Start von Hand.</summary>
    public bool Faces { get; set; }
    /// <summary>Letzte Sicherung, bei der alle Fotos dabei waren.</summary>
    public DateTime? LastBackup { get; set; }
    /// <summary>Ab wann an die nächste Sicherung erinnert wird.</summary>
    public DateTime? RemindBackup { get; set; }
    public bool BackupReminder { get; set; } = true;

    /// <summary>Ist eine Erinnerung fällig? Wer neu anfängt, hat erst einmal eine Woche Ruhe.</summary>
    public bool BackupDue(DateTime now)
    {
        if (!BackupReminder) return false;
        if (RemindBackup is null) { RemindBackup = LastBackup?.AddMonths(1) ?? now.AddDays(7); Save(); }
        return now >= RemindBackup;
    }

    public static Settings Current { get; set; } = new();
    static string? _file;

    public static void Load(string dir)
    {
        _file = Path.Combine(dir, "einstellungen.json");
        try { if (File.Exists(_file)) Current = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Current = new(); } // im Zweifel die einfache Ansicht
        Current.Scale = Math.Clamp(Current.Scale, 1, 1.5);
    }

    public static void Save()
    {
        if (_file is null) return;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(Current)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // gilt dann nur bis zum Beenden
    }

    /// <summary>Vergrößert auch alle Unterfenster, ohne dass jedes selbst daran denken muss.</summary>
    public static void ScaleDialogs() => EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
    {
        if (s is not Window w || w is MainWindow or Slideshow || w.Content is not FrameworkElement root || Current.Scale == 1) return;
        root.LayoutTransform = new ScaleTransform(Current.Scale, Current.Scale);
        var area = SystemParameters.WorkArea;
        if (w.SizeToContent is SizeToContent.Manual or SizeToContent.Height) w.Width = Math.Min(area.Width, w.Width * Current.Scale);
        if (w.SizeToContent == SizeToContent.Manual) w.Height = Math.Min(area.Height, w.Height * Current.Scale);
        w.UpdateLayout();
        w.Left = Math.Max(area.Left, area.Left + (area.Width - w.ActualWidth) / 2);
        w.Top = Math.Max(area.Top, area.Top + (area.Height - w.ActualHeight) / 2);
    }));
}

public class HelpWindow : Window
{
    static readonly (string Title, string Text)[] Topics =
    [
        ("Das Wichtigste zuerst", "Du kannst nichts kaputt machen. Deine Originalfotos werden nie verändert. Wenn du ein Foto bearbeitest, wird es als neues Foto daneben gespeichert."),
        ("Fotos ansehen", "Links einen Ordner anklicken. Unten auf ein kleines Bild klicken, dann erscheint es groß. Mit „Weiter“ und „Zurück“ blätterst du."),
        ("Fotos vom Handy holen", "Handy mit dem Kabel anschließen und entsperren. Am Handy „Dateiübertragung“ antippen, beim iPhone „Vertrauen“. Dann auf „Fotos holen“ klicken und im neuen Fenster unten noch einmal auf „Fotos holen“. Auf dem Handy bleibt alles erhalten."),
        ("Ein Foto verbessern", "Foto auswählen und auf „Bearbeiten“ klicken. Oft genügt der blaue Knopf „Automatisch verbessern“. Zum Schluss auf „Speichern“ klicken."),
        ("Personen oder Dinge verschwinden lassen", "Beim Bearbeiten links auf „Etwas entfernen“ klicken. Mit gedrückter Maustaste großzügig übermalen, was weg soll. Dann oben auf „Jetzt entfernen“ klicken. Am besten klappt es vor ruhigem Hintergrund wie Himmel, Wiese oder Wasser."),
        ("Ein Foto wie gemalt", "Beim Bearbeiten links auf „Als Gemälde“ klicken und einen Stil auswählen. Wenn es dir gefällt, auf „Anwenden“ klicken."),
        ("Etwas ging schief", "Beim Bearbeiten auf „Rückgängig“ klicken, auch mehrmals. Solange du nicht speicherst, passiert nichts."),
        ("Drucken", "Foto auswählen und auf „Drucken“ klicken. Mehrere Fotos wählst du aus, indem du die Strg-Taste gedrückt hältst und sie anklickst."),
        ("Mehrere Fotos auf einer Seite", "Links einen Ordner anklicken, dann oben auf „Collage“. Alle gewünschten Fotos anklicken und auf „Weiter“ klicken. Jetzt kannst du Anordnung und Überschrift wählen. Zum Schluss auf „Speichern“ oder „Drucken…“ klicken."),
        ("Diashow", "Auf „Diashow“ klicken. Mit der Esc-Taste oben links auf der Tastatur kommst du zurück."),
        ("Fotos sichern", "Computer gehen irgendwann kaputt. Schließe ab und zu eine USB-Festplatte an und klicke auf „Sichern“, dann auf „Jetzt sichern“. Beim nächsten Mal werden nur die neuen Fotos kopiert. Hebe die Festplatte getrennt vom Computer auf. Etwa einmal im Monat erinnert dich eine gelbe Leiste daran."),
        ("Ein Foto löschen", "Auf „Löschen“ klicken. Das Foto kommt in den Papierkorb von Windows. Dort kannst du es wieder herausholen."),
    ];

    public HelpWindow()
    {
        Title = "Hilfe";
        Width = 620; Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var list = new StackPanel { Margin = new(20, 8, 20, 16) };
        foreach (var (title, text) in Topics)
        {
            list.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new(0, 12, 0, 3) });
            list.Children.Add(new TextBlock { Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
        }
        var close = new Button { Content = "Schließen", FontSize = 14, IsCancel = true, IsDefault = true, Padding = new(24, 6, 24, 6), Margin = new(12), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Bottom);
        Content = new DockPanel { Children = { close, new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
    }
}
