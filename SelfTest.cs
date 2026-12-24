using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace FotoStudio;

/// <summary>Prüft Datenbank und Oberfläche mit echten Dateien in einem Testordner. Ergebnis: ergebnis.txt und Bildschirmfotos.</summary>
static class SelfTest
{
    static readonly List<string> Log = [];
    static int _failed;
    static void Check(string what, bool ok) { Log.Add($"{(ok ? "OK    " : "FEHLER")} {what}"); if (!ok) _failed++; }

    static async Task<bool> Until(Func<bool> done, double seconds = 12)
    {
        var t = Stopwatch.StartNew();
        while (!done()) { if (t.Elapsed.TotalSeconds > seconds) return false; await Task.Delay(40); }
        return true;
    }

    static async Task Shot(FrameworkElement root, string path)
    {
        await root.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        double k = root.LayoutTransform?.Value.M11 ?? 1; // Anzeigegröße
        var bmp = new RenderTargetBitmap((int)((root.ActualWidth + root.Margin.Right) * k), (int)((root.ActualHeight + root.Margin.Bottom) * k), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        SavePng(bmp, path);
    }

    static void SavePng(BitmapSource b, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(b));
        using var f = File.Create(path);
        enc.Save(f);
    }

    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static async Task Run(string folder, string part)
    {
        folder = Path.GetFullPath(folder);
        // Nur in einem neuen oder leeren Ordner arbeiten, damit nie fremde Dateien betroffen sind.
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) { Application.Current.Shutdown(2); return; }
        Directory.CreateDirectory(folder);
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var t = Stopwatch.StartNew();
            if (part is "" or "einfach") await EasyPart(folder);
            Settings.Current = new() { Advanced = true, Scale = 1 }; // die übrigen Teile prüfen die volle Oberfläche
            if (part is "" or "alltag") await Everyday(folder);
            if (part is "" or "editor") await EditorPart(folder);
            if (part is "" or "gross") await Large(folder);
            if (part is "" or "stapel") await BatchPart(folder);
            if (part is "" or "doppelt") await DuplicatePart(folder);
            if (part is "" or "panorama") await PanoramaPart(folder);
            if (part is "" or "gesichter") await FacesPart(folder);
            if (part is "" or "raw") await RawPart(folder);
            if (part is "" or "collage") await CollagePart(folder);
            if (part is "" or "sichern") await BackupPart(folder);
            Log.Add($"       Dauer {t.Elapsed.TotalSeconds:0} s");
        }
        catch (Exception ex) { _failed++; Log.Add("FEHLER " + ex); }
        Log.Add(_failed == 0 ? "ALLES OK" : $"{_failed} FEHLER");
        File.WriteAllLines(Path.Combine(folder, "ergebnis.txt"), Log);
        Application.Current.Shutdown(_failed == 0 ? 0 : 1);
    }

    static async Task Everyday(string folder)
    {
        string pics = Path.Combine(folder, "Fotos"), data = Path.Combine(folder, "Daten"), ext = Path.Combine(folder, "Platte"), shots = folder;
        for (int i = 0; i < 12; i++) Demo.WriteJpeg(Path.Combine(pics, "Sommerurlaub", $"DSC_{1201 + i}.JPG"), i, new DateTime(2024, 7, 12, 10, 0, 0).AddDays(i));
        for (int i = 0; i < 6; i++) Demo.WriteJpeg(Path.Combine(pics, "Wanderung", $"IMG_{10 + i}.jpg"), 20 + i, new DateTime(2025, 5, 3, 9, 0, 0).AddHours(i));
        Demo.WriteJpeg(Path.Combine(pics, "Wanderung", "Hochkant.jpg"), 40, new DateTime(2025, 5, 4), orientation: 6);
        for (int i = 0; i < 4; i++) Demo.WriteJpeg(Path.Combine(ext, $"Archiv_{i}.jpg"), 50 + i, new DateTime(2019, 8, 2 + i));
        SavePng(Demo.Paint(60, 400, 300), Path.Combine(pics, "Grafik.png"));
        File.WriteAllText(Path.Combine(pics, "kaputt.jpg"), "kein Bild");
        File.WriteAllText(Path.Combine(pics, "notiz.txt"), "kein Foto");
        var before = Directory.GetFiles(pics, "*", SearchOption.AllDirectories).ToDictionary(f => f, Hash);

        var lib = new Library(data);
        var win = new MainWindow(lib);
        win.Show();
        var m = win.Manager;
        await lib.StartAsync();
        Check("Leere Datenbank zeigt den Willkommenstext", m.Welcome.IsVisible);
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "0-leer.png"));

        // Erst ein Unterordner, dann der übergeordnete: Sterne müssen erhalten bleiben.
        await lib.AddRootAsync(Path.Combine(pics, "Wanderung"));
        lib.SetRating([lib.Photos.First(p => p.Name == "IMG_10.jpg")], 4);
        await lib.AddRootAsync(pics);
        Check("Übergeordneter Ordner übernimmt den Unterordner", lib.Roots.Count == 1 && lib.Photos.Count == 21);
        Check("Sterne überstehen das Zusammenlegen", lib.Photos.Single(p => p.Name == "IMG_10.jpg").Rating == 4);
        await lib.AddRootAsync(ext);
        Check("Einlesen wird fertig", await Until(() => lib.Photos.All(p => p.Indexed)));
        Photo P(string name) => lib.Photos.Single(p => p.Name == name);

        Check("Aufnahmedatum aus der Datei", P("DSC_1203.JPG").Date == new DateTime(2024, 7, 14, 10, 0, 0));
        Check("Kamera aus der Datei", P("DSC_1203.JPG").Camera == "Testkamera");
        var tall = P("Hochkant.jpg");
        var tallImg = Images.Load(tall.FullPath, 0);
        Check($"Hochkant-Foto richtig herum (Datenbank {tall.Width}x{tall.Height}, Bild {tallImg.PixelWidth}x{tallImg.PixelHeight})", tall is { Width: 600, Height: 900 } && tallImg.PixelHeight == 900);
        Check("Beschädigte Datei stört nicht", P("kaputt.jpg") is { Indexed: true, Width: 0 });

        // ---- Oberfläche ----
        m.FolderList.SelectedItem = m.FolderList.Items.Cast<FolderInfo>().Single(f => f.Name == "Sommerurlaub");
        Check("Ordner zeigt 12 Bilder", m.Visible.Count == 12);
        Check("Großes Bild wird geladen", await Until(() => m.Big.Source is BitmapSource { PixelWidth: 900 }));
        await Until(() => m.Visible.All(p => p.Thumb is not null));
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "1-verwalten.png"));

        m.Strip.SelectedIndex = 2;
        m.Rate(5);
        Check("Sterne vergeben", P("DSC_1203.JPG").Rating == 5);
        m.AddToAlbum(m.Selected());
        m.AddToAlbum(m.Selected());
        m.AddToAlbum([P("DSC_1201.JPG"), P("DSC_1202.JPG")]);
        var album = m.CurrentAlbum!;
        Check("Album ohne Doppelte", album.Shown.Count == 3);
        lib.MoveInAlbum(album, P("DSC_1202.JPG"), P("DSC_1203.JPG"));
        Check("Album umsortiert", album.Shown[0].Name == "DSC_1202.JPG");
        var cat = lib.Categories.First(c => c.Name == "Urlaub");
        lib.Assign([P("DSC_1201.JPG"), P("DSC_1204.JPG")], cat, true);

        m.ModeTiles.IsChecked = true;
        m.CategoryHeader.IsChecked = true;
        m.Search.Text = "urlaub 2024 juli";
        Check("Suche mit mehreren Wörtern", await Until(() => m.Visible.Count == 12 && m.ViewTitle.Text.Contains("Suche")));
        await Until(() => m.Visible.All(p => p.Thumb is not null));
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "2-miniaturen.png"));
        m.Search.Text = "gibtesnicht";
        Check("Suche ohne Treffer", await Until(() => m.Visible.Count == 0) && m.Current is null);
        m.Search.Text = "";
        await Until(() => m.Visible.Count == 12);
        m.ModeList.IsChecked = true;
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "3-liste.png"));

        // ---- Optimieren ----
        m.ModeStrip.IsChecked = true;
        m.Strip.SelectedItem = P("DSC_1205.JPG");
        await Until(() => m.Big.Source is BitmapSource { PixelWidth: 900 } && m.InfoText.Text.Contains("DSC_1205"));
        await Task.Delay(300);
        m.OptimizeToggle.IsChecked = true;
        m.OptimizeToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        m.OBright.Value = 20; m.OSat.Value = 40;
        m.CropTo(new Rect(0.25, 0.25, 0.5, 0.5));
        Check("Zuschnitt in der Vorschau", m.Big.Source is BitmapSource { PixelWidth: 450, PixelHeight: 300 });
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "4-optimieren.png"));
        var saved = await m.SaveCurrentEdit();
        Check("Optimiertes Bild als neue Datei", saved is not null && Path.GetFileName(saved) == "DSC_1205_bearbeitet.jpg" && Images.ReadInfo(saved) is { Width: 450, Height: 300 });
        Check("Neue Datei behält das Aufnahmedatum", saved is not null && Images.ReadInfo(saved).Taken == P("DSC_1205.JPG").Date);
        Check("Neue Datei erscheint in der Datenbank", lib.Photos.Any(p => p.Name == "DSC_1205_bearbeitet.jpg"));
        m.OptimizeToggle.IsChecked = false;
        m.OptimizeToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        EditMath();

        // ---- Import, Export, Druck ----
        var card = Path.Combine(folder, "Karte", "DCIM");
        for (int i = 0; i < 3; i++) Demo.WriteJpeg(Path.Combine(card, $"NEU_{i}.jpg"), 70 + i, new DateTime(2025, 12, 24));
        File.Copy(P("DSC_1201.JPG").FullPath, Path.Combine(card, "DSC_1201.JPG"));
        var imp = new ImportWindow(lib);
        await imp.LoadAsync(card);
        bool imported = await imp.RunAsync(Path.Combine(pics, "Import"));
        Check("Import lässt Bekanntes aus und legt Tagesordner an", imported && Directory.GetFiles(Path.Combine(pics, "Import", "2025-12-24")).Length == 3);
        Check("Karte bleibt unverändert", Directory.GetFiles(card).Length == 4);
        imp.Close();

        // Handy: ein Ordner spielt das Gerät, gelesen über dieselben Shell-Aufrufe
        string phone = Path.Combine(folder, "Handy"), cam = Path.Combine(phone, "Interner Speicher", "DCIM", "Camera"), got = Path.Combine(pics, "Handy");
        for (int i = 0; i < 3; i++) Demo.WriteJpeg(Path.Combine(cam, $"IMG_{i}.jpg"), 80 + i, new DateTime(2025, 11, 5));
        File.Copy(P("DSC_1201.JPG").FullPath, Path.Combine(cam, "DSC_1201.JPG"));
        var clip = new byte[3_000_000];
        new Random(1).NextBytes(clip);
        File.WriteAllBytes(Path.Combine(cam, "VID_1.mp4"), clip);
        File.SetLastWriteTime(Path.Combine(cam, "VID_1.mp4"), new DateTime(2025, 11, 6, 9, 0, 0));
        Demo.WriteJpeg(Path.Combine(phone, "Interner Speicher", "Pictures", "Screenshot.jpg"), 84, new DateTime(2025, 11, 7));
        Demo.WriteJpeg(Path.Combine(phone, "Interner Speicher", "Music", "Cover.jpg"), 85, new DateTime(2025, 11, 7));
        Demo.WriteJpeg(Path.Combine(cam, ".thumbnails", "klein.jpg"), 86, new DateTime(2025, 11, 7));
        Demo.WriteJpeg(Path.Combine(phone, "SD-Karte", "202511_a", "IMG_1.jpg"), 87, new DateTime(2025, 11, 5));
        string State() => string.Join("|", Directory.GetFiles(phone, "*", SearchOption.AllDirectories).Order().Select(f => f + Hash(f) + File.GetLastWriteTimeUtc(f).Ticks));
        var untouched = State();
        var (onPhone, unread) = await Phone.ListAsync(phone, null, default);
        Check($"Handy: findet Kamera, Bilder und Speicherkarte ({onPhone.Count})", unread == 0 && string.Join(",", onPhone.Select(p => p.Name).Order()) == "DSC_1201.JPG,IMG_0.jpg,IMG_1.jpg,IMG_1.jpg,IMG_2.jpg,Screenshot.jpg,VID_1.mp4");
        Check("Handy: Größe und Datum", onPhone.Single(p => p.IsVideo) is { Size: 3_000_000 } v && v.Date == new DateTime(2025, 11, 6, 9, 0, 0));
        Check("Handy: Vorschaubild", await Until(() => onPhone.First(p => p.Name == "IMG_0.jpg").Thumb is not null));
        var stopped = new CancellationTokenSource();
        stopped.Cancel();
        bool cancelled = false;
        try { await Task.Run(() => Phone.Import(onPhone[0], got, true, stopped.Token)); } catch (OperationCanceledException) { cancelled = true; }
        Check("Handy: Abbrechen hinterlässt keine halbe Datei", cancelled && Directory.GetFiles(got, "*", SearchOption.AllDirectories).Length == 0);
        Phone.Release(onPhone);
        bool lostError = false;
        try { await Task.Run(() => Phone.Import(onPhone[0], got, true, default)); } catch (PhoneException) { lostError = true; }
        Check("Handy: getrennte Verbindung wird gemeldet", lostError && Directory.GetFiles(got, "*", SearchOption.AllDirectories).Length == 0);
        imp = new ImportWindow(lib);
        imp.Show();
        await Until(() => imp.Ready);
        await imp.LoadAsync(phone, true);
        await Task.Delay(700);
        await Shot((FrameworkElement)imp.Content, Path.Combine(folder, "handy.png"));
        await imp.RunAsync(got);
        Check($"Handy: Import mit Tagesordnern, Bekanntes ausgelassen ({imp.Summary})", imp.Summary.StartsWith("6 importiert") && Directory.GetFiles(got, "*", SearchOption.AllDirectories).Length == 6
            && Directory.GetFiles(Path.Combine(got, "2025-11-05")).Length == 4 && Hash(Path.Combine(got, "2025-11-06", "VID_1.mp4")) == Hash(Path.Combine(cam, "VID_1.mp4")));
        await imp.RunAsync(got);
        Check($"Handy: zweiter Import kopiert nichts doppelt ({imp.Summary})", imp.Summary.StartsWith("0 importiert") && Directory.GetFiles(got, "*", SearchOption.AllDirectories).Length == 6);
        imp.Close();
        Check("Handy: Gerät bleibt unverändert", State() == untouched);
        Check($"Handy: Gerätesuche läuft ({(await Phone.FindAsync()).Count} angeschlossen)", true);
        var (ok, errors) = await Task.Run(() => ExportWindow.Run([P("DSC_1201.JPG"), P("Hochkant.jpg")], Path.Combine(folder, "Export"), 300, null, default));
        Check("Export verkleinert", ok == 2 && errors.Count == 0 && Images.ReadInfo(Path.Combine(folder, "Export", "Hochkant.jpg")) is { Width: 200, Height: 300 });
        var pages = new PhotoPaginator(lib.Photos.Where(p => p.Name.StartsWith("DSC")).Take(5).Select(PhotoPaginator.Loader).ToList(), 4, new Size(794, 1123));
        var sheet = new RenderTargetBitmap(794, 1123, 96, 96, PixelFormats.Pbgra32);
        var white = new DrawingVisual();
        using (var dc = white.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 794, 1123));
        sheet.Render(white);
        sheet.Render(pages.GetPage(0).Visual);
        SavePng(sheet, Path.Combine(shots, "5-druckseite.png"));
        Check("Druck auf zwei Seiten", pages.PageCount == 2);

        // ---- Verschieben, Fehlen, Wiederkehren ----
        var moved = P("DSC_1203.JPG");
        Directory.CreateDirectory(Path.Combine(pics, "Beste"));
        var oldPath = moved.FullPath;
        var newPath = Path.Combine(pics, "Beste", "Umbenannt.jpg");
        File.Move(oldPath, newPath);
        Check("Überwachung bemerkt Verschieben von allein, Sterne bleiben", await Until(() => moved.Name == "Umbenannt.jpg") && moved.Rating == 5 && album.Shown.Contains(moved));
        File.Move(newPath, oldPath);
        await Until(() => moved.Name == "DSC_1203.JPG");
        var away = Path.Combine(folder, "weg.jpg");
        File.Move(P("DSC_1201.JPG").FullPath, away);
        Check("Fehlendes Foto verschwindet aus Ansicht und Album", await Until(() => lib.Photos.All(p => p.Name != "DSC_1201.JPG")) && album.Shown.Count == 2);
        File.Move(away, Path.Combine(pics, "Sommerurlaub", "DSC_1201.JPG"));
        Check("Wieder da: Album und Kategorie erhalten", await Until(() => lib.Photos.Any(p => p.Name == "DSC_1201.JPG")) && album.Shown.Count == 3 && P("DSC_1201.JPG").Cats!.Contains(cat));

        lib.SetRating([P("Archiv_1.jpg")], 3);
        Directory.Move(ext, ext + "-ab");
        Check("Platte ab: Fotos bleiben als nicht verbunden", await Until(() => !P("Archiv_1.jpg").Root.Online) && lib.Photos.Count(p => p.Name.StartsWith("Archiv")) == 4);
        P("Archiv_2.jpg").ResetThumb();
        Check("Platte ab: Vorschau weiter vorhanden", await Until(() => P("Archiv_2.jpg").Thumb is not null));
        m.FolderList.SelectedItem = m.FolderList.Items.Cast<FolderInfo>().Single(f => f.Name == "Platte");
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "6-platte-ab.png"));
        Directory.Move(ext + "-ab", ext);
        Check("Platte wieder da", await Until(() => P("Archiv_1.jpg").Root.Online) && P("Archiv_1.jpg").Rating == 3);

        // ---- Löschen ----
        Demo.WriteJpeg(Path.Combine(pics, "FotoStudio-Testbild.jpg"), 99, DateTime.Now);
        await Until(() => lib.Photos.Any(p => p.Name == "FotoStudio-Testbild.jpg"));
        int deleted = lib.Recycle([P("FotoStudio-Testbild.jpg")], IntPtr.Zero, out _);
        Check("Löschen verschiebt in den Papierkorb", deleted == 1 && lib.Photos.All(p => p.Name != "FotoStudio-Testbild.jpg"));

        // ---- Editor ----
        await win.OpenEditor(P("DSC_1202.JPG"));
        Check("Editor öffnet das echte Foto", win.Editor.IsVisible && win.Editor.Picture.Source is BitmapSource { PixelWidth: 900 });
        await Shot((FrameworkElement)win.Content, Path.Combine(shots, "7-editor.png"));
        win.OpenManager();

        // ---- Sicherung, Neustart ----
        var backup = Path.Combine(folder, "sicherung.db");
        lib.BackupTo(backup);
        lib.ExportCsv(Path.Combine(folder, "export.csv"));
        Check("CSV enthält alle Fotos", File.ReadAllLines(Path.Combine(folder, "export.csv")).Length == lib.Photos.Count + 1);
        lib.SetRating([P("DSC_1202.JPG")], 1);
        lib.StageRestore(backup);
        win.Close();
        using (var again = new Library(data)) Check("Neustart behält Sterne und Albumreihenfolge", again.Photos.Single(p => p.Name == "DSC_1202.JPG").Rating == 1 && again.Albums[0].Shown[0].Name == "DSC_1202.JPG");
        Library.ApplyRestore(data);
        using (var again = new Library(data)) Check("Wiederherstellen bringt den alten Stand", again.Photos.Single(p => p.Name == "DSC_1202.JPG").Rating == 0 && again.Photos.Single(p => p.Name == "DSC_1203.JPG").Rating == 5);

        Check("Alle Originale unverändert", before.All(b => File.Exists(b.Key) && Hash(b.Key) == b.Value));
    }

    // Vorschau und volle Auflösung müssen denselben Punkt treffen, auch nach Drehen und Zuschneiden.
    static void EditMath()
    {
        const int w = 600, h = 400;
        var d = new byte[w * h * 4];
        for (int i = 0; i < d.Length; i += 4) { d[i] = d[i + 1] = d[i + 2] = 200; d[i + 3] = 255; }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if ((x - 390) * (x - 390) + (y - 150) * (y - 150) < 144) { int i = (y * w + x) * 4; d[i] = d[i + 1] = 40; d[i + 2] = 220; }
        var img = Effects.Write(w, h, d, w * 4);
        var edit = new PhotoEdit { Angle = 8 };
        edit.AddCrop(new Rect(0.2, 0.1, 0.7, 0.7));
        (int Count, double X, double Y) Red(BitmapSource b)
        {
            var (p, stride) = Effects.Read(b);
            int n = 0; double sx = 0, sy = 0;
            for (int y = 0; y < b.PixelHeight; y++)
                for (int x = 0; x < b.PixelWidth; x++)
                    if (p[y * stride + x * 4 + 2] > p[y * stride + x * 4] + 60) { n++; sx += x; sy += y; }
            return (n, sx / Math.Max(1, n) / b.PixelWidth, sy / Math.Max(1, n) / b.PixelHeight);
        }
        var seen = Red(edit.Apply(img));
        edit.AddRedEye(new(seen.X, seen.Y), 0.05, (double)w / h);
        Check("Rote Augen treffen auch nach Drehen und Zuschneiden", seen.Count > 100 && Red(edit.Apply(img)).Count == 0);
        var (px, _) = Effects.Read(new PhotoEdit { Angle = 12 }.Apply(img));
        Check("Begradigen ohne leere Ecken", px[2] == 200 && px[^2] == 200);
    }

    static async Task EditorPart(string folder)
    {
        string pics = Path.Combine(folder, "Bilder"), file = Path.Combine(pics, "See.jpg");
        Demo.WriteJpeg(file, 3, new DateTime(2025, 6, 1, 12, 0, 0));
        Demo.WriteJpeg(Path.Combine(pics, "Klein.jpg"), 9, new DateTime(2025, 6, 2), w: 300, h: 200);
        var original = Hash(file);
        var lib = new Library(Path.Combine(folder, "DatenEditor"));
        var win = new MainWindow(lib);
        win.Show();
        await lib.StartAsync();
        await lib.AddRootAsync(pics);
        var ed = win.Editor;
        await win.OpenEditor(lib.Photos.Single(p => p.Name == "See.jpg"));
        var doc = ed.Doc;
        var start = (byte[])doc.Px.Clone();
        int At(int x, int y) => (y * doc.W + x) * 4;
        bool Same(int x, int y) => Enumerable.Range(0, 3).All(c => doc.Px[At(x, y) + c] == start[At(x, y) + c]);

        // Auswahl begrenzt Effekte und Pinsel
        doc.Select(doc.RectMask(new Int32Rect(100, 100, 300, 200)), 0, 0);
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "e1-auswahl.png"));
        await ed.ApplyEffect(Effects.All.First(f => f.Name == "Negativ"));
        Check("Effekt wirkt nur in der Auswahl", !Same(200, 200) && Same(50, 50) && Same(450, 200));
        var stroke = new EditorDoc.Stroke(doc, BrushKind.Paint, 30, 0.5, 1, Colors.Red);
        stroke.To(new(380, 150)); stroke.To(new(480, 150)); stroke.End("Pinsel");
        Check("Pinsel bleibt in der Auswahl", doc.Px[At(390, 150) + 2] == 255 && doc.Px[At(390, 150)] == 0 && Same(430, 150));
        ed.Undo(); ed.Undo();
        Check("Rückgängig stellt jeden Bildpunkt wieder her", doc.Px.AsSpan().SequenceEqual(start));
        ed.Redo();
        Check("Wiederholen", !Same(200, 200));
        ed.Undo();
        doc.Select(doc.RectMask(new Int32Rect(300, 100, 200, 200)), 1, 0);
        doc.Select(doc.RectMask(new Int32Rect(150, 150, 50, 50)), 2, 0);
        Check("Auswahl hinzufügen und abziehen", doc.Mask![100 * doc.W + 450] == 255 && doc.Mask[170 * doc.W + 170] == 0 && doc.Mask[110 * doc.W + 110] == 255 && doc.Mask[50 * doc.W + 50] == 0);
        doc.SetMask(null);

        // Klonen: Ziel entspricht der Quelle vor dem Strich, auch bei Überlappung
        var clone = new EditorDoc.Stroke(doc, BrushKind.Clone, 40, 0.9, 1, offset: new Vector(-30, 200));
        clone.To(new(400, 200)); clone.To(new(440, 200)); clone.End("Klonpinsel");
        Check("Klonpinsel kopiert die Quelle", Enumerable.Range(0, 3).All(c => Math.Abs(doc.Px[At(420, 200) + c] - start[At(390, 400) + c]) <= 1));
        ed.Undo();
        var light = new EditorDoc.Stroke(doc, BrushKind.Lighten, 40, 0, 0.5);
        for (int i = 0; i < 6; i++) { light.To(new(300, 450)); light.To(new(360, 450)); }
        light.End("Aufhellen");
        int one = doc.Px[At(330, 450) + 1], was = start[At(330, 450) + 1];
        Check("Aufhellen verstärkt sich beim Überstreichen nicht", one > was && one <= 255 - (255 - was) * 0.7);
        ed.Undo();

        // Dieselben Wege wie mit der Maus: drücken, ziehen, loslassen. Der echte Mauszeiger darf dabei nicht stören.
        ed.Work.IsHitTestVisible = false;
        async Task Drag(string tool, Point a, Point b)
        {
            ed.SelectTool(tool);
            await ed.PointerDown(a);
            for (int i = 1; i <= 8; i++) ed.PointerMove(a + (b - a) * (i / 8.0));
            await ed.PointerUp(b);
        }
        await Drag("Auswahl", new(500, 350), new(200, 100));
        Check("Maus: Auswahl rückwärts aufgezogen", doc.Mask is { } mk && mk[200 * doc.W + 300] == 255 && mk[50 * doc.W + 300] == 0 && mk.Count(v => v > 0) == 300 * 250);
        doc.SetMask(null);
        await Drag("Pinsel", new(200, 300), new(500, 320));
        Check("Maus: Pinselstrich", !Same(350, 310) && doc.UndoName == "Pinsel");
        ed.Undo();
        ed.SelectTool("Klonpinsel");
        await ed.PointerDown(new(300, 500));
        await ed.PointerUp(new(300, 500));
        Check("Maus: Klonpinsel ohne Quelle ändert nichts", doc.Px.AsSpan().SequenceEqual(start));
        await ed.PointerDown(new(300, 100), alt: true);
        await ed.PointerUp(new(300, 100));
        await Drag("Klonpinsel", new(300, 500), new(420, 500));
        Check("Maus: Klonpinsel mit Alt-Klick", Enumerable.Range(0, 3).All(c => Math.Abs(doc.Px[At(360, 500) + c] - start[At(360, 100) + c]) <= 1) && doc.UndoName == "Klonpinsel");
        ed.Undo();
        ed.SelectTool("Zauberstab");
        await ed.PointerDown(new(450, 590));
        await ed.PointerUp(new(450, 590));
        Check("Maus: Zauberstab", doc.Mask is not null && doc.Mask[590 * doc.W + 450] == 255);
        doc.SetMask(null);
        await Drag("Zuschneiden", new(100, 100), new(500, 400));
        Check("Maus: Zuschneiden erst nach Bestätigung", doc.W == 900);
        ed.ApplyCrop();
        Check("Maus: Zuschneiden", doc is { W: 400, H: 300 });
        ed.Undo();
        await Drag("Horizont", new(100, 300), new(800, 340));
        Check("Maus: Horizont", doc.W < 900 && doc.UndoName == "Horizont ausrichten");
        ed.Undo();
        ed.AddText("Ziehen", new Point(100, 100));
        ed.UpdateLayout();
        await Drag("Verschieben", new(110, 115), new(310, 215));
        Check("Maus: Text verschieben", doc.Layers is [{ X: var lx, Y: var ly }] && Math.Abs(lx - 300) < 0.5 && Math.Abs(ly - 200) < 0.5);
        ed.Undo();
        Check("Verschieben rückgängig", Math.Abs(doc.Layers[0].X - 100) < 0.01);
        ed.Undo();
        ed.SelectTool("Text");
        await ed.PointerDown(new(200, 200));
        var typing = ed.EditCanvas.Children.OfType<System.Windows.Controls.TextBox>().Single();
        typing.Text = "Getippt";
        await ed.PointerDown(new(700, 500));
        Check("Maus: Text schreiben, Klick daneben beendet", doc.Layers is [{ Text: "Getippt" }] && ed.EditCanvas.Children.Count == 0);
        ed.Undo();
        ed.OpenAdjustPanel();
        ed.ABright.Value = 40; ed.ASharp.Value = 50;
        await Task.Delay(400);
        Check("Regler zeigen Vorschau, Bild noch unverändert", ed.PreviewImage.IsVisible && doc.Px.AsSpan().SequenceEqual(start));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "e3-regler.png"));
        await ed.ApplyAdjust();
        Check("Regler angewendet", !Same(200, 200) && !ed.AdjustPanel.IsVisible);
        ed.Undo();
        await ed.OneClick();
        Check("1 Klick", !doc.Px.AsSpan().SequenceEqual(start));
        ed.Undo();

        // Kunstfilter
        ed.OpenArtPanel();
        Check("Kunst: Auswahl mit Vorschau, Bild noch unverändert", ed.ArtList.Items.Count == 10 && ed.PreviewImage.IsVisible && !ed.ToolColumn.IsVisible && doc.Px.AsSpan().SequenceEqual(start));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "e6-kunst.png"));
        await ed.PointerDown(new(300, 300)); await ed.PointerUp(new(300, 300));
        ed.ArtList.SelectedIndex = 6;
        ed.ArtList.SelectedIndex = -1;
        Check("Kunst: ein Stil bleibt immer gewählt", ed.ArtList.SelectedIndex == 6);
        var shownArt = ed.PreviewImage.Source;
        ed.ArtCoarse.Value = 80;
        await Until(() => ed.PreviewImage.Source != shownArt);
        Check("Kunst: Regler ändert die Vorschau", ed.PreviewImage.Source != shownArt && doc.Px.AsSpan().SequenceEqual(start));
        ed.OpenAdjustPanel();
        Check("Kunst: andere Aufgabe schließt die Auswahl", ed.AdjustPanel.IsVisible && ed.ArtPanel.Visibility == Visibility.Collapsed);
        ed.OpenArtPanel();
        Check("Kunst: und umgekehrt", !ed.AdjustPanel.IsVisible && ed.ArtPanel.Visibility == Visibility.Visible);
        await ed.ApplyAdjust();
        Check("Kunst: angewendet und geschlossen", !Same(200, 200) && doc.UndoName == "Kunstfilter „Ölgemälde“" && ed.ArtPanel.Visibility == Visibility.Collapsed && ed.ToolColumn.IsVisible);
        ed.Undo();
        doc.Select(doc.RectMask(new Int32Rect(100, 100, 300, 200)), 0, 0);
        ed.OpenArtPanel();
        await ed.ApplyAdjust();
        Check("Kunst: wirkt nur in der Auswahl", Enumerable.Range(0, 900).All(x => Same(x, 50)) && !Enumerable.Range(150, 200).All(x => Same(x, 200)));
        ed.Undo();
        doc.SetMask(null);
        Check("Kunst: rückgängig", doc.Px.AsSpan().SequenceEqual(start));
        var bmp1 = doc.ToBitmap();
        var twice = new TransformedBitmap(bmp1, new ScaleTransform(2, 2));
        foreach (var art in Art.All)
        {
            var one1 = Effects.Read(art.Apply(bmp1)).Data;
            var two = Effects.Read(new TransformedBitmap(art.Apply(twice), new ScaleTransform(0.5, 0.5))).Data;
            double Avg(byte[] a) => a.Average(v => (double)v);
            bool alpha = Enumerable.Range(0, one1.Length / 4).All(i => one1[i * 4 + 3] == start[i * 4 + 3]);
            Check($"Kunst: {art.Name} verändert das Bild, in doppelter Größe gleicher Eindruck ({Avg(one1):0} / {Avg(two):0})", !one1.AsSpan().SequenceEqual(start) && alpha && Math.Abs(Avg(one1) - Avg(two)) < 6);
            Check($"Kunst: {art.Name} mit Stärke 0 lässt das Foto unverändert", Effects.Read(art.Apply(bmp1, 50, 0)).Data.AsSpan().SequenceEqual(start));
            foreach (var (sw, sh) in new[] { (1, 1), (3, 2), (1, 40) }) foreach (double c in new[] { 0.0, 100.0 }) art.Apply(Effects.Write(sw, sh, new byte[sw * sh * 4], sw * 4), c);
        }

        // Objekt entfernen: eine gemalte Figur vor Himmel und Hügeln muss verschwinden
        void Figure() { var f = new EditorDoc.Stroke(doc, BrushKind.Paint, 14, 0.9, 1, Color.FromRgb(150, 20, 120)); f.To(new(600, 150)); f.To(new(600, 330)); f.End("Figur"); }
        (double Mean, int Outside) Off()
        {
            double sum = 0; int n = 0, outside = 0;
            for (int y = 0; y < doc.H; y++) for (int x = 0; x < doc.W; x++)
            {
                bool inside = x is > 580 and < 620 && y is > 130 and < 350;
                for (int c = 0; c < 3; c++) { int v = Math.Abs(doc.Px[At(x, y) + c] - start[At(x, y) + c]); if (inside) { sum += v; n++; } else if ((x is < 550 or > 650 || y is < 100 or > 380) && v > 0) outside++; }
            }
            return (sum / n, outside);
        }
        Figure();
        double with = Off().Mean;
        await Drag("Objekt entfernen", new(600, 145), new(600, 335));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "e4-objekt-markiert.png"));
        Check("Objekt: Markieren ändert das Bild noch nicht", ed.ObjectMarks.Children.Count == 1 && doc.UndoName == "Figur");
        ed.Undo();
        Check("Objekt: Strg+Z nimmt zuerst die Markierung zurück", ed.ObjectMarks.Children.Count == 0 && doc.UndoName == "Figur");
        await ed.RemoveMarked();
        Check("Objekt: ohne Markierung passiert nichts", doc.UndoName == "Figur");
        await Drag("Objekt entfernen", new(600, 145), new(600, 335));
        await ed.RemoveMarked();
        var off = Off();
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "e5-objekt-entfernt.png"));
        Check($"Objekt: Figur ist verschwunden (Abweichung {with:0.0} vorher, {off.Mean:0.0} nachher)", off.Mean < 6 && off.Mean < with / 5 && doc.UndoName == "Objekt entfernen");
        Check("Objekt: Rest des Bildes unverändert", off.Outside == 0);
        ed.Undo(); ed.Undo();
        Check("Objekt: rückgängig", doc.Px.AsSpan().SequenceEqual(start));
        Figure();
        doc.Select(doc.RectMask(new Int32Rect(580, 130, 40, 220)), 0, 0);
        await ed.RemoveSelected();
        Check("Objekt: über eine Auswahl entfernen", Off() is { Mean: < 6, Outside: 0 } && doc.Mask is null);
        ed.Undo(); ed.Undo();
        var ring = doc.MarkMask([([new(100, 100), new(300, 100), new(300, 300), new(100, 300), new(100, 100)], 5)]);
        Check("Objekt: Umranden genügt", ring[200 * doc.W + 200] == 255 && ring[200 * doc.W + 320] == 0);
        Check("Objekt: ganzes Bild markiert wird abgelehnt", doc.RemoveObject(Enumerable.Repeat((byte)255, doc.W * doc.H).ToArray()) is null);
        doc.Select(doc.RectMask(new Int32Rect(0, 0, 600, 600)), 0, 0);
        doc.RemoveObject(doc.MarkMask([([new(600, 200), new(600, 260)], 30)]), doc.Mask)!();
        Check("Objekt: Auswahl begrenzt auch hier", Enumerable.Range(600, 40).All(x => Same(x, 230)));
        ed.Undo();
        doc.SetMask(null);
        foreach (var corner in new[] { new Point(0, 0), new Point(899, 599) }) { doc.RemoveObject(doc.MarkMask([([corner], 40)]))!(); ed.Undo(); }
        Check("Danach alles zurück", doc.Px.AsSpan().SequenceEqual(start) && doc.Layers.Length == 0);

        // Gezeichnete Prüfbilder: Zauberstab, rote Augen, Horizont
        var flat = new byte[400 * 300 * 4];
        for (int y = 0; y < 300; y++) for (int x = 0; x < 400; x++)
        {
            int i = (y * 400 + x) * 4;
            bool below = y > 150 + (x - 200) * Math.Tan(6 * Math.PI / 180), red = (x - 80) * (x - 80) + (y - 60) * (y - 60) < 100;
            (flat[i], flat[i + 1], flat[i + 2], flat[i + 3]) = red ? ((byte)40, (byte)40, (byte)210, (byte)255) : below ? ((byte)40, (byte)90, (byte)40, (byte)255) : ((byte)220, (byte)200, (byte)180, (byte)255);
        }
        var test = new EditorDoc(Effects.Write(400, 300, flat, 1600));
        var wand = test.WandMask(200, 280, 20);
        Check("Zauberstab trifft genau die Fläche", wand[290 * 400 + 10] == 255 && wand[10 * 400 + 200] == 0 && wand[60 * 400 + 80] == 0
            && wand.Count(v => v > 0) == Enumerable.Range(0, 120000).Count(i => flat[i * 4 + 1] == 90));
        Check("Rote Augen korrigiert", test.RedEye(new(80, 60), 15) && test.Px[(60 * 400 + 80) * 4 + 2] <= 41 && !test.RedEye(new(300, 280), 10));
        test.Straighten(-6);
        int Edge(int x) { for (int y = 0; y < test.H; y++) if (test.Px[(y * test.W + x) * 4 + 1] < 145) return y; return -1; }
        Check($"Horizont wird waagerecht ({Edge(20)} / {Edge(test.W - 20)})", Math.Abs(Edge(20) - Edge(test.W - 20)) <= 1);

        // Ebenen, Drehen, Zuschneiden
        ed.AddText("Sommer 2025", new Point(60, 60));
        await ed.AddImage(Path.Combine(pics, "Klein.jpg"));
        Check("Text und Bild als Ebenen", doc.Layers.Length == 2 && ed.LayerList.Items.Count == 3);
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "e2-ebenen.png"));
        var project = Path.Combine(folder, "See.fotoprojekt");
        await ed.SaveProject(project);
        await ed.SaveProject(file);
        Check("Projekt überschreibt kein Foto", Hash(file) == original && File.Exists(file + ".fotoprojekt") && Directory.GetFiles(folder, "*.tmp", SearchOption.AllDirectories).Length == 0);
        var flatBefore = Effects.Read(doc.Flatten()).Data;
        Check("Ebenen landen im fertigen Bild", !flatBefore.AsSpan().SequenceEqual(doc.Px));
        doc.Turn(90); doc.Turn(-90);
        Check("Drehen hin und zurück ist verlustfrei", doc.W == 900 && doc.Px.AsSpan().SequenceEqual(start) && Math.Abs(doc.Layers[0].X - 60) < 0.01);
        doc.Crop(new Int32Rect(50, 40, 600, 400));
        Check("Zuschneiden nimmt Ebenen mit", doc is { W: 600, H: 400 } && Math.Abs(doc.Layers[0].X - 10) < 0.01);
        doc.Resize(300, 200);
        Check("Größe ändern", doc is { W: 300, H: 200 } && ed.Picture.Source is BitmapSource { PixelWidth: 300 });

        // Speichern
        Check("Original wird nie überschrieben", !await ed.SaveTo(file) && !await ed.SaveTo(Path.Combine(pics, "Klein.jpg")) && Hash(file) == original);
        var saved = Path.Combine(pics, "See_bearbeitet.jpg");
        Check("Speichern als neue Datei mit Aufnahmedatum", await ed.SaveTo(saved) && Images.ReadInfo(saved) is { Width: 300, Height: 200 } i2 && i2.Taken == new DateTime(2025, 6, 1, 12, 0, 0) && !ed.IsDirty);
        Check("Gespeichertes Bild erscheint in der Verwaltung", await Until(() => lib.Photos.Any(p => p.Name == "See_bearbeitet.jpg")));
        Check("Erneut speichern ersetzt die eigene Bearbeitung", await ed.SaveTo(saved));
        Check("Speichern als PNG", await ed.SaveTo(Path.Combine(pics, "See_bearbeitet.png")) && Images.ReadInfo(Path.Combine(pics, "See_bearbeitet.png")).Width == 300);
        await ed.OpenProject(project);
        doc = ed.Doc;
        Check("Projekt öffnet mit änderbaren Ebenen", doc.Layers is [{ Text: "Sommer 2025" }, { Image: not null }] && Effects.Read(doc.Flatten()).Data.AsSpan().SequenceEqual(flatBefore));

        // Großes Foto, wie es eine 24-Megapixel-Kamera liefert
        var big = new EditorDoc(Demo.Paint(5, 6000, 4000));
        var t = Stopwatch.StartNew();
        await Task.Run(() => big.Filter(b => Effects.Adjust(b, 10, 10, 10)));
        double adjust = t.Elapsed.TotalSeconds;
        t.Restart();
        var s = new EditorDoc.Stroke(big, BrushKind.Blur, 150, 0.3, 1);
        for (int x = 1000; x <= 2000; x += 50) s.To(new(x, 2000));
        s.End("Weich");
        double paint = t.Elapsed.TotalSeconds;
        t.Restart();
        bool filled = await Task.Run(() => big.RemoveObject(big.MarkMask([([new(3000, 1500), new(3000, 2700)], 350)]))) is not null;
        double remove = t.Elapsed.TotalSeconds;
        Log.Add($"       24 Megapixel: Korrektur {adjust:0.00} s, langer Pinselstrich {paint:0.00} s, großes Objekt entfernen {remove:0.00} s");
        Check("24 Megapixel: großes Objekt entfernen unter 10 s", filled && remove < 10);
        t.Restart();
        await Task.Run(() => big.Filter(b => Art.All[0].Apply(b)));
        Log.Add($"       24 Megapixel: Ölgemälde {t.Elapsed.TotalSeconds:0.00} s");
        Check("24 Megapixel: Ölgemälde unter 10 s", t.Elapsed.TotalSeconds < 10);
        Check("24 Megapixel: Korrektur unter 4 s, Pinselstrich unter 4 s", adjust < 4 && paint < 4);

        Check("Original am Ende unverändert", Hash(file) == original);
        ed.Doc.Dirty = false;
        win.Close();
    }

    static async Task EasyPart(string folder)
    {
        string pics = Path.Combine(folder, "Einfach"), file = Path.Combine(pics, "Garten.jpg");
        Demo.WriteJpeg(file, 3, new DateTime(2025, 6, 1, 12, 0, 0), w: 1500, h: 1000);
        for (int i = 0; i < 5; i++) Demo.WriteJpeg(Path.Combine(pics, $"Foto_{i}.jpg"), i, new DateTime(2025, 6, 2 + i));
        var original = Hash(file);
        Settings.Load(folder);
        Check("Einfach: ist die Vorgabe beim ersten Start", !Settings.Current.Advanced && Settings.Current.Scale == 1.25);
        var lib = new Library(Path.Combine(folder, "DatenEinfach"));
        var win = new MainWindow(lib);
        win.Show();
        var m = win.Manager;
        var ed = win.Editor;
        await lib.StartAsync();
        Check("Einfach: Willkommen, keine Menüs", m.Welcome.IsVisible && m.EasyBar.IsVisible && !m.MenuBar.IsVisible && !m.PathBar.IsVisible && !m.AlbumList.IsVisible);
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v0-willkommen.png"));
        await lib.AddRootAsync(pics);
        await Until(() => lib.Photos.All(p => p.Indexed));
        m.FolderList.SelectedIndex = 0;
        m.ShowPhoto(file);
        await Until(() => m.Big.Source is BitmapSource { PixelWidth: 1500 } && m.Visible.All(p => p.Thumb is not null));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v1-verwalten.png"));
        Check("Einfach: alle Knöpfe passen ins Fenster", Fits(m.EasyBar, win) && Fits(m.EasyBottom, win));

        await win.OpenEditor(lib.Photos.Single(p => p.Name == "Garten.jpg"));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v2-bearbeiten.png"));
        Check("Einfach: Bearbeiten zeigt nur die großen Knöpfe", ed.EasyColumn.IsVisible && !ed.ToolColumn.IsVisible && !ed.MenuBar.IsVisible && !ed.LayerPanel.IsVisible && !ed.BottomStrip.IsVisible && Fits(ed.EasyBar, win));
        ed.Work.IsHitTestVisible = false;
        ed.SelectTool("Zuschneiden");
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v3-zuschneiden.png"));

        // Fleck auf ruhigem Himmel: danach fast wie vorher
        var doc = ed.Doc;
        var clean = (byte[])doc.Px.Clone();
        (int X, int Y) spot = (1100, 120);
        for (int y = -9; y <= 9; y++) for (int x = -9; x <= 9; x++) if (x * x + y * y <= 81) { int i = ((spot.Y + y) * doc.W + spot.X + x) * 4; doc.Px[i] = doc.Px[i + 1] = doc.Px[i + 2] = 20; }
        ed.SelectTool("Fleck entfernen");
        await ed.PointerDown(new(spot.X, spot.Y));
        await ed.PointerUp(new(spot.X, spot.Y));
        int worst = 0;
        for (int y = -20; y <= 20; y++) for (int x = -20; x <= 20; x++) for (int c = 0; c < 3; c++) { int i = ((spot.Y + y) * doc.W + spot.X + x) * 4 + c; worst = Math.Max(worst, Math.Abs(doc.Px[i] - clean[i])); }
        Check($"Fleck entfernen: ein Klick genügt (größte Abweichung {worst})", worst <= 12 && doc.UndoName == "Fleck entfernen");
        ed.Undo();
        Check("Fleck entfernen: rückgängig", doc.Px[(spot.Y * doc.W + spot.X) * 4] == 20);
        ed.Redo();
        Check("Fleck entfernen: auch am Bildrand ohne Absturz", new[] { new Point(0, 0), new Point(1499, 999), new Point(3, 500) }.All(p => { doc.Heal(p, 15); return true; }) && !doc.Heal(new(700, 500), 900));

        // Text: klicken, schreiben, ziehen, erneut anklicken
        ed.SelectTool("Text");
        await ed.PointerDown(new(200, 200));
        await ed.PointerUp(new(200, 200));
        ed.EditCanvas.Children.OfType<System.Windows.Controls.TextBox>().Single().Text = "Unser Garten";
        await ed.PointerDown(new(1200, 900));
        await ed.PointerUp(new(1200, 900));
        ed.UpdateLayout();
        await ed.PointerDown(new(220, 230)); ed.PointerMove(new(420, 330)); await ed.PointerUp(new(420, 330));
        Check("Einfach: Text mit der Maus verschoben", doc.Layers is [{ Text: "Unser Garten", X: var tx }] && Math.Abs(tx - 400) < 0.5 && ed.EditCanvas.Children.Count == 0);
        ed.UpdateLayout();
        await ed.PointerDown(new(420, 330)); await ed.PointerUp(new(420, 330));
        Check("Einfach: Klick auf den Text ändert ihn", ed.EditCanvas.Children.Count == 1);
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v4-text.png"));
        ed.OpenAdjustPanel();
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v5-heller.png"));
        await ed.ApplyAdjust();

        // Etwas entfernen und Gemälde, wie jemand klickt, der nur die großen Knöpfe kennt
        ed.SelectTool("Verschieben");
        void Click(string text)
        {
            var b = Buttons(win).First(x => x.IsVisible && ((x.Content as string) == text || System.Windows.Automation.AutomationProperties.GetName(x) == text));
            if (b is System.Windows.Controls.RadioButton r) r.IsChecked = true;
            b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        var (sunX, sunY) = (606, 316);
        var sun = Enumerable.Range(0, doc.W * doc.H).Where(i => doc.Px[i * 4] is > 200 && doc.Px[i * 4 + 1] > 245 && doc.Px[i * 4 + 2] > 245).ToList();
        if (sun.Count > 0) (sunX, sunY) = ((int)sun.Average(i => i % doc.W), (int)sun.Average(i => i / doc.W));
        int Bright() => sun.Count(i => doc.Px[i * 4 + 1] > 245 && doc.Px[i * 4 + 2] > 245);
        int sunBefore = Bright();
        Click("Etwas entfernen");
        for (int y = -40; y <= 40; y += 20) { await ed.PointerDown(new(sunX - 60, sunY + y)); ed.PointerMove(new(sunX + 60, sunY + y)); await ed.PointerUp(new(sunX + 60, sunY + y)); }
        Check("Einfach: „Rückgängig“ nimmt auch Markierungen zurück", ed.EasyUndo.IsEnabled && ed.ObjectMarks.Children.Count == 5);
        ed.UpdateLayout();
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v8-entfernen.png"));
        Check("Einfach: alle Werkzeuge ohne Blättern sichtbar, nichts springt", ed.EasyColumn.ScrollableHeight < 1 && ed.OptionRow.ActualHeight <= 47);
        Check("Einfach: Speichern vergisst keine Markierung", !await ed.SaveEasy() && ed.LastSaved == "" && ed.Status.Text.Contains("Jetzt entfernen"));
        Click("Jetzt entfernen");
        await Until(() => !ed.IsBusy && ed.ObjectMarks.Children.Count == 0);
        Check($"Einfach: Sonne entfernt ({sunBefore} zu {Bright()} helle Punkte)", sunBefore > 500 && Bright() < sunBefore / 20 && ed.Status.Text.Contains("Rückgängig"));
        Click("Als Gemälde");
        ed.ArtList.SelectedIndex = 2; // Bleistift
        ed.UpdateLayout();
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "v9-gemaelde.png"));
        Check("Einfach: Gemälde zeigt nur Verständliches", ed.ArtTitle.Text == "Als Gemälde" && ed.ArtPanel.IsVisible && ed.IsDirty && !ed.ArtScope.IsVisible
            && Buttons(ed.ArtPanel).Where(b => b.Content is "Anwenden" or "Abbrechen").Count(b => b.TransformToAncestor(win).TransformBounds(new Rect(b.RenderSize)) is { Width: > 60 } r && r.Bottom < win.ActualHeight) == 2);
        static int Colors(byte[] px) { int n = 0; for (int i = 0; i < px.Length; i += 400) if (Math.Abs(px[i] - px[i + 2]) > 12) n++; return n; }
        int colorful = Colors(doc.Px);
        await ed.SaveEasy();
        Check("Einfach: gespeichert wird, was zu sehen ist", !ed.ArtPanel.IsVisible && Colors(doc.Px) < colorful / 10 && Colors(Effects.Read(Images.Load(ed.LastSaved, 0)).Data) < colorful / 10);
        Check("Einfach: Speichern ohne Dateifenster", await ed.SaveEasy() && Path.GetFileName(ed.LastSaved) == "Garten_bearbeitet.jpg" && File.Exists(ed.LastSaved) && !ed.IsDirty);
        using (new FileStream(ed.LastSaved, FileMode.Open, FileAccess.Read, FileShare.Read)) // wird gerade eingelesen
        {
            var again = ed.SaveEasy();
            await Task.Delay(400);
            Check("Speichern wartet, solange die Datei gelesen wird", !again.IsCompleted);
            _ = again.ContinueWith(t => Log.Add("       danach gespeichert: " + t.Result));
        }
        await Until(() => !ed.IsBusy);
        Check("Einfach: erneutes Speichern aktualisiert dieselbe Datei", await ed.SaveEasy() && Directory.GetFiles(pics).Length == 7);
        await Until(() => lib.Photos.Any(p => p.Name == "Garten_bearbeitet.jpg"));
        win.OpenManager();
        Check("Einfach: danach ist das neue Foto zu sehen", m.Current?.Name == "Garten_bearbeitet.jpg");
        Check("Einfach: Original unverändert", Hash(file) == original);

        // Collage: Knopf, Fotos anklicken, Weiter, Zurück, Weiter, Speichern
        async Task<T> Opened<T>() where T : Window { await Until(() => Application.Current.Windows.OfType<T>().Any(w => w.IsLoaded)); return Application.Current.Windows.OfType<T>().Single(); }
        void Later(ButtonBase b) => _ = win.Dispatcher.BeginInvoke(() => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
        ButtonBase Named(Window w, string text) => Buttons(w).First(b => b.Content as string == text);
        Later(m.EasyCollage);
        var pick = await Opened<PickWindow>();
        Check("Einfach: Collage beginnt ohne Vorauswahl", !pick.Next.IsEnabled && pick.List.Items.Count == 7 && pick.List.SelectedItems.Count == 0);
        for (int i = 0; i < 4; i++) pick.List.SelectedItems.Add(pick.List.Items[i]);
        pick.List.SelectedItems.Remove(pick.List.Items[1]);
        Check("Einfach: Auswahl wird gezählt", pick.Next.IsEnabled && pick.Info == "3 Fotos ausgewählt");
        await Until(() => pick.List.Items.Cast<Photo>().All(p => p.Thumb is not null));
        await Shot((FrameworkElement)pick.Content, Path.Combine(folder, "va-auswahl.png"));
        Later(pick.Next);
        var col = await Opened<CollageWindow>();
        await Until(() => col.Ready);
        await Shot((FrameworkElement)col.Content, Path.Combine(folder, "vb-collage.png"));
        Check("Einfach: Collage zeigt die gewählten Fotos", col.Order.Count == 3 && Named(col, "Zurück").IsVisible);
        col.Close();
        pick = await Opened<PickWindow>();
        Check("Einfach: „Zurück“ behält die Auswahl", pick.List.SelectedItems.Count == 3);
        Later(pick.Next);
        await Until(() => Application.Current.Windows.OfType<CollageWindow>().Any(w => w.Ready));
        Later(Named(Application.Current.Windows.OfType<CollageWindow>().Single(), "Speichern"));
        Check("Einfach: Collage gespeichert und gleich zu sehen", await Until(() => m.Current?.Name == "Collage.jpg") && !Application.Current.Windows.OfType<PickWindow>().Any());
        Check("Einfach: Originale nach der Collage unverändert", Hash(file) == original);
        var many = new PickWindow(Enumerable.Range(0, 40).Select(_ => Photo.FromFile(lib.Photos[0].Root, new FileInfo(file))).ToList(), []);
        many.Show();
        for (int i = 0; i < 31; i++) many.List.SelectedItems.Add(many.List.Items[i]);
        Check("Einfach: höchstens 30 Fotos, mit Hinweis", many.List.SelectedItems.Count == 30 && many.Next.IsEnabled);
        many.Close();

        // Erinnerung ans Sichern
        m.ShowReminder();
        Check("Einfach: keine Erinnerung in der ersten Woche", !m.BackupNote.IsVisible && Settings.Current.RemindBackup > DateTime.Now.AddDays(6));
        Settings.Current.RemindBackup = DateTime.Now.AddDays(-1);
        m.ShowReminder();
        win.UpdateLayout();
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "vc-erinnerung.png"));
        Check("Einfach: Erinnerung erscheint als Leiste", m.BackupNote.IsVisible && m.BackupNoteText.Text.Contains("noch nicht") && Fits(m.BackupNote, win));
        Click("Später");
        Check("Einfach: „Später“ gibt eine Woche Ruhe, auch nach Neustart", !m.BackupNote.IsVisible && System.Text.Json.JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(folder, "einstellungen.json")))!.RemindBackup > DateTime.Now.AddDays(6));

        var help = new HelpWindow(); help.Show();
        await Shot((FrameworkElement)help.Content, Path.Combine(folder, "v6-hilfe.png"));
        help.Close();
        var imp = new ImportWindow(lib); imp.Show();
        await Until(() => imp.Ready);
        await Shot((FrameworkElement)imp.Content, Path.Combine(folder, "v7-holen.png"));
        imp.Close();
        m.SetAdvanced(true);
        Check("Mehr Funktionen: volle Oberfläche", m.MenuBar.IsVisible && m.AlbumList.IsVisible && !m.EasyBar.IsVisible);
        Settings.Current = new();
        Settings.Load(folder);
        Check("Modus wird gemerkt", Settings.Current.Advanced);
        m.SetAdvanced(false);
        Check("Und wieder einfach", m.EasyBar.IsVisible && !m.MenuBar.IsVisible);
        win.Width = 1000; win.Height = 700;
        win.UpdateLayout();
        Check("Einfach: Knöpfe passen auch in ein kleines Fenster", Fits(m.EasyBar, win));
        win.Close();

        static bool Fits(FrameworkElement bar, Window w) => Buttons(bar).All(b =>
        {
            var root = (FrameworkElement)w.Content;
            var r = b.TransformToAncestor(w).TransformBounds(new Rect(b.RenderSize));
            return r.Width > 0 && r.Left >= 0 && r.Right <= w.ActualWidth && Buttons(bar).All(o => o == b || !Overlap(r, o.TransformToAncestor(w).TransformBounds(new Rect(o.RenderSize))));
        });
        static bool Overlap(Rect a, Rect b) { a.Intersect(b); return !a.IsEmpty && a.Width > 1 && a.Height > 1; }
        static IEnumerable<ButtonBase> Buttons(DependencyObject o)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            {
                var c = VisualTreeHelper.GetChild(o, i);
                if (c is ButtonBase b) yield return b;
                else foreach (var x in Buttons(c)) yield return x;
            }
        }
    }

    static async Task BatchPart(string folder)
    {
        string pics = Path.Combine(folder, "Stapel"), output = Path.Combine(folder, "Ausgabe");
        for (int i = 0; i < 5; i++) Demo.WriteJpeg(Path.Combine(pics, $"S_{i}.jpg"), i, new DateTime(2025, 8, 1, 14, 30, 0).AddDays(i));
        Demo.WriteJpeg(Path.Combine(pics, "Hoch.jpg"), 8, new DateTime(2025, 8, 9), orientation: 6);
        var clear = new byte[60 * 40 * 4];
        for (int i = 0; i < clear.Length / 2; i += 4) { clear[i + 2] = 200; clear[i + 3] = 255; } // oben rot, unten durchsichtig
        SavePng(Effects.Write(60, 40, clear, 240), Path.Combine(pics, "Logo.png"));
        File.WriteAllBytes(Path.Combine(pics, "Film.mp4"), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(pics, "kaputt.jpg"), "kein Bild");
        var before = Directory.GetFiles(pics).ToDictionary(f => f, Hash);
        var lib = new Library(Path.Combine(folder, "DatenStapel"));
        var win = new MainWindow(lib);
        win.Show();
        await lib.StartAsync();
        await lib.AddRootAsync(pics);
        await Until(() => lib.Photos.All(p => p.Indexed));
        Photo P(string name) => lib.Photos.Single(p => p.Name == name);
        Task<(List<string> Done, List<string> Errors)> Go(BatchOptions o, params string[] names) => Task.Run(() => Batch.Run(Batch.Plan(names.Select(P).ToList(), o), o, null, default));

        var (done, errors) = await Go(new() { MaxPx = 300, Auto = true, Pattern = "Sommer_[Nr]", Start = 9, Folder = output }, "S_2.jpg", "S_0.jpg", "Hoch.jpg");
        Check($"Stapel: Nummern in Reihenfolge ({string.Join(",", done.Select(Path.GetFileName).Order())})", errors.Count == 0 && done.Select(Path.GetFileName).Order().SequenceEqual(["Sommer_009.jpg", "Sommer_010.jpg", "Sommer_011.jpg"])
            && Images.ReadInfo(Path.Combine(output, "Sommer_009.jpg")).Taken == P("S_2.jpg").Date);
        Check("Stapel: verkleinert, Hochkant bleibt hochkant", Images.ReadInfo(Path.Combine(output, "Sommer_010.jpg")) is { Width: 300, Height: 200 } && Images.ReadInfo(Path.Combine(output, "Sommer_011.jpg")) is { Width: 200, Height: 300 });
        (done, _) = await Go(new() { Pattern = "[Datum]_[Zeit]_[Name]", Folder = output }, "S_1.jpg", "Film.mp4");
        Check("Stapel: reines Umbenennen kopiert ohne Qualitätsverlust, auch Videos", Hash(Path.Combine(output, "2025-08-02_14-30-00_S_1.jpg")) == Hash(Path.Combine(pics, "S_1.jpg")) && done.Any(f => f.EndsWith("_Film.mp4")));
        (done, _) = await Go(new() { Pattern = "[Name]", Format = BatchFormat.Jpeg }, "S_3.jpg", "S_3.jpg", "Logo.png");
        Check($"Stapel: gleicher Name neben dem Original überschreibt nichts ({string.Join(",", done.Select(Path.GetFileName).Order())})", done.Select(Path.GetFileName).Order().SequenceEqual(["Logo.jpg", "S_3_2.jpg", "S_3_3.jpg"]));
        Check("Stapel: Datum bleibt auch beim Umwandeln von PNG", Images.ReadInfo(Path.Combine(pics, "Logo.jpg")).Taken is { } when && Math.Abs((when - P("Logo.png").Date).TotalSeconds) < 1.5);
        var logo = Effects.Read(Images.Load(Path.Combine(pics, "Logo.jpg"), 0)).Data;
        Check("Stapel: durchsichtige Flächen werden im JPG weiß", logo[^4] > 245 && logo[^3] > 245 && logo[^2] > 245 && logo[2] > 150 && logo[0] < 60);
        (done, _) = await Go(new() { Effect = Effects.All.First(f => f.Name == "Schwarzweiß"), Format = BatchFormat.Png, Folder = output, Pattern = "a:b\\c*[Name]" }, "S_4.jpg");
        var grey = Effects.Read(Images.Load(done.Single(), 0)).Data;
        Check($"Stapel: Effekt als PNG, unerlaubte Zeichen ersetzt ({Path.GetFileName(done[0])})", Path.GetFileName(done[0]) == "a_b_c_S_4.png" && grey[4000] == grey[4001] && grey[4001] == grey[4002]);
        lib.Rotate([P("S_0.jpg")], 90);
        (done, errors) = await Go(new() { Folder = output }, "S_0.jpg", "kaputt.jpg");
        Check($"Stapel: angezeigte Drehung übernommen; kopiert auch Unlesbares ohne Änderung", Images.ReadInfo(Path.Combine(output, "S_0_bearbeitet.jpg")) is { Width: 600, Height: 900 } && errors.Count == 0);
        (done, errors) = await Go(new() { Folder = output, Auto = true }, "kaputt.jpg", "S_1.jpg");
        Check($"Stapel: defekte Datei wird gemeldet, der Rest läuft weiter ({string.Join(";", errors)})", errors.Count == 1 && done.Count == 1);
        var stop = new CancellationTokenSource(); stop.Cancel();
        int count = Directory.GetFiles(output).Length;
        var plan = Batch.Plan(lib.Photos, new() { Folder = output });
        await Task.Run(() => Batch.Run(plan, new() { Folder = output }, null, stop.Token));
        Check("Stapel: Abbrechen hinterlässt keine Reste", Directory.GetFiles(output).Length == count && Directory.GetFiles(folder, "*.kopie", SearchOption.AllDirectories).Length == 0);

        var w = new BatchWindow([P("S_2.jpg"), P("S_1.jpg"), P("Film.mp4"), P("Hoch.jpg")]);
        w.Show();
        w.ChooseForTest(auto: true, effect: 2, size: 3, target: Path.Combine(folder, "Fenster"), pattern: "Fest_[Nr]");
        await w.PreviewAsync();
        await Shot((FrameworkElement)w.Content, Path.Combine(folder, "stapel.png"));
        await w.RunAsync();
        Check($"Stapel: Fenster ({w.Info})", w.Results.Count == 4 && File.Exists(Path.Combine(folder, "Fenster", "Fest_003.mp4")));
        w.Close();
        Check("Stapel: Originale unverändert", before.All(b => Hash(b.Key) == b.Value));
        win.Close();

        // Kleine Leistungsprobe mit 12 Megapixeln
        var bigFile = Path.Combine(folder, "gross.jpg");
        Demo.WriteJpeg(bigFile, 3, DateTime.Now, w: 4000, h: 3000);
        var root = new Root { Path = folder, Online = true };
        var bigs = Enumerable.Range(0, 6).Select(_ => Photo.FromFile(root, new FileInfo(bigFile))).ToList();
        async Task<double> Time(BatchOptions o) { var t = Stopwatch.StartNew(); await Task.Run(() => Batch.Run(Batch.Plan(bigs, o), o, null, default)); return t.Elapsed.TotalSeconds / 6; }
        double full = await Time(new() { Auto = true, Folder = output }), small = await Time(new() { Auto = true, MaxPx = 1920, Folder = output });
        Log.Add($"       Je Foto mit 12 Megapixeln: volle Größe {full:0.00} s, auf 1920 Pixel {small:0.00} s, Speicher höchstens {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
        Check("Stapel: unter 3 s je Foto", full < 3 && small < 3);
    }

    /// <summary>Fotografiert eine gemalte Rundum-Szene mit bekannter Kamera; das Panorama muss dieselbe Szene wieder ergeben.</summary>
    static async Task BackupPart(string folder)
    {
        string pics = Path.Combine(folder, "Bilder"), more = Path.Combine(folder, "Zweite"), usb = Path.Combine(folder, "Platte");
        for (int i = 0; i < 6; i++) Demo.WriteJpeg(Path.Combine(pics, i < 3 ? "" : "Größe & Ähnliches", $"B_{i}.jpg"), i, new DateTime(2024, 7, 1 + i));
        Demo.WriteJpeg(Path.Combine(more, "B_0.jpg"), 9, new DateTime(2025, 1, 1));
        File.WriteAllText(Path.Combine(pics, "Notiz.txt"), "kein Foto");
        File.WriteAllText(Path.Combine(pics, "Karte.fotoprojekt"), "Projekt");
        File.WriteAllBytes(Path.Combine(pics, "Film.mp4"), new byte[3_000_000]);
        foreach (var f in Directory.GetFiles(pics)) File.SetLastWriteTime(f, new DateTime(2024, 1, 15, 12, 0, 1));
        var before = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => f, Hash);
        Directory.CreateDirectory(usb);
        File.WriteAllText(Path.Combine(usb, "Fremd.txt"), "gehört jemand anderem");
        uint disk = Library.SerialOf(folder);
        var a = new Root { Path = pics, Serial = disk, Online = true };
        var b = new Root { Path = more, Serial = disk, Online = true };
        var away = new Root { Path = @"X:\Weg", Serial = 5 };
        string dir = PhotoBackup.DirFor(usb);
        PhotoBackup.Plan Look(params Root[] r) => PhotoBackup.Compare(r, dir, _ => false);
        PhotoBackup.Result Copy(PhotoBackup.Plan p, CancellationToken ct = default) => PhotoBackup.Run(p, f => File.WriteAllText(f, "db"), null, ct);
        string At(string source) => Path.Combine(dir, "Laufwerk " + char.ToUpper(source[0]), source[3..]);
        List<string> Kept() => Directory.GetFiles(usb, "*", SearchOption.AllDirectories).ToList();

        var plan = Look(a, b, away);
        Check($"Sichern: Vergleich zählt Fotos, Videos, Projekte ({plan.Total}, {plan.Bytes} Bytes)", plan is { Total: 9, Todo.Count: 9 } && plan.Offline.Single() == away.Path && !Directory.Exists(dir));
        var r1 = Copy(plan);
        Check("Sichern: alles kopiert, Inhalt und Datum gleich", r1 is { Copied: 9, Errors.Count: 0 } && plan.Todo.All(t => Hash(At(t.Source)) == before[t.Source] && File.GetLastWriteTimeUtc(At(t.Source)) == File.GetLastWriteTimeUtc(t.Source)));
        Check("Sichern: Sterne und Anleitung dabei", Directory.GetFiles(Path.Combine(dir, "Sterne und Alben")).Length == 1 && File.Exists(Path.Combine(dir, "So geht das Zurückholen.txt")));
        Check("Sichern: beim zweiten Mal gibt es nichts zu tun", Look(a, b).Todo.Count == 0);

        // Zeitstempel: FAT rundet und verschiebt um eine Stunde; ganz falsche Zeit führt nur zum Nachprüfen
        string one = Path.Combine(pics, "B_1.jpg"), two = Path.Combine(pics, "B_2.jpg");
        File.SetLastWriteTimeUtc(At(one), File.GetLastWriteTimeUtc(one).AddSeconds(3601));
        Check("Sichern: Sommerzeit auf FAT-Platten stört nicht", Look(a, b).Todo.Count == 0);
        File.SetLastWriteTimeUtc(At(one), DateTime.UtcNow);
        int count = Kept().Count;
        var r2 = Copy(Look(a, b));
        Check("Sichern: gleicher Inhalt mit anderer Zeit wird nicht doppelt kopiert", r2 is { Copied: 0, Already: 1 } && Kept().Count == count + 1 && Look(a, b).Todo.Count == 0); // +1 = Sterne

        // Geändert und gelöscht: Die alte Fassung bleibt
        var old = Hash(At(two));
        Demo.WriteJpeg(two, 77, new DateTime(2024, 7, 9));
        File.Delete(one);
        var r3 = Copy(Look(a, b));
        string second = At(two).Replace("B_2.jpg", "B_2 (Fassung 2).jpg");
        Check("Sichern: geändertes Foto kommt daneben, altes bleibt", r3.Copied == 1 && Hash(At(two)) == old && Hash(second) == Hash(two));
        Check("Sichern: am Computer gelöschtes Foto bleibt gesichert", Hash(At(one)) == before[one]);
        Check("Sichern: danach ist wieder alles gleich", Look(a, b).Todo.Count == 0);
        Demo.WriteJpeg(two, 78, new DateTime(2024, 7, 10));
        Copy(Look(a, b));
        Check("Sichern: dritte Fassung", Hash(second.Replace("Fassung 2", "Fassung 3")) == Hash(two) && Hash(At(two)) == old && Look(a, b).Todo.Count == 0);

        // Störungen
        Demo.WriteJpeg(Path.Combine(pics, "Neu_1.jpg"), 20, DateTime.Now);
        Demo.WriteJpeg(Path.Combine(pics, "Neu_2.jpg"), 21, DateTime.Now);
        using (new FileStream(Path.Combine(pics, "Neu_1.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var r4 = Copy(Look(a, b));
            Check("Sichern: gesperrte Datei wird gemeldet, der Rest läuft weiter", r4 is { Copied: 1, Errors.Count: 1 } && r4.Errors[0].Contains("Neu_1.jpg"));
        }
        var big = Path.Combine(pics, "Gross.mp4");
        File.WriteAllBytes(big, new byte[60_000_000]);
        var stop = new CancellationTokenSource();
        var r5 = PhotoBackup.Run(Look(a, b), _ => { }, new Now<(int, long)>(p => { if (p.Item2 > 20_000_000) stop.Cancel(); }), stop.Token);
        Check("Sichern: Anhalten mitten in einem Film hinterlässt nichts Halbes", r5.Canceled && !File.Exists(At(big)) && !Kept().Any(f => f.EndsWith(".kopie")));
        var time = Stopwatch.StartNew();
        Check("Sichern: danach geht es weiter", Copy(Look(a, b)).Copied >= 1 && Hash(At(big)) == Hash(big));
        Log.Add($"       60 MB kopieren und prüfen: {time.Elapsed.TotalSeconds:0.00} s");
        Demo.WriteJpeg(Path.Combine(pics, "Neu_3.jpg"), 22, DateTime.Now);
        var gone = Look(a);
        var hidden = usb + "_weg";
        Directory.Move(usb, hidden);
        File.WriteAllText(usb, ""); // Platte ist nicht mehr beschreibbar
        bool refused = false;
        try { Copy(gone); } catch (IOException) { refused = true; }
        File.Delete(usb);
        Directory.Move(hidden, usb);
        Check("Sichern: nicht beschreibbare Platte wird gemeldet", refused);
        Check("Sichern: Fremdes auf der Platte unberührt", File.ReadAllText(Path.Combine(usb, "Fremd.txt")).StartsWith("gehört"));

        // Laufwerksbuchstaben
        var drives = new Dictionary<uint, string>();
        string Top(char letter, uint serial) => PhotoBackup.TopFolder(new Root { Path = letter + @":\Fotos", Serial = serial }, drives, _ => false);
        Check("Sichern: Platten werden an der Kennung erkannt", Top('E', 1) == "Laufwerk E" && Top('F', 1) == "Laufwerk E" && Top('E', 2) == "Laufwerk E 2" && Top('E', 2) == "Laufwerk E 2" && Top('G', 0) == "Laufwerk G");
        Check("Sichern: Windows-Platte wird nicht als Ziel angeboten", PhotoBackup.DiskOf(folder) >= 0 && PhotoBackup.SameDisk(folder, folder) && PhotoBackup.FindDrives().All(d => !d.Path.StartsWith(Path.GetPathRoot(Environment.SystemDirectory)!)));

        // Erinnerung
        var day = new DateTime(2026, 1, 31);
        var set = new Settings { LastBackup = day };
        Check("Sichern: Erinnerung einen Monat nach der letzten Sicherung", !set.BackupDue(day.AddDays(27)) && set.BackupDue(day.AddDays(28)));
        var off = new Settings { LastBackup = day, BackupReminder = false };
        Check("Sichern: Erinnerung abschaltbar", !off.BackupDue(day.AddYears(1)));

        // Fenster mit echter Sammlung
        var lib = new Library(Path.Combine(folder, "DatenSichern"));
        await lib.StartAsync();
        await lib.AddRootAsync(pics);
        await lib.AddRootAsync(usb);
        Check("Sichern: Sicherung erscheint nicht als doppelte Fotos", lib.Photos.Count(p => p.Name == "Neu_2.jpg") == 1);
        await lib.RemoveRootAsync(lib.Roots.Single(r => r.Path == usb));
        lib.SetRating([lib.Photos.First(p => p.Name == "Neu_2.jpg")], 5);
        var win = new BackupWindow(lib);
        win.Show();
        await Until(() => win.Info.StartsWith("Bitte jetzt") || win.Ready); // erste Suche nach Laufwerken
        await win.CompareAsync(usb, false);
        Check($"Sichern: Fenster nennt, was fehlt, und warnt vor derselben Platte ({win.Info.Split((char)10)[0]})", win.Ready && win.Info.StartsWith("Noch nicht gesichert: 1 von ") && win.Info.Contains("derselben Festplatte"));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "sichern-1.png"));
        Demo.WriteJpeg(Path.Combine(pics, "Neu_5.jpg"), 24, DateTime.Now);
        await win.RunAsync();
        Check("Sichern: Kopie auf derselben Platte gilt nicht als vollständige Sicherung", win.Info.StartsWith("Fertig!") && Settings.Current.LastBackup is null && Settings.Current.RemindBackup is null);
        win.SameDisk = (_, _) => false;
        await win.CompareAsync(usb, false);
        await win.RunAsync();
        Check("Sichern: Fenster meldet Fertig und merkt sich das Datum", win.Info.StartsWith("Fertig!") && win.Result is { Copied: 1 } && Settings.Current.LastBackup > DateTime.Now.AddMinutes(-1) && Settings.Current.RemindBackup > DateTime.Now.AddDays(27));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "sichern-2.png"));
        var saved = Directory.GetFiles(Path.Combine(dir, "Sterne und Alben"), "*.db").MaxBy(f => new FileInfo(f).Length)!; // die übrigen sind Attrappen von oben
        var restored = Path.Combine(folder, "DatenZurueck");
        Directory.CreateDirectory(restored);
        File.Copy(saved, Path.Combine(restored, "fotostudio.db"));
        using (var again = new Library(restored)) Check("Sichern: Sterne lassen sich aus der Sicherung zurückholen", again.Photos.First(p => p.Name == "Neu_2.jpg").Rating == 5);
        Demo.WriteJpeg(Path.Combine(pics, "Neu_4.jpg"), 23, DateTime.Now);
        win.Free = _ => 1000;
        await win.CompareAsync(usb, false);
        await win.RunAsync();
        Check("Sichern: zu wenig Platz wird vorher gemeldet", win.Info.Contains("nicht genug Platz") && win.Result is null);
        win.Close();
        Check("Sichern: Fenster schließt", !win.IsVisible);
        before.Remove(one); before.Remove(two);
        Check("Sichern: Originale unverändert", before.All(x => Hash(x.Key) == x.Value));
        lib.Dispose();
    }

    /// <summary>Meldet sofort im rechnenden Thread, anders als Progress.</summary>
    sealed class Now<T>(Action<T> to) : IProgress<T> { public void Report(T value) => to(value); }

    static async Task CollagePart(string folder)
    {
        // Anordnung: viele Mischungen, immer alles auf der Seite, nichts überdeckt oder verzerrt
        var rnd = new Random(3);
        double[] shapes = [1.5, 4 / 3.0, 16 / 9.0, 2 / 3.0, 0.75, 1, 4, 0.3];
        bool inside = true, apart = true, whole = true, complete = true, stable = true;
        double worst = 1;
        foreach (var style in Enum.GetValues<CollageStyle>())
            foreach (double page in new[] { 1.5, 1 / 1.5, 1 })
                foreach (double gap in new[] { 0.0, 35, 100 })
                    for (int n = 2; n <= Collage.MaxPhotos; n++)
                    {
                        var a = Enumerable.Range(0, n).Select(_ => shapes[rnd.Next(n % 2 == 0 ? 5 : shapes.Length)]).ToList();
                        var c = new Collage(style, page, Colors.White, gap, n % 3 == 0 ? "Titel" : "", n);
                        var size = c.Page(1500);
                        var cells = c.Arrange(a, size);
                        complete &= cells.Select(x => x.Photo).Order().SequenceEqual(Enumerable.Range(0, n)) && cells.All(x => x.Area.Width > 5 && x.Area.Height > 5);
                        var bounds = new Rect(-0.01, -0.01, size.Width + 0.02, size.Height + 0.02);
                        inside &= cells.All(x => bounds.Contains(new RotateTransform(x.Angle, x.Area.X + x.Area.Width / 2, x.Area.Y + x.Area.Height / 2).TransformBounds(x.Area)));
                        if (style != CollageStyle.Loose) apart &= cells.All(x => cells.All(y => y == x || !Cross(x.Area, y.Area)));
                        if (style == CollageStyle.Whole)
                        {
                            whole &= cells.All(x => Math.Abs(x.Area.Width / x.Area.Height / a[x.Photo] - 1) < 1e-6);
                            if (n % 2 == 0 && gap == 0 && n > 5) worst = Math.Min(worst, cells.Sum(x => x.Area.Width * x.Area.Height) / (size.Width * size.Height));
                        }
                        stable &= cells.SequenceEqual(c.Arrange(a, size));
                    }
        static bool Cross(Rect a, Rect b) { a.Intersect(b); return !a.IsEmpty && a.Width > 0.01 && a.Height > 0.01; }
        Check("Collage: jedes Foto hat genau einen Platz", complete);
        Check("Collage: nichts ragt über die Seite", inside);
        Check("Collage: nichts überdeckt sich", apart);
        Check($"Collage: „Ganze Fotos“ schneidet nichts ab (Seite mindestens zu {worst:P0} gefüllt)", whole && worst > 0.6);
        Check("Collage: gleiche Einstellungen, gleiches Ergebnis", stable);

        // Fenster mit echten Dateien: quer, hoch, Drehung in der Datei, eine kaputte
        string pics = Path.Combine(folder, "Collage");
        for (int i = 0; i < 6; i++) Demo.WriteJpeg(Path.Combine(pics, $"C_{i}.jpg"), i, new DateTime(2025, 6, 1 + i), orientation: (ushort)(i == 4 ? 6 : 1), w: i == 1 ? 600 : 3000, h: i == 1 ? 900 : 2000);
        File.WriteAllText(Path.Combine(pics, "C_kaputt.jpg"), "kein Bild");
        var before = Directory.GetFiles(pics).ToDictionary(f => f, Hash);
        var home = new Root { Path = pics, Online = true };
        var photos = before.Keys.Order().Select(f => Photo.FromFile(home, new FileInfo(f))).ToList();
        var win = new CollageWindow(photos);
        win.Show();
        T Find<T>(string name) where T : FrameworkElement => All(win).OfType<T>().First(e => System.Windows.Automation.AutomationProperties.GetName(e) == name || (e as System.Windows.Controls.ContentControl)?.Content as string == name);
        static IEnumerable<DependencyObject> All(DependencyObject o) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(o)).Select(i => VisualTreeHelper.GetChild(o, i)).SelectMany(c => All(c).Prepend(c));
        Check("Collage: Vorschau erscheint, kaputte Datei wird genannt", await Until(() => win.Ready) && win.Info.Contains("C_kaputt.jpg") && win.Order.Count == 6);
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "collage-0.png"));
        var style2 = Find<System.Windows.Controls.ListBox>("Anordnung");
        Find<System.Windows.Controls.TextBox>("Überschrift").Text = "Sommer am See";
        for (int i = 1; i < 4; i++)
        {
            style2.SelectedIndex = i;
            if (i == 3) Find<System.Windows.Controls.ComboBox>("Hintergrund").SelectedIndex = 3;
            await Task.Delay(100);
            await Until(() => win.Ready);
            await Shot((FrameworkElement)win.Content, Path.Combine(folder, $"collage-{i}.png"));
        }
        style2.SelectedIndex = 1;
        await Task.Delay(100);
        await Until(() => win.Ready);
        var old = win.Order;
        win.Pick(new(0.1, 0.3));
        Check("Collage: angeklicktes Foto wartet auf das zweite", win.Info.Contains("tauschen soll") && win.Order.SequenceEqual(old));
        win.Pick(new(0.9, 0.9));
        Check("Collage: zwei Klicks tauschen genau zwei Fotos", win.Order[0] == old[5] && win.Order[5] == old[0] && win.Order.Skip(1).Take(4).SequenceEqual(old.Skip(1).Take(4)));
        win.Mix();
        Check("Collage: Mischen behält alle Fotos", !win.Order.SequenceEqual(old) && win.Order.ToHashSet().SetEquals(old));
        var time = Stopwatch.StartNew();
        var preview = win.Current.Render(1000, win.Order.Select(p => Images.ReadInfo(p.FullPath)).Select(i => (double)i.Width / i.Height).ToList(), (i, px) => Images.Load(win.Order[i].FullPath, px, 0));
        await win.SaveAsync();
        var info = win.Result is { } r ? Images.ReadInfo(r) : null;
        Log.Add($"       Collage aus 6 Fotos: {time.Elapsed.TotalSeconds:0.0} s, {info?.Width}x{info?.Height}");
        Check("Collage: gespeichert neben den Fotos, in Druckqualität", win.Result == Path.Combine(pics, "Collage.jpg") && info is { Width: 5000, Height: 3333 } && !win.IsVisible);
        var (p1, _) = Effects.Read(preview);
        var saved = Images.Load(win.Result!, 1000);
        var (p2, _) = Effects.Read(saved);
        SavePng(preview, Path.Combine(folder, "collage-vorschau.png"));
        SavePng(saved, Path.Combine(folder, "collage-datei.png"));
        double differ = Enumerable.Range(0, Math.Min(p1.Length, p2.Length)).Average(i => Math.Abs(p1[i] - p2[i]));
        Check($"Collage: Datei sieht aus wie die Vorschau (Abweichung {differ:0.0}, {preview.PixelWidth}x{preview.PixelHeight} und {saved.PixelWidth}x{saved.PixelHeight})", Math.Abs(preview.PixelHeight - saved.PixelHeight) <= 1 && differ < 3);
        Check("Collage: Originale unverändert", before.All(b => Hash(b.Key) == b.Value));

        var again = new CollageWindow(photos);
        again.Show();
        await Until(() => again.Ready);
        await again.SaveAsync();
        Check("Collage: zweite Collage überschreibt die erste nicht", again.Result is not null && again.Result != win.Result && File.Exists(win.Result));
        var quit = new CollageWindow(photos);
        quit.Show();
        quit.Close();
        Check("Collage: Schließen beim Laden", await Until(() => !quit.IsVisible));
        var bad = new CollageWindow([photos[0], photos[^1]]);
        bad.Show();
        Check("Collage: ein lesbares Foto reicht nicht", await Until(() => bad.Failed) && bad.Info.Contains("mindestens 2"));
        bad.Close();
    }

    static async Task PanoramaPart(string folder)
    {
        string pics = Path.Combine(folder, "Rundblick");
        Directory.CreateDirectory(pics);
        const int TW = 6000, TH = 3000;
        var rnd = new Random(5);
        var v = new DrawingVisual();
        using (var c = v.RenderOpen())
        {
            c.DrawRectangle(new LinearGradientBrush(Color.FromRgb(90, 140, 210), Color.FromRgb(120, 130, 80), 90), null, new(0, 0, TW, TH));
            for (int i = 0; i < 5000; i++)
            {
                var b = new SolidColorBrush(Color.FromRgb((byte)rnd.Next(40, 215), (byte)rnd.Next(40, 215), (byte)rnd.Next(40, 215)));
                double x = rnd.Next(TW), y = rnd.Next(TH), w = rnd.Next(12, 90), h = rnd.Next(12, 90);
                if (i % 3 == 0) c.DrawEllipse(b, null, new(x, y), w / 2, h / 2); else c.DrawRectangle(b, null, new(x, y, w, h));
            }
        }
        var rtb = new RenderTargetBitmap(TW, TH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        var scene = Effects.Read(rtb).Data;
        int At(double yaw, double pitch) => (Math.Clamp((int)((pitch / Math.PI + 0.5) * TH), 0, TH - 1) * TW + (((int)Math.Floor((yaw / (2 * Math.PI) + 0.5) * TW) % TW) + TW) % TW) * 4;

        BitmapSource Snap(double yaw, double pitch, double roll, double light, int w, int h, double focal)
        {
            var o = new byte[w * h * 4];
            double f = focal * Math.Max(w, h), cy = Math.Cos(yaw), sy = Math.Sin(yaw), cp = Math.Cos(pitch), sp = Math.Sin(pitch), cr = Math.Cos(roll), sr = Math.Sin(roll);
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    double a = (x - (w - 1) / 2.0) / f, b = (y - (h - 1) / 2.0) / f, x1 = a * cr - b * sr, y1 = a * sr + b * cr, y2 = y1 * cp + sp, z2 = cp - y1 * sp, x3 = x1 * cy + z2 * sy, z3 = z2 * cy - x1 * sy;
                    int s = At(Math.Atan2(x3, z3), Math.Atan2(y2, Math.Sqrt(x3 * x3 + z3 * z3))), t = (y * w + x) * 4;
                    for (int ch = 0; ch < 3; ch++) o[t + ch] = (byte)Math.Min(255, scene[s + ch] * light);
                    o[t + 3] = 255;
                }
            });
            return Effects.Write(w, h, o, w * 4);
        }
        // Mittlere Abweichung von der Szene; yaw und pitch sagen, wohin ein Punkt des Panoramas blickt.
        double Off(BitmapSource img, Func<double, double, (double, double)> look)
        {
            var (px, stride) = Effects.Read(img);
            double sum = 0; int count = 0;
            for (int y = 3; y < img.PixelHeight; y += 7) for (int x = 3; x < img.PixelWidth; x += 7)
            {
                var (yaw, pitch) = look(x - img.PixelWidth / 2.0, y - img.PixelHeight / 2.0);
                int s = At(yaw, pitch), t = y * stride + x * 4;
                for (int ch = 0; ch < 3; ch++) sum += Math.Abs(px[t + ch] - scene[s + ch]);
                count += 3;
            }
            return sum / count;
        }

        // Eine Reihe aus der Hand: leicht verwackelt, verschieden hell, nicht der Reihe nach
        double[] turn = [0.9, -0.9, 0, -0.45, 0.45];
        var row = turn.Select((y, i) => Snap(y, 0.02 * (i % 3 - 1), 0.015 * (i % 2 * 2 - 1), 1 - 0.06 * (i % 3), 900, 600, 0.9)).ToList();
        var p = await Task.Run(() => Panorama.Create(row));
        Check($"Panorama: Reihe erkannt ({p?.InfoForTest})", p is { Used.Length: 5 } && Math.Abs(p.FocalForTest - 0.9) < 0.015 && Math.Abs(p.DegreesWide - 161) < 6);
        if (p is null) return;
        var all = await Task.Run(() => p.Render(3000, 9_000_000, false));
        var cut = await Task.Run(() => p.Render(3000, 9_000_000, true));
        double k = all.PixelWidth / (p.DegreesWide * Math.PI / 180);
        double off = Enumerable.Range(-8, 17).Min(dy => Off(cut, (x, y) => (x / k, Math.Atan((y + dy * 4) / k)))), wrong = Off(cut, (x, y) => (x / k + 0.3, Math.Atan(y / k)));
        Check($"Panorama: gleicht der Szene (Abweichung {off:0.0}, falsch ausgerichtet {wrong:0.0})", off < wrong * 0.45);
        var edges = Effects.Read(cut).Data;
        bool white = false;
        for (int i = 0; i < edges.Length; i += 4) white |= edges[i] == 255 && edges[i + 1] == 255 && edges[i + 2] == 255;
        Check($"Panorama: ohne leere Ecken zugeschnitten ({all.PixelWidth}x{all.PixelHeight} zu {cut.PixelWidth}x{cut.PixelHeight})", !white && cut.PixelHeight > all.PixelHeight * 0.7 && cut.PixelWidth > all.PixelWidth * 0.85);

        var tall = await Task.Run(() => Panorama.Create([Snap(0, -0.5, 0, 1, 900, 600, 0.9), Snap(0, 0, 0, 1, 900, 600, 0.9), Snap(0, 0.5, 0, 1, 900, 600, 0.9)]));
        var tallImg = tall is null ? null : await Task.Run(() => tall.Render(1500, 2_000_000, true));
        Check($"Panorama: übereinander ({tall?.InfoForTest})", tall is { Used.Length: 3 } && tallImg!.PixelHeight > tallImg.PixelWidth);
        var grid = await Task.Run(() => Panorama.Create([.. from y in new[] { -0.22, 0.22 } from x in new[] { -0.4, 0, 0.4 } select Snap(x, y, 0, 1, 900, 600, 0.9)]));
        Check($"Panorama: zwei Reihen ({grid?.InfoForTest})", grid is { Used.Length: 6 } && Math.Abs(grid.FocalForTest - 0.9) < 0.02);
        var round = await Task.Run(() => Panorama.Create([.. Enumerable.Range(0, 10).Select(i => Snap(i * Math.PI / 5, 0, 0, 1, 900, 600, 0.9))]));
        var roundImg = round is null ? null : await Task.Run(() => round.Render(2400, 3_000_000, true));
        Check($"Panorama: voller Rundblick ({round?.InfoForTest}; {roundImg?.PixelWidth}x{roundImg?.PixelHeight})", round is { Used.Length: 10, DegreesWide: > 355 } && roundImg!.PixelWidth > roundImg.PixelHeight * 5);
        if (roundImg is not null) SavePng(roundImg, Path.Combine(folder, "panorama-rund.png"));
        var plain = Effects.Write(600, 400, Enumerable.Repeat((byte)200, 600 * 400 * 4).ToArray(), 2400);
        Check("Panorama: Fremdes, Leeres und Winziges passt nicht zusammen", await Task.Run(() => Panorama.Create([Snap(0, 0, 0, 1, 900, 600, 0.9), Snap(2.5, 0, 0, 1, 900, 600, 0.9)]) is null
            && Panorama.Create([plain, plain]) is null && Panorama.Create([Demo.Paint(1, 20, 10), Demo.Paint(1, 20, 10), Demo.Paint(1, 1, 1)]) is null));

        // Fenster mit echten Dateien in 12 Megapixeln und einem Foto, das nicht dazugehört
        for (int i = 0; i < 5; i++) Images.SaveJpeg(Snap(turn[i], 0.02 * (i % 3 - 1), 0, 1, 4000, 3000, 0.9), Path.Combine(pics, $"P_{i}.jpg"), taken: new DateTime(2025, 6, 1, 12, i, 0));
        Demo.WriteJpeg(Path.Combine(pics, "P_9.jpg"), 3, DateTime.Now);
        var before = Directory.GetFiles(pics).ToDictionary(f => f, Hash);
        var home = new Root { Path = pics, Online = true };
        var photos = before.Keys.Order().Select(f => Photo.FromFile(home, new FileInfo(f))).ToList();
        var win = new PanoramaWindow(photos);
        win.Show();
        Check("Panorama: Vorschau im Fenster", await Until(() => win.Ready || win.Failed, 40) && win.Ready && win.Info.Contains("P_9.jpg"));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "panorama.png"));
        var time = Stopwatch.StartNew();
        await win.SaveAsync();
        double seconds = time.Elapsed.TotalSeconds;
        var info = win.Result is { } r ? Images.ReadInfo(r) : null;
        Log.Add($"       Panorama aus 5 Fotos mit 12 Megapixeln: {seconds:0.0} s, {info?.Width}x{info?.Height}, Speicher höchstens {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
        Check($"Panorama: gespeichert neben den Fotos ({Path.GetFileName(win.Result)})", win.Result == Path.Combine(pics, "P_0_Panorama.jpg") && info is { Width: > 7000 } && info.Taken == new DateTime(2025, 6, 1, 12, 0, 0) && !win.IsVisible);
        Check("Panorama: Originale unverändert", before.All(b => Hash(b.Key) == b.Value));

        File.WriteAllText(Path.Combine(pics, "kaputt.jpg"), "kein Bild");
        var bad = new PanoramaWindow([photos[0], Photo.FromFile(home, new FileInfo(Path.Combine(pics, "kaputt.jpg")))]);
        bad.Show();
        Check("Panorama: unlesbares Foto wird genannt", await Until(() => bad.Failed) && bad.Info.Contains("kaputt.jpg"));
        bad.Close();
        var quit = new PanoramaWindow(photos);
        quit.Show();
        quit.Close();
        Check("Panorama: Schließen während der Berechnung", await Until(() => !quit.IsVisible) && Directory.GetFiles(pics).Length == before.Count + 2);
    }

    /// <summary>Baut eine kleine RAW-Datei wie Nikon oder Canon: Verzeichnis, Aufnahmedaten, kleines und großes JPG.</summary>
    static byte[] FakeRaw(byte[] big, byte[] small, bool hidden, bool motorola)
    {
        var o = new MemoryStream();
        void N(uint v, int size) { for (int k = 0; k < size; k++) o.WriteByte((byte)(v >> 8 * (motorola ? size - 1 - k : k))); }
        void E(int tag, int type, uint count, uint value) { N((uint)tag, 2); N((uint)type, 2); N(count, 4); if (type == 3) { N(value, 2); N(0, 2); } else N(value, 4); }
        const uint Model = 200, Date = 220, Ex = 240, Sub = 300, Third = 400, Small = 500;
        uint large = Small + (uint)small.Length + 7;
        o.Write(motorola ? "MM"u8 : "II"u8); N(42, 2); N(8, 4);
        N(6, 2); E(0x110, 2, 9, Model); E(0x112, 3, 1, 6); E(0x201, 4, 1, Small); E(0x202, 4, 1, (uint)small.Length); E(0x14A, 4, 1, Sub); E(0x8769, 4, 1, Ex); N(8, 4); // Verweis im Kreis
        o.SetLength(Model); o.Position = Model; o.Write("Testraw\0\0"u8);
        o.SetLength(Date); o.Position = Date; o.Write("2023:04:05 06:07:08\0"u8);
        o.Position = Ex; N(3, 2); E(0x9003, 2, 20, Date); E(0x8827, 3, 1, 400); E(0x829D, 5, 1, Third); N(0, 4);
        o.SetLength(Sub); o.Position = Sub; N(hidden ? 1u : 2u, 2); if (!hidden) E(0x201, 4, 1, large); E(0x202, 4, 1, (uint)big.Length); N(0, 4);
        o.SetLength(Third); o.Position = Third; N(28, 4); N(10, 4);
        o.SetLength(Small); o.Position = Small; o.Write(small); o.Write(new byte[7]); o.Write(big); o.Write(new byte[5000]);
        return o.ToArray();
    }

    static async Task RawPart(string folder)
    {
        string pics = Path.Combine(folder, "RawFotos"), output = Path.Combine(folder, "RawAusgabe");
        Directory.CreateDirectory(pics);
        byte[] Jpg(int seed, int w, int h) { var f = Path.Combine(folder, $"t{seed}_{w}.jpg"); Demo.WriteJpeg(f, seed, DateTime.Now, w: w, h: h); return File.ReadAllBytes(f); }
        byte[] big = Jpg(3, 3000, 2000), small = Jpg(3, 480, 320), bars = Jpg(3, 640, 480);
        File.WriteAllBytes(Path.Combine(pics, "A.nef"), FakeRaw(big, small, false, true));
        File.WriteAllBytes(Path.Combine(pics, "B.CR2"), FakeRaw(big, small, true, false));
        File.WriteAllBytes(Path.Combine(pics, "C.arw"), FakeRaw(big, bars, false, false));
        File.WriteAllBytes(Path.Combine(pics, "A.jpg"), big);
        var rnd = new Random(1);
        var noise = new byte[300_000];
        rnd.NextBytes(noise);
        File.WriteAllBytes(Path.Combine(pics, "Rauschen.dng"), noise);
        File.WriteAllBytes(Path.Combine(pics, "Leer.raf"), []);
        File.WriteAllBytes(Path.Combine(pics, "Halb.nef"), File.ReadAllBytes(Path.Combine(pics, "A.nef"))[..700]);
        // Zufällig beschädigte Dateien dürfen höchstens als unlesbar gelten.
        int odd = 0;
        var good = FakeRaw(big, small, false, false);
        for (int i = 0; i < 150; i++)
        {
            var b = (byte[])good.Clone();
            for (int k = 0; k < 12; k++) b[rnd.Next(i % 2 == 0 ? 500 : 1200)] = (byte)rnd.Next(256);
            try { new Raw(new MemoryStream(b)).Open(300); }
            catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or OverflowException) { }
            catch (Exception) { odd++; }
        }
        Check("RAW: beschädigte Dateien stören nicht", odd == 0);
        var before = Directory.GetFiles(pics).ToDictionary(f => f, Hash);

        var lib = new Library(Path.Combine(folder, "DatenRaw"));
        var win = new MainWindow(lib);
        win.Show();
        await lib.StartAsync();
        await lib.AddRootAsync(pics);
        Check("RAW: Einlesen wird fertig", await Until(() => lib.Photos.Count == 7 && lib.Photos.All(p => p.Indexed)));
        Photo P(string name) => lib.Photos.Single(p => p.Name == name);
        foreach (var name in new[] { "A.nef", "B.CR2", "C.arw" })
        {
            var p = P(name);
            var full = Images.Load(p.FullPath, 0);
            Check($"RAW: {name} groß, richtig herum, mit Datum und Kamera ({p.Dimensions}, {p.Date}, {p.Camera})", p is { Width: 2000, Height: 3000, Camera: "Testraw" } && p.Date == new DateTime(2023, 4, 5, 6, 7, 8) && full is { PixelWidth: 2000, PixelHeight: 3000 });
        }
        var thumb = Images.Load(P("C.arw").FullPath, 320);
        Check("RAW: Vorschau ohne falsches Seitenverhältnis", thumb.PixelHeight == 320 && Math.Abs(thumb.PixelWidth - 213) <= 1);
        var details = Images.Details(P("A.nef").FullPath);
        Check($"RAW: Aufnahmedetails ({details.Replace("\n", ", ")})", details.Contains("f/2") && details.Contains("ISO: 400") && details.Contains("RAW"));
        win.Manager.PhotosHeader.IsChecked = true;
        win.Manager.Refresh();
        win.Manager.Strip.SelectedItem = P("A.nef");
        Check("RAW: großes Bild in der Übersicht", await Until(() => win.Manager.Big.Source is BitmapSource { PixelHeight: 1920 }));

        var (done, errors) = await Task.Run(() => Batch.Run(Batch.Plan([P("A.nef"), P("B.CR2")], new() { Format = BatchFormat.Jpeg, Pattern = "[Name]", Folder = output }), new() { Format = BatchFormat.Jpeg, Pattern = "[Name]", Folder = output }, null, default));
        Check($"RAW: Stapel wandelt in JPG um ({string.Join(";", errors)})", errors.Count == 0 && File.Exists(Path.Combine(output, "A.jpg")) && Images.ReadInfo(Path.Combine(output, "B.jpg")) is { Width: 2000, Height: 3000 } i2 && i2.Taken == new DateTime(2023, 4, 5, 6, 7, 8));
        var twins = Duplicates.Find(lib.Photos, true, _ => 0, null, default);
        Check("RAW: Paar aus RAW und JPG gilt nicht als doppelt", twins.Exact.Count == 0 && twins.Similar.Count == 0);
        Check("RAW: Originale unverändert", before.All(x => Hash(x.Key) == x.Value));
        win.Close();
        lib.Dispose();

        if (Environment.GetEnvironmentVariable("FOTOSTUDIO_TESTRAW") is not { Length: > 0 } real || !Directory.Exists(real)) { Log.Add("       Ohne echte RAW-Dateien geprüft (FOTOSTUDIO_TESTRAW nicht gesetzt)"); return; }
        var sheet = new DrawingVisual();
        using var dc = sheet.RenderOpen();
        // Manche Kameras legen nur ein Miniaturbild ab, und Windows kennt das Format nicht.
        string[] tiny1 = ["Leica M", "OnePlus", "Plustek"];
        var rows = Directory.GetFiles(real).Where(Raw.IsRaw).Order().AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(f =>
        {
            try
            {
                var t = Stopwatch.StartNew();
                var info = Images.ReadInfo(f);
                var tiny = Images.Load(f, 320);
                double quick = t.Elapsed.TotalMilliseconds;
                t.Restart();
                var full = Images.Load(f, 0);
                string text = $"       {Path.GetFileName(f)}: {info.Width}x{info.Height}, geladen {full.PixelWidth}x{full.PixelHeight}, {info.Taken}, {info.Camera}, Lage {info.Orientation}, {Images.Details(f).Replace("\n", ", ")}, Vorschau {quick:0} ms, voll {t.Elapsed.TotalMilliseconds:0} ms";
                bool fits = Math.Abs(full.PixelWidth - info.Width) <= 2 && Math.Abs(full.PixelHeight - info.Height) <= 2;
                return (Text: text, Image: tiny, Ok: fits && (Math.Max(info.Width, info.Height) >= 900 || tiny1.Any(Path.GetFileName(f).StartsWith)), File: Path.GetFileName(f));
            }
            catch (Exception e) { return (Text: $"       {Path.GetFileName(f)}: {e.GetType().Name} {e.Message}", Image: (BitmapSource?)null, Ok: false, File: Path.GetFileName(f)); }
        }).ToList();
        int n = 0;
        foreach (var (text, tiny, ok, file) in rows)
        {
            Log.Add(text);
            Check($"RAW: {file} lesbar", ok);
            if (tiny is not null) dc.DrawImage(tiny, new(n % 5 * 330, n / 5 * 330, tiny.PixelWidth, tiny.PixelHeight));
            n++;
        }
        dc.Close();
        var rtb = new RenderTargetBitmap(1650, 330 * ((n + 4) / 5), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(sheet);
        SavePng(rtb, Path.Combine(folder, "raw.png"));
    }

    static async Task FacesPart(string folder)
    {
        string pics = Path.Combine(folder, "Leute"), data = Path.Combine(folder, "DatenLeute");
        for (int i = 0; i < 12; i++) Demo.WriteJpeg(Path.Combine(pics, $"L_{i:00}.jpg"), i, new DateTime(2025, 7, 1 + i));
        var before = Directory.GetFiles(pics).ToDictionary(f => f, Hash);
        var lib = new Library(data);
        var win = new MainWindow(lib);
        win.Show();
        var m = win.Manager;
        await lib.StartAsync();
        await lib.AddRootAsync(pics);
        await Until(() => lib.Photos.All(p => p.Indexed));
        Photo P(int i) => lib.Photos.Single(p => p.Name == $"L_{i:00}.jpg");
        var problem = await lib.FindFacesAsync();
        Check($"Gesichter: Suche startet, Landschaften haben keine ({problem})", problem is null && !lib.Photos.Any(lib.FacesPending) && !lib.Faces.Any());

        // Drei gedachte Personen, deren Merkmale leicht schwanken
        var rnd = new Random(3);
        float[] Dir() { var v = new float[128]; for (int i = 0; i < 128; i++) v[i] = (float)(Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble())); return v; }
        sbyte[] Near(float[] c, float noise) { var n = Dir(); return FaceEngine.Pack(c.Select((x, i) => x + noise * n[i]).ToArray()); }
        float[] a = Dir(), b = Dir(), c3 = Dir();
        for (int i = 0; i < 6; i++) lib.AddFaceForTest(P(i), Near(a, 0.5f));
        for (int i = 3; i < 7; i++) lib.AddFaceForTest(P(i), Near(b, 0.5f));
        lib.AddFaceForTest(P(8), Near(c3, 0.5f));
        var groups = await lib.GroupFacesAsync();
        Check($"Gesichter: nach Personen gebündelt ({string.Join("/", groups.Select(g => g.Count))})", groups.Select(g => g.Count).SequenceEqual([6, 4, 1]));

        var w = new FacesWindow(lib);
        w.Show();
        await Until(() => w.Ready);
        Check("Gesichter: Fenster zeigt die häufigste Person zuerst", w.Shown.Count == 6 && w.Questions == 3);
        ((ToggleButton)((System.Windows.Controls.StackPanel)((System.Windows.Controls.ScrollViewer)((System.Windows.Controls.DockPanel)w.Content).Children[4]).Content).Children.OfType<System.Windows.Controls.WrapPanel>().Single().Children[5]).IsChecked = true;
        w.Save("Anna");
        w.Save("  ");
        Check("Gesichter: leerer Name wird abgelehnt", w.Questions == 2 && w.Status.Contains("Namen"));
        w.Save("Opa Karl");
        w.Close();
        Person anna = lib.Persons.Single(p => p.Name == "Anna"), karl = lib.Persons.Single(p => p.Name == "Opa Karl");
        Check("Gesichter: abgewähltes Gesicht bleibt unbenannt", lib.Faces.Count(f => f.Person == anna) == 5);
        lib.AddFaceForTest(P(9), Near(a, 0.5f));
        lib.AddFaceForTest(P(9), Near(a, 0.7f));
        await lib.AssignFacesAsync();
        Check("Gesichter: ähnliche werden selbst zugeordnet, niemand doppelt auf einem Foto", lib.Faces.Count(f => f.Person == anna) == 7 && P(9).Faces!.Count(f => f.Person == anna) == 1 && P(8).PersonText == "");
        lib.NotPerson([P(9)], anna);
        await lib.AssignFacesAsync();
        Check("Gesichter: „Das ist nicht Anna“ wirkt dauerhaft", !P(9).Faces!.Any(f => f.State == FaceState.Automatic && f.Not?.Contains(anna.Id) == true) && P(9).Faces!.Any(f => f.Not?.Contains(anna.Id) == true));

        m.PersonsHeader.IsChecked = true;
        m.PersonList.SelectedIndex = 1;
        Check($"Gesichter: Klick auf Person zeigt ihre Fotos ({m.ViewTitle.Text})", m.ViewTitle.Text == "Opa Karl" && m.Visible.Count == 4);
        m.Search.Text = "anna karl";
        Check("Gesichter: Suche nach zwei Personen auf einem Foto", await Until(() => m.Visible.Count == 3));
        m.Search.Text = "";
        await Until(() => m.Visible.Count == 4);

        lib.IgnoreFaces(P(8).Faces!);
        Check("Gesichter: Unwichtige werden nicht mehr gefragt", !(await lib.GroupFacesAsync()).Any(g => g.Any(f => f.Photo == P(8))));
        karl = lib.RenamePerson(karl, "Karl");
        win.Close();
        lib.Dispose();
        lib = new Library(data);
        Check("Gesichter: Namen überstehen den Neustart", lib.Persons.Select(p => p.Name).SequenceEqual(["Anna", "Karl"]) && P(4).PersonText == "Anna, Karl" && P(8).Faces![0].State == FaceState.Ignored
            && P(9).Faces!.Any(f => f.Not is { Count: 1 }) && P(4).Faces![0].Code.Length == 128 && FaceEngine.Alike(P(4).Faces![0].Code, P(3).Faces![0].Code) > 0.6);
        var merged = lib.RenamePerson(lib.Persons[1], "anna");
        Check("Gesichter: gleicher Name legt zusammen", lib.Persons.Count == 1 && lib.PhotosOf(merged).Count() >= 7);
        await lib.ClearFacesAsync();
        Check("Gesichter: alles löschbar", !lib.Faces.Any() && lib.Persons.Count == 0 && lib.Photos.Count == 12);
        lib.Dispose();
        lib = new Library(data);
        Check("Gesichter: bleibt gelöscht", !lib.Faces.Any() && lib.Persons.Count == 0);

        // Leistungsprobe: 100.000 Gesichter von 5.000 Personen
        var centers = Enumerable.Range(0, 5000).Select(_ => Dir()).ToArray();
        P(0).Faces = Enumerable.Range(0, 100_000).Select(i => new Face { Photo = new Photo(), Pixels = 100, Code = Near(centers[i % 5000], 0.5f) }).ToList();
        var time = Stopwatch.StartNew();
        groups = await lib.GroupFacesAsync();
        Log.Add($"       100.000 Gesichter bündeln: {time.Elapsed.TotalSeconds:0.0} s, {groups.Count:N0} Gruppen");
        Check("Gesichter: 100.000 Gesichter unter 20 s", time.Elapsed.TotalSeconds < 20 && groups.Count is >= 4900 and < 5600);
        Check("Gesichter: Originale unverändert", before.All(x => Hash(x.Key) == x.Value));
        lib.Dispose();

        // Echte Gesichter liegen nicht im Programm; der Ordner wird von außen genannt.
        if (Environment.GetEnvironmentVariable("FOTOSTUDIO_TESTFOTOS") is not { Length: > 0 } real || !Directory.Exists(real)) { Log.Add("       Ohne echte Gesichter geprüft (FOTOSTUDIO_TESTFOTOS nicht gesetzt)"); return; }
        string people = Path.Combine(folder, "Echte");
        Directory.CreateDirectory(people);
        foreach (var f in Directory.GetFiles(real, "*.jpg"))
        {
            // Zu jedem Foto eine kleinere, hellere und gespiegelte Fassung: dieselben Leute müssen zusammenfinden.
            File.Copy(f, Path.Combine(people, Path.GetFileName(f)));
            var small = Images.Load(f, 1100);
            var (px, stride) = Effects.Read(new TransformedBitmap(small, new ScaleTransform(-1, 1)));
            for (int i = 0; i < px.Length; i++) if (i % 4 != 3) px[i] = (byte)Math.Min(255, px[i] * 1.15);
            Images.SaveJpeg(Effects.Write(small.PixelWidth, small.PixelHeight, px, stride), Path.Combine(people, Path.GetFileNameWithoutExtension(f) + " Kopie.jpg"));
        }
        lib = new Library(Path.Combine(folder, "DatenEchte"));
        win = new MainWindow(lib);
        win.Show();
        await lib.StartAsync();
        await lib.AddRootAsync(people);
        await Until(() => lib.Photos.All(p => p.Indexed));
        time.Restart();
        problem = await lib.FindFacesAsync();
        Log.Add($"       {lib.Photos.Count} echte Fotos: {time.Elapsed.TotalSeconds:0.0} s, {lib.Faces.Count()} Gesichter, Speicher höchstens {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
        groups = await lib.GroupFacesAsync();
        static string Stem(Face f) => f.Photo.Name.Replace(" Kopie", "");
        int pairs = groups.Count(g => g.Count >= 2), mixed = groups.Count(g => g.Select(Stem).Distinct().Count() > 1);
        int twice = groups.Sum(g => g.GroupBy(f => f.Photo).Sum(x => x.Count() - 1));
        Log.Add($"       Gruppen {groups.Count}, davon mit beiden Fassungen {pairs}, über mehrere Fotos {mixed}, zwei Leute vermischt {twice}");
        Check($"Gesichter: echte Personen wiedererkannt ({problem})", problem is null && lib.Faces.Count() > 60 && pairs > groups.Count * 0.7 && twice == 0);
        w = new FacesWindow(lib);
        w.Show();
        await Until(() => w.Ready && w.Shown.All(f => f.Image is not null));
        await Shot((FrameworkElement)w.Content, Path.Combine(folder, "gesichter-fragen.png"));
        for (int i = 0; i < 4; i++) w.Save(new[] { "Anna", "Bernd", "Clara", "Dieter" }[i]);
        w.Close();
        await lib.AssignFacesAsync();
        win.Manager.PersonsHeader.IsChecked = true;
        win.Manager.PersonList.SelectedIndex = 0;
        await Until(() => win.Manager.Big.Source is BitmapSource { PixelWidth: > 1000 } && win.Manager.PersonList.Items.Cast<PersonInfo>().All(p => p.Cover?.Image is not null));
        await Shot((FrameworkElement)win.Content, Path.Combine(folder, "gesichter-personen.png"));
        // Nach dem Drehen wird neu gesucht; zurückgedreht sind die Namen wieder da, solange das Gesicht gefunden wird.
        var turned = lib.PhotosOf(lib.Persons[0]).First();
        File.SetLastWriteTimeUtc(turned.FullPath, DateTime.UtcNow);
        await lib.ScanAsync(turned.Root);
        await Until(() => lib.FacesPending(turned));
        await lib.FindFacesAsync();
        Check("Gesichter: Name bleibt, wenn die Datei neu gespeichert wird", turned.PersonText.Contains("Anna") && turned.Faces!.Any(f => f.State == FaceState.Confirmed));
        var stopped = lib.FindFacesAsync();
        lib.StopFaces();
        Check("Gesichter: Anhalten", await stopped is null && !lib.FacesRunning);
        win.Close();
        lib.Dispose();
    }

    static async Task DuplicatePart(string folder)
    {
        string pics = Path.Combine(folder, "Doppelt");
        string Pic(params string[] parts) => Path.Combine([pics, .. parts]);
        for (int i = 0; i < 8; i++) Demo.WriteJpeg(Pic("Urlaub", $"BILD_{i}.jpg"), i, new DateTime(2024, 3, 1 + i));
        Directory.CreateDirectory(Pic("Alt"));
        File.Copy(Pic("Urlaub", "BILD_0.jpg"), Pic("Alt", "FotoStudio-Testbild.jpg"));
        File.Copy(Pic("Urlaub", "BILD_0.jpg"), Pic("Alt", "FotoStudio-Testbild (2).jpg"));
        File.Copy(Pic("Urlaub", "BILD_1.jpg"), Pic("Alt", "FotoStudio-Testbild (3).jpg"));
        // gleiche Größe, anderer Inhalt
        var twin = File.ReadAllBytes(Pic("Urlaub", "BILD_2.jpg")); twin[^40] ^= 1;
        File.WriteAllBytes(Pic("Alt", "Fast.jpg"), twin);
        Images.SaveJpeg(Images.Load(Pic("Urlaub", "BILD_4.jpg"), 500), Pic("Alt", "Klein.jpg"), quality: 70);
        Images.SaveJpeg(Effects.Adjust(Images.Load(Pic("Urlaub", "BILD_4.jpg"), 0), 15, 10, 20), Pic("Alt", "Heller.jpg"));
        File.WriteAllText(Pic("Alt", "kaputt.jpg"), "kein Bild");
        bool linked = CreateHardLink(Pic("Alt", "Verknuepft.jpg"), Pic("Urlaub", "BILD_5.jpg"), IntPtr.Zero);

        var lib = new Library(Path.Combine(folder, "DatenDoppelt"));
        var win = new MainWindow(lib);
        win.Show();
        await lib.StartAsync();
        await lib.AddRootAsync(pics);
        await Until(() => lib.Photos.All(p => p.Indexed));
        Photo P(string name) => lib.Photos.Single(p => p.Name == name);
        var bin = P("FotoStudio-Testbild.jpg");
        var album = lib.Albums[0];
        lib.SetRating([P("BILD_0.jpg")], 4);
        lib.SetRating([P("FotoStudio-Testbild (2).jpg")], 2);
        lib.Assign([bin], lib.Categories[1], true);
        lib.AddToAlbum(album, [P("BILD_7.jpg"), bin, P("BILD_6.jpg")]);

        var w = new DuplicateWindow(lib);
        w.Show();
        await w.SearchAsync(false);
        string Names(DupGroup g) => string.Join(",", g.Items.Select(i => i.Photo.Name).Order());
        Check($"Doppelt: genau zwei Gruppen gleicher Dateien ({string.Join(" | ", w.Groups.Select(Names))})", w.Groups.Count == 2 && w.Groups.All(g => g.Exact)
            && w.Groups.Any(g => Names(g) == "BILD_0.jpg,FotoStudio-Testbild (2).jpg,FotoStudio-Testbild.jpg") && w.Groups.Any(g => Names(g) == "BILD_1.jpg,FotoStudio-Testbild (3).jpg"));
        Check("Doppelt: dieselbe Datei unter zwei Namen zählt nicht als Duplikat", linked && w.Groups.All(g => !Names(g).Contains("BILD_5")));
        Check("Doppelt: Vorschlag behält das Foto mit Sternen und das ohne Kopie-Namen", w.Groups.SelectMany(g => g.Items).Where(i => !i.Selected).Select(i => i.Photo.Name).Order().SequenceEqual(["BILD_0.jpg", "BILD_1.jpg"]));
        var keep = w.Groups.SelectMany(g => g.Items).Single(i => i.Photo.Name == "BILD_0.jpg");
        keep.Selected = true;
        Check("Doppelt: das letzte Foto einer Gruppe lässt sich nicht auswählen", !keep.Selected);

        await w.SearchAsync(true);
        Check($"Ähnlich: verkleinert und aufgehellt gefunden ({string.Join(" | ", w.Groups.Where(g => !g.Exact).Select(Names))})", w.Groups.Any(g => !g.Exact && Names(g) == "BILD_4.jpg,Heller.jpg,Klein.jpg"));
        Check("Ähnlich: dieselbe Datei unter zwei Namen wird nicht gemeldet", w.Groups.All(g => !Names(g).Contains("BILD_5")));
        Check("Ähnlich: nichts davon vorausgewählt", w.Groups.Where(g => !g.Exact).SelectMany(g => g.Items).All(i => !i.Selected));
        await Until(() => w.Groups.SelectMany(g => g.Items).All(i => i.Photo.Thumb is not null), 5);
        await Shot((FrameworkElement)w.Content, Path.Combine(folder, "doppelt.png"));

        // Zwischen Suche und Löschen geändert: darf nicht gelöscht werden
        var changed = File.ReadAllBytes(Pic("Urlaub", "BILD_1.jpg")); changed[^40] ^= 1;
        File.WriteAllBytes(Pic("Urlaub", "BILD_1.jpg"), changed);
        int gone = await w.DeleteAsync(false);
        Check($"Doppelt: nur geprüfte Dateien gelöscht ({w.Info})", gone == 2 && File.Exists(Pic("Alt", "FotoStudio-Testbild (3).jpg")) && File.Exists(Pic("Urlaub", "BILD_0.jpg")) && !File.Exists(bin.FullPath) && bin.Missing);
        var kept = P("BILD_0.jpg");
        Check("Doppelt: Sterne, Kategorie und Albumplatz übernommen", kept.Rating == 4 && kept.Cats?.Contains(lib.Categories[1]) == true && album.Shown.Select(p => p.Name).SequenceEqual(["BILD_7.jpg", "BILD_0.jpg", "BILD_6.jpg"]));
        w.Close();
        win.Close();
        using (var again = new Library(Path.Combine(folder, "DatenDoppelt")))
            Check("Doppelt: Übernahme steht in der Datenbank", again.Photos.Single(p => p.Name == "BILD_0.jpg").Cats?.Count == 1 && again.Albums[0].Shown.Count == 3);

        // Echte Fotos zum Eichen: die Hintergrundbilder von Windows, nur gelesen
        var real = Directory.Exists(@"C:\Windows\Web") ? Directory.GetFiles(@"C:\Windows\Web", "*.jpg", SearchOption.AllDirectories) : [];
        await Task.Run(() =>
        {
            var sig = new List<(string File, Signature Sig)>();
            int tried = 0, hit = 0;
            foreach (var f in real)
            {
                var img = Images.Load(f, 1200);
                if (Duplicates.Describe(Images.Load(f, 64)) is not { } a) continue;
                sig.Add((f, a));
                int bw = img.PixelWidth, bh = img.PixelHeight;
                BitmapSource[] variants =
                [
                    new TransformedBitmap(img, new ScaleTransform(0.1, 0.1)), new TransformedBitmap(Effects.Adjust(img, 20, 15, 30), new ScaleTransform(0.15, 0.15)),
                    new TransformedBitmap(Effects.All.First(x => x.Name == "Schwarzweiß").Apply(img), new ScaleTransform(0.1, 0.1)),
                    new TransformedBitmap(new CroppedBitmap(img, new Int32Rect(bw / 60, bh / 60, bw - bw / 60, bh - bh / 60)), new ScaleTransform(0.1, 0.1)), // leicht verwackelt wie bei Serienbildern
                ];
                foreach (var v in variants) { tried++; if (Duplicates.Describe(v) is { } b && Duplicates.Alike(a, b)) hit++; }
            }
            var pairs = from i in Enumerable.Range(0, sig.Count) from j in Enumerable.Range(i + 1, sig.Count - i - 1) where Duplicates.Alike(sig[i].Sig, sig[j].Sig) select $"{Path.GetFileName(sig[i].File)}~{Path.GetFileName(sig[j].File)}";
            Log.Add($"       Echte Fotos: {sig.Count}, Varianten erkannt {hit}/{tried}, als ähnlich gemeldete Paare: {string.Join(", ", pairs)}");
            Check("Ähnlich: mindestens 90 % der Varianten echter Fotos erkannt", tried == 0 || hit >= tried * 0.9);
        });

        // Geschwindigkeit: 100.000 Merkmale mit 1.000 eingestreuten Paaren; Lesen kleiner Vorschaubilder hochgerechnet
        var rnd = new Random(4);
        var many = new Signature?[100_000];
        for (int i = 0; i < many.Length; i++)
        {
            if (i >= 99_000) { many[i] = many[i - 99_000]; continue; }
            var g = new sbyte[256];
            for (int k = 0; k < 256; k++) g[k] = (sbyte)rnd.Next(-90, 91);
            many[i] = new((ulong)rnd.NextInt64(), (ulong)rnd.NextInt64(), g, MathF.Sqrt(g.Sum(v => (float)v * v)), 1.5f);
        }
        var t = Stopwatch.StartNew();
        var found = await Task.Run(() => Duplicates.Group(many, null, default));
        double group = t.Elapsed.TotalSeconds;
        var thumb = Path.Combine(folder, "klein.jpg");
        Images.SaveJpeg(Images.Load(Pic("Urlaub", "BILD_3.jpg"), 320), thumb, quality: 85);
        t.Restart();
        await Task.Run(() => Parallel.For(0, 1000, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, _ => Duplicates.Describe(Images.Load(thumb, 64))));
        Log.Add($"       100.000 Fotos: Vergleich {group:0.0} s, Merkmale lesen etwa {t.Elapsed.TotalSeconds * 100:0} s");
        Check("100.000 Fotos: Vergleich unter 20 s und alle Paare gefunden", group < 20 && found.Count == 1000);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool CreateHardLink(string link, string existing, IntPtr security);

    static async Task Large(string folder)
    {
        var dir = Path.Combine(folder, "Gross");
        new Library(dir).Dispose();
        const int n = 100_000;
        await Task.Run(() =>
        {
            using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "fotostudio.db")};Pooling=False");
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = $"""
                INSERT INTO Roots VALUES(1, 'Q:\gibt\es\nicht', 0);
                WITH RECURSIVE s(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM s WHERE i < {n})
                INSERT INTO Photos(RootId, Folder, Name, Size, MTime, Date, Width, Height, Rating, Indexed)
                SELECT 1, 'Ordner ' || (i / 200), 'IMG_' || printf('%06d', i) || '.jpg', 4000000 + i, i, {new DateTime(2010, 1, 1).Ticks} + i * 43200000000, 4000, 3000, i % 6, 1 FROM s;
                """;
            q.ExecuteNonQuery();
        });
        var t = Stopwatch.StartNew();
        double Lap() { var s = t.Elapsed.TotalSeconds; t.Restart(); return s; }
        var lib = new Library(dir);
        double load = Lap();
        var win = new MainWindow(lib);
        win.Show();
        var m = win.Manager;
        await win.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        double show = Lap();
        m.ModeTiles.IsChecked = true;
        await win.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        double tiles = Lap();
        m.Tiles.ScrollIntoView(m.Visible[n / 2]);
        await win.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        double jump = Lap();
        bool there = m.Tiles.ItemContainerGenerator.ContainerFromIndex(n / 2) is not null;
        m.Sort.SelectedIndex = 2;
        await win.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        double sort = Lap();
        m.Search.Text = "IMG_0999";
        bool found = await Until(() => m.Visible.Count == 100);
        double search = Lap();
        Log.Add($"       100.000 Fotos: laden {load:0.00} s, Fenster {show:0.00} s, Miniaturen {tiles:0.00} s, Sprung {jump:0.00} s, sortieren {sort:0.00} s, suchen {search:0.00} s, Speicher {Process.GetCurrentProcess().PrivateMemorySize64 >> 20} MB");
        Check("100.000 Fotos: Start unter 6 s", load + show < 6);
        Check("100.000 Fotos: Miniaturen, Sprung, Sortieren je unter 1,5 s", tiles < 1.5 && jump < 1.5 && sort < 1.5 && there);
        Check("100.000 Fotos: Suche unter 1,5 s", found && search < 1.5);
        win.Close();
    }
}
