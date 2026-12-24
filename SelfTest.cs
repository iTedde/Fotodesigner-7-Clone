using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FotoStudio;

/// <summary>Klickt sich durch die Oberfläche, prüft Ergebnisse und speichert Bilder. Ergebnis steht in ergebnis.txt.</summary>
static class SelfTest
{
    public static async void Run(MainWindow win, string folder)
    {
        Directory.CreateDirectory(folder);
        var log = new List<string>();
        int failed = 0;
        void Check(string what, bool ok) { log.Add($"{(ok ? "OK    " : "FEHLER")} {what}"); if (!ok) failed++; }
        async Task Shot(string name)
        {
            await win.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var root = (FrameworkElement)win.Content;
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(Path.Combine(folder, name + ".png"));
            enc.Save(f);
        }
        static void Click(ButtonBase b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        try
        {
            var m = win.Manager;
            var ed = win.Editor;
            await Shot("1-verwalten");
            Check("Ordner zeigt 7 Bilder", m.Strip.Items.Count == 7);

            m.Strip.SelectedIndex = 2;
            Check("Filmstreifen-Auswahl wird übernommen", m.Current == m.Strip.Items[2]);
            int before = Demo.Album.Count;
            m.AddToAlbum(); m.AddToAlbum();
            Check("Ins Album genau einmal", Demo.Album.Count == before + 1);
            Click((Button)m.StarBar.Children[4]);
            Check("5 Sterne vergeben", m.Current!.Rating == 5);

            m.CategoryHeader.IsChecked = true;
            m.ModeTiles.IsChecked = true;
            Check("Nur ein Reiter offen", m.PhotosHeader.IsChecked == false && m.CategoryTree.Visibility == Visibility.Visible &&m.FolderList.Visibility == Visibility.Collapsed);
            m.Search.Text = "wander";
            Check("Suche findet den Ordner Wanderung", m.Tiles.Items.Count == 7);
            await Shot("2-miniaturen-suche");
            m.Search.Text = "gibtesnicht";
            Check("Leere Suche ohne Absturz", m.Tiles.Items.Count == 0 && m.Current is null);
            m.Search.Text = "";
            m.ModeList.IsChecked = true;
            await Shot("3-liste");

            m.ModeStrip.IsChecked = true;
            m.OptimizeToggle.IsChecked = true;
            Click(m.OptimizeToggle);
            var img = m.Current!.Image;
            m.OBright.Value = 30; m.OSat.Value = 60;
            Check("Optimieren ändert die Anzeige", !ReferenceEquals(img, m.Current.Image));
            await Shot("4-optimieren");
            m.OBright.Value = 0; m.OSat.Value = 0;

            win.OpenEditor(m.Current);
            await Shot("5-editor");
            Check("10 Effekte in der Leiste", ed.StripList.Items.Count == 10);
            var src = ed.Picture.Source;
            ed.StripList.SelectedIndex = 1;
            Check("Effekt angewendet", !ReferenceEquals(src, ed.Picture.Source));
            ed.Undo();
            Check("Rückgängig stellt das Bild wieder her", ReferenceEquals(src, ed.Picture.Source));
            ed.Redo();
            Check("Wiederholen", !ReferenceEquals(src, ed.Picture.Source));
            ed.SelectTool("Text");
            ed.AddText("Sommer 2025", new Point(60, 60));
            Check("Text liegt auf eigener Ebene", ed.LayerList.Items.Count == 2);
            await Shot("6-editor-text-sepia");
            ed.ShowPhotos.IsChecked = true;
            Check("Leiste zeigt Bilder", ed.StripList.Items.Count == 7);
            await Shot("7-editor-bilder");
            win.OpenManager();
            Check("Zurück zum Verwalten", m.IsVisible && !ed.IsVisible);
        }
        catch (Exception ex) { failed++; log.Add("FEHLER " + ex); }

        log.Add(failed == 0 ? "ALLES OK" : $"{failed} FEHLER");
        File.WriteAllLines(Path.Combine(folder, "ergebnis.txt"), log);
        Application.Current.Shutdown(failed == 0 ? 0 : 1);
    }
}
