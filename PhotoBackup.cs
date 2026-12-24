using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FotoStudio;

/// <summary>
/// Kopiert neue Fotos auf eine andere Festplatte. Dort wird nie etwas gelöscht oder überschrieben:
/// Ein geändertes Foto kommt als weitere Fassung daneben. Die Kopien sind gewöhnliche Dateien und ohne dieses Programm lesbar.
/// </summary>
public static class PhotoBackup
{
    public const string FolderName = "Foto Studio Sicherung";
    const string DrivesFile = "laufwerke.json", Partial = ".kopie";

    public record Item(string Source, string Target, long Size);

    public class Plan
    {
        /// <summary>Ordner dieses Computers in der Sicherung.</summary>
        public required string Dir { get; init; }
        public List<Item> Todo { get; } = [];
        public int Total, CloudOnly;
        public long Bytes;
        public List<string> Unreadable { get; } = []; public List<string> Offline { get; } = []; public List<string> SameDisk { get; } = [];
        internal Dictionary<uint, string> Drives = [];
    }

    public class Result
    {
        public int Copied, Already;
        public List<string> Errors { get; } = [];
        /// <summary>Grund für ein vorzeitiges Ende oder null.</summary>
        public string? Stopped;
        public bool Canceled;
    }

    public static string DirFor(string chosen) =>
        Path.Combine(Path.GetFileName(chosen.TrimEnd('\\')).Equals(FolderName, StringComparison.OrdinalIgnoreCase) ? chosen : Path.Combine(chosen, FolderName), Environment.MachineName);

    // ---- Vergleichen ----

