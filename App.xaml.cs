using System.Globalization;
using System.Windows;
using System.Windows.Markup;

namespace FotoStudio;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var de = CultureInfo.GetCultureInfo("de-DE");
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = de;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(de.IetfLanguageTag)));

        var win = new MainWindow();
        MainWindow = win;
        win.Show();

        // Entwicklerhilfe: "FotoStudio.exe --selbsttest <Ordner>" klickt sich durch und speichert Bilder.
        if (e.Args is ["--selbsttest", var folder]) SelfTest.Run(win, folder);
    }
}
