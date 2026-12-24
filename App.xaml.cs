using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Markup;

namespace FotoStudio;

public partial class App : Application
{
    Mutex? _single;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var de = CultureInfo.GetCultureInfo("de-DE");
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentCulture = de;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(de.IetfLanguageTag)));

        Settings.ScaleDialogs();
        // Entwicklerhilfe: "FotoStudio.exe --selbsttest <Ordner>" arbeitet nur in diesem Ordner, nie mit der echten Datenbank.
        // Ein drittes Argument "alltag" oder "gross" führt nur einen Teil aus.
        if (e.Args is ["--selbsttest", var folder, ..]) { await SelfTest.Run(folder, e.Args.ElementAtOrDefault(2) ?? ""); return; }

        _single = new Mutex(true, "FotoStudio.Einzelinstanz", out bool first);
        if (!first) { MessageBox.Show("Foto Studio läuft bereits.", "Foto Studio"); Shutdown(); return; }

        // Unerwartete Fehler festhalten, statt das Programm kommentarlos zu schließen.
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FotoStudio");
        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            try { File.AppendAllText(Path.Combine(dir, "fehler.log"), $"{DateTime.Now:s} {x.Exception}\n\n"); } catch (IOException) { }
            MessageBox.Show($"Das hat nicht geklappt:\n{x.Exception.Message}\n\nEinzelheiten stehen in {dir}\\fehler.log", "Foto Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        Library lib;
        try
        {
            Library.ApplyRestore(dir);
            lib = new Library(dir);
        }
        catch (Exception x) when (x is Microsoft.Data.Sqlite.SqliteException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Die Fotodatenbank lässt sich nicht öffnen:\n{x.Message}\n\nDeine Fotos sind davon nicht betroffen. Sicherungen liegen in\n{dir}\\Sicherungen\n\n" +
                "Zum Wiederherstellen eine Sicherung nach\n" + dir + "\\fotostudio.db.restore\nkopieren und neu starten.", "Foto Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }
        Settings.Load(dir);
        var win = new MainWindow(lib);
        if (!Settings.Current.Advanced) win.WindowState = WindowState.Maximized;
        MainWindow = win;
        win.Show();
        try { lib.DailyBackup(); }
        catch (Exception x) when (x is IOException or Microsoft.Data.Sqlite.SqliteException) { win.Manager.Status.Text = $"Tägliche Sicherung fehlgeschlagen: {x.Message}"; }
        await lib.StartAsync();
    }
}