    /// <summary>Stellt fest, was fehlt, und verändert dabei nichts.</summary>
    public static Plan Compare(IReadOnlyList<Root> roots, string dir, Func<Root, bool> sameDisk, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var plan = new Plan { Dir = dir };
        plan.Drives = ReadDrives(dir);
        // Einmal die ganze Sicherung auflisten ist viel schneller als jede Datei einzeln abzufragen.
        var have = new Dictionary<string, (long Size, DateTime Time)>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(dir))
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                ct.ThrowIfCancellationRequested();
                have[f.FullName] = (f.Length, f.LastWriteTimeUtc);
            }
        foreach (var root in roots)
        {
            if (!root.Online) { plan.Offline.Add(root.Path); continue; }
            if (sameDisk(root)) { plan.SameDisk.Add(root.Path); continue; }
            var top = Path.Combine(dir, TopFolder(root, plan.Drives, n => Directory.Exists(Path.Combine(dir, n))));
            foreach (var f in Library.Enumerate(root.Path, true, plan.Unreadable, ct, ".fotoprojekt"))
            {
                ct.ThrowIfCancellationRequested();
                if (((int)f.Attributes & 0x400000) != 0) { plan.CloudOnly++; continue; } // Kopieren würde alles herunterladen
                if (++plan.Total % 500 == 0) progress?.Report(plan.Total);
                var target = Path.Combine(top, Below(f.FullName));
                bool done = false;
                for (int i = 1; !done && have.TryGetValue(Version(target, i), out var h); i++) done = Same(f.Length, f.LastWriteTimeUtc, h.Size, h.Time);
                if (done) continue;
                plan.Todo.Add(new(f.FullName, target, f.Length));
                plan.Bytes += f.Length;
            }
        }
        return plan;
    }

    /// <summary>FAT-Platten runden auf 2 Sekunden und verschieben die Zeit bei Sommerzeit um eine Stunde.</summary>
    static bool Same(long size, DateTime time, long size2, DateTime time2)
    {
        double off = Math.Abs((time - time2).TotalSeconds);
        return size == size2 && (off <= 2 || Math.Abs(off - 3600) <= 2);
    }

    static string Version(string target, int i) => i == 1 ? target
        : Path.Combine(Path.GetDirectoryName(target)!, $"{Path.GetFileNameWithoutExtension(target)} (Fassung {i}){Path.GetExtension(target)}");

    static string Below(string path) => path.StartsWith(@"\\") ? path.TrimStart('\\') : path[3..];

    /// <summary>Merkt sich Platten an ihrer Kennung, damit ein neuer Laufwerksbuchstabe nicht alles noch einmal kopiert.</summary>
    internal static string TopFolder(Root root, Dictionary<uint, string> drives, Func<string, bool> exists)
    {
        if (root.Path.StartsWith(@"\\")) return "Netzwerk";
        string name = $"Laufwerk {char.ToUpperInvariant(root.Path[0])}", free = name;
        if (root.Serial == 0) return name;
        if (drives.TryGetValue(root.Serial, out var known)) return known;
        // Ohne Merkdatei, aber mit vorhandenem Ordner: weiterverwenden. Überschrieben wird ohnehin nichts.
        for (int i = 2; drives.ContainsValue(free) || drives.Count > 0 && exists(free); i++) free = $"{name} {i}";
        return drives[root.Serial] = free;
    }

    static Dictionary<uint, string> ReadDrives(string dir)
    {
        try
        {
            var all = JsonSerializer.Deserialize<Dictionary<uint, string>>(File.ReadAllText(Path.Combine(dir, DrivesFile))) ?? [];
            // Nur schlichte Ordnernamen gelten, damit eine beschädigte Datei nie woandershin führt.
            return all.Where(d => d.Value is { Length: > 0 and < 40 } v && v.StartsWith("Laufwerk ") && v.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !v.Contains("..")).ToDictionary();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    // ---- Kopieren ----

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

    /// <summary>Kopiert alles Fehlende. saveDatabase schreibt Sterne, Kategorien und Alben an den angegebenen Ort.</summary>
    public static Result Run(Plan plan, Action<string> saveDatabase, IProgress<(int Files, long Bytes)>? progress = null, CancellationToken ct = default)
    {
        var result = new Result();
        Directory.CreateDirectory(plan.Dir);
        File.WriteAllText(Path.Combine(plan.Dir, DrivesFile), JsonSerializer.Serialize(plan.Drives));
        var readme = Path.Combine(plan.Dir, "So geht das Zurückholen.txt");
        if (!File.Exists(readme)) File.WriteAllText(readme, """
            Hier liegen Kopien deiner Fotos und Videos aus Foto Studio.

            Es sind ganz normale Dateien. Zum Zurückholen die Ordner öffnen und die
            gewünschten Fotos in den Ordner „Bilder“ auf dem Computer kopieren.
            „Laufwerk C“ steht für die Festplatte C des Computers, darunter liegen die
            Ordner genau wie dort.

            „(Fassung 2)“ im Namen: Das Foto wurde nach der ersten Sicherung geändert.
            Beide Fassungen sind da, die höchste Nummer ist die neueste.

            Sterne, Kategorien und Alben liegen im Ordner „Sterne und Alben“. Sie lassen
            sich in Foto Studio zurückholen: „Mehr Funktionen“, dann im Menü „Datenbank“
            auf „Datenbank wiederherstellen“.
            """.ReplaceLineEndings());

        long bytes = 0;
        for (int i = 0; i < plan.Todo.Count; i++)
        {
            var item = plan.Todo[i];
            SetThreadExecutionState(1); // Der Computer soll dabei nicht einschlafen
            try
            {
                ct.ThrowIfCancellationRequested();
                long before = bytes;
                if (CopyOne(item, n => progress?.Report((i, before + n)), ct)) result.Copied++; else result.Already++;
            }
            catch (OperationCanceledException) { result.Canceled = true; return result; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                int code = e.HResult & 0xFFFF;
                if (!Directory.Exists(plan.Dir)) { result.Stopped = "Die Festplatte ist nicht mehr erreichbar. Bitte wieder anschließen und noch einmal sichern, es geht dann dort weiter."; return result; }
                if (code is 0x70 or 0x27) { result.Stopped = "Die Festplatte ist voll."; return result; }
                result.Errors.Add($"{item.Source}: {(code == 0xDF ? "zu groß für das Format dieser Festplatte (FAT32, höchstens 4 GB je Datei)" : e.Message)}");
            }
            bytes += item.Size;
            progress?.Report((i + 1, bytes));
        }
        try
        {
            var folder = Path.Combine(plan.Dir, "Sterne und Alben");
            Directory.CreateDirectory(folder);
            saveDatabase(Images.FreeName(folder, $"fotostudio_{DateTime.Now:yyyy-MM-dd_HHmmss}.db"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { result.Errors.Add($"Sterne und Alben: {e.Message}"); }
        return result;
    }

    /// <summary>false = genau dieser Inhalt war schon da.</summary>
    static bool CopyOne(Item item, Action<long> progress, CancellationToken ct)
    {
        var info = new FileInfo(item.Source);
        string target = item.Target;
        for (int i = 2; File.Exists(target); i++)
        {
            if (Dialogs.SameContent(item.Source, target))
            {
                File.SetLastWriteTimeUtc(target, info.LastWriteTimeUtc); // sonst würde jedes Mal neu verglichen
                return false;
            }
            target = Version(item.Target, i);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = target + Partial;
        try
        {
            using (var from = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var to = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                for (int n; (n = from.Read(buffer)) > 0; progress(done += n)) { ct.ThrowIfCancellationRequested(); to.Write(buffer, 0, n); }
                to.Flush(true); // wirklich auf der Platte, bevor sie jemand abzieht
            }
            if (!Dialogs.SameContent(item.Source, tmp)) throw new IOException("Die Kopie stimmt nicht mit dem Original überein.");
            File.SetLastWriteTimeUtc(tmp, info.LastWriteTimeUtc);
            File.Move(tmp, target);
            return true;
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Platte weg; wird beim nächsten Mal ersetzt
            throw;
        }
    }

    // ---- Laufwerke ----

    public record Drive(string Path, string Text);

    /// <summary>Andere Festplatten und Sticks, keine Speicherkarten und keine zweite Partition der Windows-Platte.</summary>
    public static List<Drive> FindDrives()
    {
        var found = new List<Drive>();
        int system = DiskOf(Environment.SystemDirectory);
        foreach (var d in DriveInfo.GetDrives())
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable) || !d.IsReady || SameDisk(d.Name, Environment.SystemDirectory)) continue;
                if (Directory.Exists(Path.Combine(d.Name, "DCIM")) && !Directory.Exists(Path.Combine(d.Name, FolderName))) continue; // Kamerakarte
                found.Add(new(d.Name, $"{(d.VolumeLabel == "" ? "Festplatte" : d.VolumeLabel)} ({d.Name[..2]}), {SizeText(d.AvailableFreeSpace)} frei"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // gerade abgezogen
        return [.. found.OrderByDescending(d => Directory.Exists(Path.Combine(d.Path, FolderName)))]; // die bekannte Sicherungsplatte zuerst
    }

    public static bool SameDisk(string a, string b)
    {
        if (string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase)) return true;
        int x = DiskOf(a);
        return x >= 0 && x == DiskOf(b);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr input, int inputSize, [Out] int[] output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>Nummer der Festplatte, auf der ein Pfad liegt; -1, wenn unbekannt oder im Netzwerk.</summary>
    internal static int DiskOf(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: 3 } root) return -1;
        using var h = CreateFile($@"\\.\{root[..2]}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        var data = new int[3]; // Art, Nummer, Partition
        return !h.IsInvalid && DeviceIoControl(h, 0x2D1080, IntPtr.Zero, 0, data, 12, out _, IntPtr.Zero) ? data[1] : -1;
    }

    public static string SizeText(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{Math.Max(bytes > 0 ? 1 : 0, bytes >> 20):N0} MB";
}

/// <summary>Festplatte wählen, sehen was fehlt, sichern.</summary>
public class BackupWindow : Window
{
    readonly Library _lib;
    readonly ComboBox _drives = new() { Padding = new(8, 6, 8, 6), Margin = new(0, 4, 0, 0) };
    readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 14, 0, 0), LineHeight = 21 };
    readonly TextBlock _last = new() { Margin = new(0, 8, 0, 16), FontWeight = FontWeights.SemiBold };
    readonly ProgressBar _bar = new() { Height = 16, Margin = new(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly Button _go = new() { Content = "Jetzt sichern", IsDefault = true, IsEnabled = false, Padding = new(20, 6, 20, 6) };
    readonly Button _show = new() { Content = "Sicherung ansehen", Padding = new(14, 6, 14, 6), Margin = new(6, 0, 0, 0), Visibility = Visibility.Collapsed };
    readonly Button _close = new() { Content = "Schließen", Padding = new(14, 6, 14, 6), Margin = new(6, 0, 0, 0) };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    CancellationTokenSource _stop = new();
    PhotoBackup.Plan? _plan;
    (string Path, bool Drive) _target;
    bool _busy, _searching, _closing;

    record Target(string Text, string? Path, bool Drive) { public override string ToString() => Text; }

    public string Info => _info.Text;
    public bool Ready => _plan is not null && !_busy;
    public PhotoBackup.Result? Result { get; private set; }
    /// <summary>Freier Platz am Ziel; im Selbsttest austauschbar.</summary>
    internal Func<string, long> Free = p => p.StartsWith(@"\\") ? long.MaxValue : new DriveInfo(Path.GetPathRoot(p)!).AvailableFreeSpace;

    internal Func<string, string, bool> SameDisk = PhotoBackup.SameDisk;

    void ShowLast() => _last.Text = Settings.Current.LastBackup is { } d ? $"Letzte vollständige Sicherung: {d:d. MMMM yyyy}" : "Bisher gibt es noch keine vollständige Sicherung.";

    public BackupWindow(Library lib)
    {
        _lib = lib;
        Title = "Fotos sichern";
        Width = 620; Height = 480; FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        System.Windows.Automation.AutomationProperties.SetName(_drives, "Festplatte");
        ShowLast();
        var body = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Kopiert alle neuen Fotos und Videos auf eine USB-Festplatte oder einen großen USB-Stick. Dort wird nie etwas gelöscht oder überschrieben.", TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
                _last,
                new TextBlock { Text = "Auf welche Festplatte?" }, _drives, _info, _bar,
            },
        };
        var buttons = Dialogs.Buttons(_go, _show, _close);
        buttons.Margin = new(0, 12, 0, 0);
        DockPanel.SetDock(buttons, Dock.Bottom);
        Content = new DockPanel { Margin = new(18), Children = { buttons, new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };

        _drives.SelectionChanged += async (_, _) => await Picked();
        _go.Click += async (_, _) => await RunAsync();
        _show.Click += (_, _) => { if (_plan is { } p && Directory.Exists(p.Dir)) Process.Start("explorer.exe", $"\"{p.Dir}\""); };
        _close.Click += (_, _) => Close();
        _timer.Tick += async (_, _) => await FindDrivesAsync();
        Loaded += async (_, _) => { _timer.Start(); await FindDrivesAsync(); };
        Closing += (_, e) =>
        {
            _stop.Cancel();
            if (_busy) { e.Cancel = _closing = true; _info.Text = "Wird angehalten …"; }
            else _timer.Stop();
        };
    }

    /// <summary>Läuft alle zwei Sekunden, damit eine gerade angeschlossene Festplatte von allein erscheint.</summary>
    async Task FindDrivesAsync()
    {
        if (_searching || _busy) return;
        _searching = true;
        var found = await Task.Run(PhotoBackup.FindDrives);
        _searching = false;
        if (_busy || !IsVisible) return;
        var old = _drives.Items.Cast<Target>().Where(t => t.Drive).Select(t => t.Path);
        if (_drives.Items.Count > 0 && old.SequenceEqual(found.Select(f => f.Path))) return;
        var chosen = _drives.SelectedItem as Target;
        var others = _drives.Items.Cast<Target>().Where(t => !t.Drive && t.Path is not null).ToList();
        _drives.Items.Clear();
        foreach (var f in found) _drives.Items.Add(new Target(f.Text, f.Path, true));
        foreach (var o in others) _drives.Items.Add(o);
        if (Settings.Current.Advanced) _drives.Items.Add(new Target("Anderer Ordner…", null, false));
        var pick = _drives.Items.Cast<Target>().FirstOrDefault(t => t.Path is not null && t.Path == chosen?.Path) ?? _drives.Items.Cast<Target>().FirstOrDefault(t => t.Drive);
        if (pick is not null) _drives.SelectedItem = pick;
        else NoDrive();
    }

    void NoDrive()
    {
        _plan = null;
        _go.IsEnabled = false;
        _show.Visibility = Visibility.Collapsed;
        _info.Text = "Bitte jetzt eine USB-Festplatte anschließen. Sie erscheint hier nach wenigen Sekunden von allein.";
    }

    async Task Picked()
    {
        if (_drives.SelectedItem is not Target t) return;
        if (t.Path is null)
        {
            var d = new OpenFolderDialog { Title = "Ordner für die Sicherung wählen" };
            if (d.ShowDialog(this) != true) { _drives.SelectedIndex = -1; NoDrive(); return; }
            _drives.Items.Insert(0, new Target(d.FolderName, d.FolderName, false));
            _drives.SelectedIndex = 0;
            return;
        }
        await CompareAsync(t.Path, t.Drive);
    }

    /// <summary>Stellt fest, was auf dem Ziel noch fehlt.</summary>
    public async Task CompareAsync(string path, bool drive)
    {
        _stop.Cancel();
        var stop = _stop = new();
        _target = (path, drive);
        _plan = null;
        Result = null;
        _go.IsEnabled = false;
        _show.Visibility = Visibility.Collapsed;
        _info.Text = "Vergleiche …";
        var roots = _lib.Roots.ToList();
        var progress = new Progress<int>(n => { if (stop == _stop && _plan is null && !stop.IsCancellationRequested) _info.Text = $"Vergleiche … {n:N0} Fotos und Videos"; });
        try
        {
            var (plan, free) = await Task.Run(() => (PhotoBackup.Compare(roots, PhotoBackup.DirFor(path), r => drive && SameDisk(r.Path, path), progress, stop.Token), Free(path)), stop.Token);
            if (stop.IsCancellationRequested) return;
            _plan = plan;
            _show.Visibility = Directory.Exists(plan.Dir) ? Visibility.Visible : Visibility.Collapsed;
            bool fits = plan.Bytes + (200 << 20) < free;
            _go.IsEnabled = plan.Total > 0 && fits;
            _info.Text = (plan.Total == 0 ? "Es gibt noch keine Fotos zum Sichern."
                : plan.Todo.Count == 0 ? $"Alle {plan.Total:N0} Fotos und Videos sind hier schon gesichert."
                : !fits ? $"Auf dieser Festplatte ist nicht genug Platz: Gebraucht werden {PhotoBackup.SizeText(plan.Bytes)}, frei sind {PhotoBackup.SizeText(free)}. Bitte eine größere anschließen."
                : $"Noch nicht gesichert: {plan.Todo.Count:N0} von {plan.Total:N0} Fotos und Videos ({PhotoBackup.SizeText(plan.Bytes)}).")
                + Notes(plan) + (NextToPhotos ? "\n\nAchtung: Dieser Ordner liegt auf derselben Festplatte wie deine Fotos. Geht sie kaputt, ist auch die Sicherung weg." : "");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (stop == _stop) _info.Text = $"Diese Festplatte lässt sich nicht lesen: {e.Message}";
        }
    }

    /// <summary>Selbst gewählter Ordner auf derselben Platte wie die Fotos: hilft nicht, wenn sie kaputtgeht.</summary>
    bool NextToPhotos => !_target.Drive && _lib.Roots.Any(r => SameDisk(r.Path, _target.Path));

    static string Notes(PhotoBackup.Plan p)
    {
        var notes = new List<string>();
        if (p.Offline.Count > 0) notes.Add($"Nicht verbunden und deshalb nicht dabei: {string.Join(", ", p.Offline)}");
        if (p.SameDisk.Count > 0) notes.Add($"Liegt selbst auf dieser Festplatte und wird hier nicht gesichert: {string.Join(", ", p.SameDisk)}");
        if (p.CloudOnly > 0) notes.Add($"{p.CloudOnly:N0} Fotos liegen nur in der Cloud (OneDrive) und sind nicht dabei.");
        if (p.Unreadable.Count > 0) notes.Add($"Nicht lesbare Ordner: {string.Join(", ", p.Unreadable.Take(3))}{(p.Unreadable.Count > 3 ? " …" : "")}");
        return string.Concat(notes.Select(n => "\n\n" + n));
    }

    public async Task RunAsync()
    {
        if (!Ready || !_go.IsEnabled) return;
        if (Result is not null) await CompareAsync(_target.Path, _target.Drive); // zweiter Anlauf: neu feststellen, was noch fehlt
        if (!Ready || !_go.IsEnabled || _plan is not { } plan) return;
        _busy = true;
        _stop = new();
        _go.IsEnabled = _drives.IsEnabled = false;
        _show.Visibility = Visibility.Collapsed;
        _close.Content = "Anhalten";
        _bar.Maximum = Math.Max(1, plan.Bytes);
        _bar.Value = 0;
        _bar.Visibility = Visibility.Visible;
        _info.Text = "Sichere …";
        var clock = Stopwatch.StartNew();
        long shown = -1000;
        var progress = new Progress<(int Files, long Bytes)>(p =>
        {
            if (!_busy || _closing || clock.ElapsedMilliseconds - shown < 150) return;
            shown = clock.ElapsedMilliseconds;
            _bar.Value = p.Bytes;
            // Erst nach einer Weile schätzen, vorher schwankt es zu stark.
            double left = p.Bytes > 0 && clock.Elapsed.TotalSeconds > 10 ? clock.Elapsed.TotalMinutes * (plan.Bytes - p.Bytes) / p.Bytes : 0;
            _info.Text = $"Sichere {Math.Min(p.Files + 1, plan.Todo.Count):N0} von {plan.Todo.Count:N0} …{(left >= 1 ? $" noch etwa {left:0} Minuten" : "")}\n\nBitte die Festplatte nicht abziehen.";
        });
        string text;
        try
        {
            var r = Result = await Task.Run(() => PhotoBackup.Run(plan, _lib.BackupTo, progress, _stop.Token));
            if (r.Canceled) text = $"Angehalten. Neu gesichert: {r.Copied:N0}. Beim nächsten Mal geht es dort weiter.";
            else if (r.Stopped is not null) text = $"{r.Stopped}\n\nVorher noch gesichert: {r.Copied:N0}.";
            else if (r.Errors.Count > 0) text = $"Neu gesichert: {r.Copied:N0}. Nicht geklappt: {r.Errors.Count:N0}\n{string.Join("\n", r.Errors.Take(5))}{(r.Errors.Count > 5 ? "\n…" : "")}";
            else
            {
                text = $"Fertig! {(plan.Todo.Count == 0 ? "Es gab nichts Neues." : $"Neu gesichert: {r.Copied:N0}. Damit sind alle {plan.Total:N0} Fotos und Videos gesichert.")}{(_target.Drive ? " Du kannst die Festplatte jetzt abziehen und an einem sicheren Ort aufheben." : "")}";
                if (!NextToPhotos) { Settings.Current.RemindBackup = DateTime.Now.AddMonths(1); Settings.Save(); }
                if (plan.Offline.Count == 0 && plan.SameDisk.Count == 0 && plan.CloudOnly == 0 && plan.Unreadable.Count == 0 && !NextToPhotos) { Settings.Current.LastBackup = DateTime.Now; Settings.Save(); ShowLast(); }
            }
            text += Notes(plan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text = $"Auf diese Festplatte lässt sich nichts schreiben: {e.Message}"; }
        finally
        {
            _busy = false;
            _drives.IsEnabled = true;
            _bar.Visibility = Visibility.Collapsed;
            _close.Content = "Schließen";
            _show.Visibility = Directory.Exists(plan.Dir) ? Visibility.Visible : Visibility.Collapsed;
        }
        _plan = plan;
        _go.IsEnabled = Result is { } done && (done.Canceled || done.Stopped is not null || done.Errors.Count > 0);
        _info.Text = text;
        if (_closing) { _closing = false; if (Result is not { Canceled: true }) Close(); } // nach „Anhalten“ das Ergebnis noch zeigen
    }
}
