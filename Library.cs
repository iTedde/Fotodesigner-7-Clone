using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;

namespace FotoStudio;

/// <summary>
/// Fotodatenbank. Alle Einträge liegen im Speicher, Änderungen gehen sofort nach SQLite.
/// Verschwundene Dateien werden nur als fehlend markiert, damit Sterne und Alben beim Wiederauftauchen erhalten sind.
/// Öffentliche Methoden laufen auf dem UI-Thread, Einlesen und Vorschau im Hintergrund.
/// </summary>
public sealed partial class Library : IDisposable
{
    readonly SqliteConnection _db;
    readonly object _dbLock = new();
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly SemaphoreSlim _scanGate = new(1), _indexGate = new(1);
    readonly CancellationTokenSource _stop = new();
    readonly Dictionary<Root, FileSystemWatcher> _watchers = [];
    readonly DispatcherTimer _rescan = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer _drives = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly HashSet<Root> _dirty = [];
    List<Photo> _all = [];

    public string Dir { get; }
    public string DbPath => Path.Combine(Dir, "fotostudio.db");
    public string BackupDir => Path.Combine(Dir, "Sicherungen");
    public List<Root> Roots { get; } = [];
    public List<Category> Categories { get; } = [];
    public List<Album> Albums { get; } = [];
    /// <summary>Alle vorhandenen Fotos; die Liste wird bei Änderungen ersetzt, nie verändert.</summary>
    public List<Photo> Photos { get; private set; } = [];

    /// <summary>Bestand hat sich geändert (immer auf dem UI-Thread).</summary>
    public event Action? Changed;
    public event Action<string>? Progress;

    public Library(string dir)
    {
        Dir = dir;
        Directory.CreateDirectory(dir);
        ThumbLoader.CacheDir = Path.Combine(dir, "Vorschau");
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Pooling = false }.ToString());
        _db.Open();
        if ((string)Scalar("PRAGMA quick_check(1)")! != "ok") throw new InvalidDataException("Die Fotodatenbank ist beschädigt.");
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;");
        Exec("""
            CREATE TABLE IF NOT EXISTS Roots(Id INTEGER PRIMARY KEY, Path TEXT NOT NULL, Serial INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS Photos(Id INTEGER PRIMARY KEY AUTOINCREMENT, RootId INTEGER NOT NULL REFERENCES Roots(Id) ON DELETE CASCADE,
                Folder TEXT NOT NULL, Name TEXT NOT NULL, Size INTEGER NOT NULL, MTime INTEGER NOT NULL, Date INTEGER NOT NULL,
                Width INTEGER NOT NULL DEFAULT 0, Height INTEGER NOT NULL DEFAULT 0, Rating INTEGER NOT NULL DEFAULT 0, Rotation INTEGER NOT NULL DEFAULT 0,
                Camera TEXT NOT NULL DEFAULT '', Indexed INTEGER NOT NULL DEFAULT 0, Missing INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS PhotosRoot ON Photos(RootId);
            CREATE TABLE IF NOT EXISTS Categories(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS PhotoCategories(PhotoId INTEGER NOT NULL REFERENCES Photos(Id) ON DELETE CASCADE,
                CategoryId INTEGER NOT NULL REFERENCES Categories(Id) ON DELETE CASCADE, PRIMARY KEY(PhotoId, CategoryId)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS PcCategory ON PhotoCategories(CategoryId);
            CREATE TABLE IF NOT EXISTS Albums(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS AlbumPhotos(AlbumId INTEGER NOT NULL REFERENCES Albums(Id) ON DELETE CASCADE,
                PhotoId INTEGER NOT NULL REFERENCES Photos(Id) ON DELETE CASCADE, Pos INTEGER NOT NULL, PRIMARY KEY(AlbumId, PhotoId)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ApPhoto ON AlbumPhotos(PhotoId);
            """);
        CreateFaceTables();
        if ((long)Scalar("PRAGMA user_version")! == 0)
        {
            foreach (var c in new[] { "Familie & Freunde", "Urlaub", "Natur", "Tiere", "Feste & Feiern", "Freizeit & Hobby" })
                Exec("INSERT INTO Categories(Name) VALUES($0)", c);
            Exec("INSERT INTO Albums(Name) VALUES('Meine Besten'); PRAGMA user_version=1;");
        }
        LoadAll();
        _rescan.Tick += (_, _) =>
        {
            _rescan.Stop();
            Root[] roots;
            lock (_dirty) { roots = [.. _dirty]; _dirty.Clear(); }
            foreach (var r in roots) _ = ScanAsync(r);
        };
        _drives.Tick += async (_, _) => { _drives.Stop(); await CheckDrivesAsync(true); _drives.Start(); };
    }

    // ---- SQLite ----

    SqliteCommand Command(string sql, object[] args)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + i, args[i]);
        return c;
    }
    int Exec(string sql, params object[] args) { lock (_dbLock) { using var c = Command(sql, args); return c.ExecuteNonQuery(); } }
    object? Scalar(string sql, params object[] args) { lock (_dbLock) { using var c = Command(sql, args); return c.ExecuteScalar(); } }
    long Insert(string sql, params object[] args) => (long)Scalar(sql + " RETURNING Id", args)!;

    bool _inTransaction;
    void Transaction(Action a)
    {
        lock (_dbLock)
        {
            if (_inTransaction) { a(); return; } // Teil einer größeren Änderung
            Exec("BEGIN");
            _inTransaction = true;
            try { a(); Exec("COMMIT"); }
            catch { Exec("ROLLBACK"); throw; }
            finally { _inTransaction = false; }
        }
    }

    void Read(string sql, Action<SqliteDataReader> row)
    {
        lock (_dbLock)
        {
            using var c = Command(sql, []);
            using var r = c.ExecuteReader();
            while (r.Read()) row(r);
        }
    }

    void LoadAll()
    {
        var roots = new Dictionary<long, Root>();
        Read("SELECT Id, Path, Serial FROM Roots ORDER BY Path", r =>
        {
            var x = new Root { Id = r.GetInt64(0), Path = r.GetString(1), Serial = (uint)r.GetInt64(2) };
            roots[x.Id] = x;
            Roots.Add(x);
        });
        var cats = new Dictionary<long, Category>();
        Read("SELECT Id, Name FROM Categories ORDER BY Id", r => { var c = new Category { Id = r.GetInt64(0), Name = r.GetString(1) }; cats[c.Id] = c; Categories.Add(c); });
        var photos = new Dictionary<long, Photo>();
        var folders = new Dictionary<string, string>(); // gleiche Ordnernamen nur einmal im Speicher
        Read("SELECT Id, RootId, Folder, Name, Size, MTime, Date, Width, Height, Rating, Rotation, Camera, Indexed, Missing FROM Photos", r =>
        {
            var f = r.GetString(2);
            if (!folders.TryGetValue(f, out var folder)) folders[f] = folder = f;
            var p = new Photo
            {
                Id = r.GetInt64(0), Root = roots[r.GetInt64(1)], RelFolder = folder, Name = r.GetString(3), Size = r.GetInt64(4), MTime = r.GetInt64(5),
                Date = new DateTime(r.GetInt64(6)), Width = r.GetInt32(7), Height = r.GetInt32(8), Rating = r.GetInt32(9), Rotation = r.GetInt32(10),
                Camera = r.GetString(11), Indexed = r.GetBoolean(12), Missing = r.GetBoolean(13),
            };
            photos[p.Id] = p;
            _all.Add(p);
        });
        Read("SELECT PhotoId, CategoryId FROM PhotoCategories", r => (photos[r.GetInt64(0)].Cats ??= []).Add(cats[r.GetInt64(1)]));
        var albums = new Dictionary<long, Album>();
        Read("SELECT Id, Name FROM Albums ORDER BY Id", r => { var a = new Album { Id = r.GetInt64(0), Name = r.GetString(1) }; albums[a.Id] = a; Albums.Add(a); });
        Read("SELECT AlbumId, PhotoId FROM AlbumPhotos ORDER BY Pos", r => albums[r.GetInt64(0)].All.Add(photos[r.GetInt64(1)]));
        LoadFaces(photos);
        Publish(false);
    }

    void Publish(bool notify = true)
    {
        Photos = _all.Where(p => !p.Missing).ToList();
        foreach (var a in Albums) a.Refresh();
        if (notify) Changed?.Invoke();
    }

    // ---- Start, Laufwerke, Überwachung ----

    public async Task StartAsync()
    {
        await CheckDrivesAsync(false);
        Changed?.Invoke();
        _drives.Start();
        foreach (var r in Roots.Where(r => r.Online).ToList()) await ScanAsync(r);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetVolumeInformation(string root, StringBuilder? name, int nameLen, out uint serial, out uint maxLen, out uint flags, StringBuilder? fs, int fsLen);

    internal static uint SerialOf(string path) =>
        Path.GetPathRoot(path) is { Length: 3 } root && GetVolumeInformation(root, null, 0, out var s, out _, out _, null, 0) ? s : 0;

    /// <summary>Prüft, welche Platten da sind, und findet sie auch unter neuem Laufwerksbuchstaben wieder.</summary>
    async Task CheckDrivesAsync(bool scanReturned)
    {
        var roots = Roots.ToList();
        var states = await Task.Run(() => roots.Select((Root r) =>
        {
            if (r.Serial == 0) return (r, r.Path, Directory.Exists(r.Path));
            if (SerialOf(r.Path) == r.Serial) return (r, r.Path, Directory.Exists(r.Path));
            foreach (var d in Environment.GetLogicalDrives())
            {
                var moved = d + r.Path[3..];
                if (SerialOf(d) == r.Serial && Directory.Exists(moved)) return (r, moved, true);
            }
            return (r, r.Path, false);
        }).ToList());
        if (_stop.IsCancellationRequested) return;
        var returned = new List<Root>();
        bool any = false;
        foreach (var (r, path, online) in states)
        {
            if (path != r.Path) { r.Path = path; Exec("UPDATE Roots SET Path=$0 WHERE Id=$1", path, r.Id); StopWatching(r); any = true; }
            if (online != r.Online)
            {
                r.Online = online;
                any = true;
                if (online) returned.Add(r); else StopWatching(r);
            }
            if (online) Watch(r);
        }
        if (!any) return;
        foreach (var p in _all) p.RaiseState();
        if (!scanReturned) return;
        Changed?.Invoke();
        foreach (var r in returned) _ = ScanAsync(r);
    }

    void Watch(Root r)
    {
        if (_watchers.ContainsKey(r) || !Roots.Contains(r)) return;
        try
        {
            var w = new FileSystemWatcher(r.Path) { IncludeSubdirectories = true, InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            void Hit(string? name)
            {
                if (name is not null && Path.HasExtension(name) && !Images.IsMedia(name)) return;
                lock (_dirty) _dirty.Add(r);
                _ui.BeginInvoke(() => { _rescan.Stop(); _rescan.Start(); });
            }
            w.Created += (_, e) => Hit(e.Name);
            w.Deleted += (_, e) => Hit(e.Name);
            w.Changed += (_, e) => { if (Images.IsMedia(e.Name ?? "")) Hit(e.Name); };
            w.Renamed += (_, _) => Hit(null);
            w.Error += (_, _) => Hit(null);
            w.EnableRaisingEvents = true;
            _watchers[r] = w;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { /* ohne Überwachung bleibt das Einlesen beim Start */ }
    }

    void StopWatching(Root r) { if (_watchers.Remove(r, out var w)) w.Dispose(); }

    // ---- Ordner ----

    static string WithSlash(string p) => p.EndsWith('\\') ? p : p + '\\';
    static bool Inside(string path, string parent) => WithSlash(path).StartsWith(WithSlash(parent), StringComparison.OrdinalIgnoreCase);

    public Root? RootOf(string folder) => Roots.FirstOrDefault(r => Inside(folder, r.Path));

    public async Task<Root> AddRootAsync(string path)
    {
        path = Path.GetFullPath(path);
        if (Path.GetPathRoot(path) != path) path = path.TrimEnd('\\');
        if (RootOf(path) is { } known) { await ScanAsync(known); return known; }

        var root = new Root { Path = path, Serial = SerialOf(path), Online = true };
        // Bereits aufgenommene Unterordner gehen mit Sternen und Alben im neuen Ordner auf.
        var children = Roots.Where(r => Inside(r.Path, path)).ToList();
        await _scanGate.WaitAsync();
        try
        {
            var moved = _all.Where(p => children.Contains(p.Root)).Select(p => (Photo: p, Folder: Photo.RelativeFolder(path, p.Folder))).ToList();
            Transaction(() =>
            {
                root.Id = Insert("INSERT INTO Roots(Path, Serial) VALUES($0,$1)", path, (long)root.Serial);
                foreach (var (p, folder) in moved) Exec("UPDATE Photos SET RootId=$0, Folder=$1 WHERE Id=$2", root.Id, folder, p.Id);
                foreach (var c in children) Exec("DELETE FROM Roots WHERE Id=$0", c.Id);
            });
            foreach (var (p, folder) in moved) { p.Root = root; p.RelFolder = folder; }
            foreach (var c in children) { StopWatching(c); Roots.Remove(c); }
            Roots.Add(root);
        }
        finally { _scanGate.Release(); }
        Watch(root);
        await ScanAsync(root);
        return root;
    }

    /// <summary>Entfernt den Ordner nur aus der Datenbank, die Dateien bleiben.</summary>
    public async Task RemoveRootAsync(Root r)
    {
        await _scanGate.WaitAsync();
        try
        {
            Backup("vor-entfernen");
            StopWatching(r);
            Exec("DELETE FROM Roots WHERE Id=$0", r.Id);
            Roots.Remove(r);
            _all = _all.Where(p => p.Root != r).ToList();
            foreach (var a in Albums) a.All.RemoveAll(p => p.Root == r);
        }
        finally { _scanGate.Release(); }
        Publish();
    }

    // ---- Einlesen ----

    static string Key(string folder, string name) => folder + "\0" + name;

    public static List<FileInfo> Enumerate(string path, bool recursive, List<string>? failed, CancellationToken ct = default, string? also = null)
    {
        var files = new List<FileInfo>();
        var todo = new Stack<string>([path]);
        while (todo.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
                {
                    if (e is FileInfo f) { if (Images.IsMedia(f.Name) || also is not null && f.Extension.Equals(also, StringComparison.OrdinalIgnoreCase)) files.Add(f); }
                    else if (e.Name.Equals(PhotoBackup.FolderName, StringComparison.OrdinalIgnoreCase)) { } // sonst erschiene jedes Foto doppelt
                    // Verknüpfte Ordner auslassen, sonst drohen Endlosschleifen.
                    else if (recursive && !(e.Attributes.HasFlag(FileAttributes.ReparsePoint) && e.LinkTarget is not null)) todo.Push(e.FullName);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed?.Add(dir); }
        }
        return files;
    }

    public async Task ScanAsync(Root root)
    {
        await _scanGate.WaitAsync();
        try
        {
            if (!root.Online || !Roots.Contains(root)) return;
            Progress?.Invoke($"Lese {root.Path} ein …");
            var known = _all.Where(p => p.Root == root).ToList();
            var lost = _all.Where(p => p.Missing).ToList();
            var (added, changed) = await Task.Run(() => Compare(root, known, lost, _stop.Token));
            if (added.Count > 0) _all = [.. _all, .. added];
            if (changed || added.Count > 0) Publish();
            Progress?.Invoke("");
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (_stop.IsCancellationRequested) { } // Programm wird gerade beendet
        catch (Exception e) when (e is IOException or SqliteException) { Progress?.Invoke($"Einlesen fehlgeschlagen: {e.Message}"); }
        finally { _scanGate.Release(); }
        _ = IndexThenFacesAsync();
    }

    async Task IndexThenFacesAsync()
    {
        await IndexAsync();
        if (Settings.Current.Faces && !_stop.IsCancellationRequested && await FindFacesAsync() is { } problem) Progress?.Invoke(problem.Split((char)10)[0]);
    }

    (List<Photo> Added, bool Changed) Compare(Root root, List<Photo> known, List<Photo> lost, CancellationToken ct)
    {
        var failed = new List<string>();
        var files = Enumerate(root.Path, true, failed, ct);
        // Platte während des Einlesens abgezogen: nichts als fehlend markieren.
        if (!Directory.Exists(root.Path) || failed.Contains(root.Path)) return ([], false);

        var byPath = new Dictionary<string, Photo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in known) byPath[Key(p.RelFolder, p.Name)] = p;
        var seen = new HashSet<Photo>();
        var fresh = new List<Photo>();
        var updates = new List<Photo>();
        var folders = new Dictionary<string, string>();
        foreach (var f in files)
        {
            if (!folders.TryGetValue(f.DirectoryName!, out var rel)) folders[f.DirectoryName!] = rel = Photo.RelativeFolder(root.Path, f.DirectoryName!);
            if (!byPath.TryGetValue(Key(rel, f.Name), out var p))
            {
                p = Photo.FromFile(root, f);
                p.RelFolder = rel;
                fresh.Add(p);
                continue;
            }
            seen.Add(p);
            bool edited = p.Size != f.Length || p.MTime != f.LastWriteTimeUtc.Ticks;
            if (!edited && !p.Missing) continue;
            if (edited) { p.Size = f.Length; p.MTime = f.LastWriteTimeUtc.Ticks; p.Indexed = false; p.ResetThumb(); }
            p.Missing = false;
            updates.Add(p);
        }
        foreach (var p in known)
            if (!p.Missing && !seen.Contains(p) && !failed.Any(d => Inside(p.Folder, d))) { p.Missing = true; updates.Add(p); }

        // Verschobene oder umbenannte Dateien behalten ihre Sterne, Kategorien und Alben.
        var orphans = lost.Concat(updates).Where(p => p.Missing).Distinct().ToLookup(p => (p.Size, p.MTime));
        var used = new HashSet<Photo>();
        var added = new List<Photo>();
        foreach (var n in fresh)
        {
            var hits = orphans[(n.Size, n.MTime)].Where(o => !used.Contains(o)).ToList();
            var old = hits.FirstOrDefault(o => o.Name.Equals(n.Name, StringComparison.OrdinalIgnoreCase)) ?? (hits.Count == 1 ? hits[0] : null);
            if (old is null) { added.Add(n); continue; }
            used.Add(old);
            old.Root = root; old.RelFolder = n.RelFolder; old.Name = n.Name; old.Missing = false;
            updates.Add(old);
        }

        Transaction(() =>
        {
            foreach (var p in updates.Distinct())
                Exec("UPDATE Photos SET RootId=$0, Folder=$1, Name=$2, Size=$3, MTime=$4, Indexed=$5, Missing=$6 WHERE Id=$7",
                    p.Root.Id, p.RelFolder, p.Name, p.Size, p.MTime, p.Indexed, p.Missing, p.Id);
            foreach (var p in added)
                p.Id = Insert("INSERT INTO Photos(RootId, Folder, Name, Size, MTime, Date) VALUES($0,$1,$2,$3,$4,$5)",
                    root.Id, p.RelFolder, p.Name, p.Size, p.MTime, p.Date.Ticks);
        });
        return (added, updates.Count > 0);
    }

    /// <summary>Liest Aufnahmedaten und erzeugt Vorschaubilder, damit alles auch ohne angeschlossene Platte sichtbar ist.</summary>
    public async Task IndexAsync()
    {
        if (!await _indexGate.WaitAsync(0)) return; // läuft bereits und sieht neue Fotos selbst
        int done = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var open = Photos.Where(p => !p.Indexed && p.Root.Online).ToList();
                if (open.Count == 0) break;
                int before = done;
                foreach (var batch in open.Chunk(150))
                {
                    if (_stop.IsCancellationRequested) return;
                    var ready = new ConcurrentBag<Photo>();
                    await Task.Run(() =>
                    {
                        Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, p => { if (IndexOne(p)) ready.Add(p); });
                        Transaction(() =>
                        {
                            foreach (var p in ready)
                                Exec("UPDATE Photos SET Date=$0, Width=$1, Height=$2, Camera=$3, Indexed=1 WHERE Id=$4", p.Date.Ticks, p.Width, p.Height, p.Camera, p.Id);
                        });
                    });
                    done += ready.Count;
                    Progress?.Invoke($"Vorschaubilder: noch {Math.Max(0, open.Count - (done - before)):N0}");
                }
                if (done == before) break; // Platte weg oder Dateien gesperrt: nächster Versuch beim nächsten Einlesen
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        finally { _indexGate.Release(); }
        if (done > 0 && !_stop.IsCancellationRequested) { Progress?.Invoke(""); Changed?.Invoke(); }
    }

    static bool IndexOne(Photo p)
    {
        try
        {
            if (!File.Exists(p.FullPath)) return false;
            ThumbLoader.Create(p, out var info);
            if (info is not null)
            {
                p.Width = info.Width; p.Height = info.Height; p.Camera = info.Camera;
                if (info.Taken is { } t) p.Date = t;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // gesperrt oder Platte weg: später erneut
        catch { /* beschädigt oder unbekanntes Format: bleibt mit Dateidatum in der Datenbank */ }
        p.Indexed = true;
        p.ResetThumb();
        return true;
    }

    // ---- Sterne, Drehung, Kategorien, Alben ----

    public void SetRating(IEnumerable<Photo> photos, int stars) => Transaction(() =>
    {
        foreach (var p in photos) { Exec("UPDATE Photos SET Rating=$0 WHERE Id=$1", stars, p.Id); p.Rating = stars; }
    });

    public void Rotate(IEnumerable<Photo> photos, int degrees) => Transaction(() =>
    {
        foreach (var p in photos)
        {
            int r = (p.Rotation + degrees + 360) % 360;
            Exec("UPDATE Photos SET Rotation=$0 WHERE Id=$1", r, p.Id);
            p.Rotation = r;
        }
    });

    public Category AddCategory(string name)
    {
        var c = new Category { Id = Insert("INSERT INTO Categories(Name) VALUES($0)", name), Name = name };
        Categories.Add(c);
        return c;
    }
    public void RenameCategory(Category c, string name) { Exec("UPDATE Categories SET Name=$0 WHERE Id=$1", name, c.Id); c.Name = name; }
    public void DeleteCategory(Category c)
    {
        Exec("DELETE FROM Categories WHERE Id=$0", c.Id);
        Categories.Remove(c);
        foreach (var p in _all) p.Cats?.Remove(c);
    }
    public void Assign(IEnumerable<Photo> photos, Category c, bool on) => Transaction(() =>
    {
        foreach (var p in photos)
        {
            if (on == (p.Cats?.Contains(c) == true)) continue;
            Exec(on ? "INSERT OR IGNORE INTO PhotoCategories VALUES($0,$1)" : "DELETE FROM PhotoCategories WHERE PhotoId=$0 AND CategoryId=$1", p.Id, c.Id);
            if (on) (p.Cats ??= []).Add(c); else p.Cats!.Remove(c);
            p.RaiseState();
        }
    });

    public Album AddAlbum(string name)
    {
        var a = new Album { Id = Insert("INSERT INTO Albums(Name) VALUES($0)", name), Name = name };
        Albums.Add(a);
        return a;
    }
    public void RenameAlbum(Album a, string name) { Exec("UPDATE Albums SET Name=$0 WHERE Id=$1", name, a.Id); a.Name = name; }
    public void DeleteAlbum(Album a) { Exec("DELETE FROM Albums WHERE Id=$0", a.Id); Albums.Remove(a); }

    public int AddToAlbum(Album a, IEnumerable<Photo> photos)
    {
        var have = a.All.ToHashSet();
        var fresh = photos.Where(have.Add).ToList();
        a.All.AddRange(fresh);
        SaveAlbum(a);
        return fresh.Count;
    }
    public void RemoveFromAlbum(Album a, IEnumerable<Photo> photos)
    {
        var gone = photos.ToHashSet();
        a.All.RemoveAll(gone.Contains);
        SaveAlbum(a);
    }
    /// <summary>Verschiebt ein Foto vor ein anderes; null = ans Ende.</summary>
    public void MoveInAlbum(Album a, Photo p, Photo? before)
    {
        if (p == before || !a.All.Remove(p)) return;
        int i = before is null ? -1 : a.All.IndexOf(before);
        a.All.Insert(i < 0 ? a.All.Count : i, p);
        SaveAlbum(a);
    }
    void SaveAlbum(Album a)
    {
        Transaction(() =>
        {
            Exec("DELETE FROM AlbumPhotos WHERE AlbumId=$0", a.Id);
            for (int i = 0; i < a.All.Count; i++) Exec("INSERT INTO AlbumPhotos VALUES($0,$1,$2)", a.Id, a.All[i].Id, i);
        });
        a.Refresh();
    }

    /// <summary>Beim Löschen gleicher Dateien: Sterne, Kategorien, Albumplätze und Drehung gehen auf das behaltene Foto über.</summary>
    public void Inherit(IReadOnlyList<(Photo From, Photo To)> pairs)
    {
        if (pairs.Count == 0) return;
        var albums = new HashSet<Album>();
        Transaction(() =>
        {
            foreach (var (from, to) in pairs)
            {
                if (from.Rating > to.Rating) SetRating([to], from.Rating);
                if (to.Rotation == 0 && from.Rotation != 0) Rotate([to], from.Rotation);
                foreach (var c in from.Cats?.ToList() ?? []) Assign([to], c, true);
                InheritFaces(from, to);
            }
        });
        foreach (var a in Albums)
        {
            var have = a.All.ToHashSet();
            foreach (var (from, to) in pairs)
                if (have.Contains(from) && have.Add(to)) { a.All.Insert(a.All.IndexOf(from), to); albums.Add(a); }
        }
        foreach (var a in albums) SaveAlbum(a);
        Changed?.Invoke();
    }

    // ---- Löschen ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd; public uint wFunc; public string pFrom; public string? pTo; public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string? lpszProgressTitle;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    /// <summary>Verschiebt in den Papierkorb. Laufwerke ohne Papierkorb (Netzwerk, USB-Stick, Speicherkarte) werden abgelehnt.</summary>
    public int Recycle(IReadOnlyList<Photo> photos, IntPtr owner, out string note)
    {
        note = "";
        var ok = photos.Where(p => p.Root.Online && File.Exists(p.FullPath) && HasRecycleBin(p.FullPath)).ToList();
        if (ok.Count < photos.Count) note = $"{photos.Count - ok.Count} Datei(en) nicht gelöscht: Platte nicht verbunden oder ohne Papierkorb.";
        if (ok.Count == 0) return 0;
        const ushort AllowUndo = 0x40, NoConfirm = 0x10, NukeWarning = 0x4000;
        var op = new SHFILEOPSTRUCT { hwnd = owner, wFunc = 3, pFrom = string.Join('\0', ok.Select(p => p.FullPath)) + "\0\0", fFlags = AllowUndo | NoConfirm | NukeWarning };
        SHFileOperation(ref op);
        var gone = ok.Where(p => !File.Exists(p.FullPath)).ToList();
        Transaction(() => { foreach (var p in gone.Where(p => p.Id != 0)) Exec("UPDATE Photos SET Missing=1 WHERE Id=$0", p.Id); });
        foreach (var p in gone) p.Missing = true;
        Publish();
        return gone.Count;
    }

    static bool HasRecycleBin(string path)
    {
        try { return Path.GetPathRoot(path) is { Length: 3 } r && new DriveInfo(r).DriveType == DriveType.Fixed; }
        catch { return false; }
    }

    // ---- Sicherung, Export ----

    public string Backup(string label)
    {
        Directory.CreateDirectory(BackupDir);
        var path = Path.Combine(BackupDir, $"fotostudio_{DateTime.Now:yyyy-MM-dd_HHmmss}_{label}.db");
        BackupTo(path);
        return path;
    }

    public void BackupTo(string path)
    {
        var tmp = path + ".tmp";
        File.Delete(tmp);
        Exec("VACUUM INTO $0", tmp);
        File.Move(tmp, path, true);
    }

    /// <summary>Einmal am Tag beim Start; die letzten zehn bleiben erhalten.</summary>
    public void DailyBackup()
    {
        if (_all.Count == 0) return;
        Directory.CreateDirectory(BackupDir);
        if (Directory.GetFiles(BackupDir, $"fotostudio_{DateTime.Now:yyyy-MM-dd}_*_auto.db").Length > 0) return;
        Backup("auto");
        foreach (var old in Directory.GetFiles(BackupDir, "*_auto.db").OrderDescending().Skip(10)) File.Delete(old);
    }

    /// <summary>Merkt eine Sicherung vor; sie wird beim nächsten Start eingespielt.</summary>
    public void StageRestore(string backup)
    {
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT COUNT(*) FROM Photos, Roots WHERE 0";
            q.ExecuteScalar(); // wirft, wenn es keine Foto-Studio-Datenbank ist
        }
        File.Copy(backup, DbPath + ".restore", true);
    }

    public static void ApplyRestore(string dir)
    {
        string db = Path.Combine(dir, "fotostudio.db"), staged = db + ".restore";
        if (!File.Exists(staged)) return;
        var bak = Path.Combine(dir, "Sicherungen");
        Directory.CreateDirectory(bak);
        var keep = Path.Combine(bak, $"fotostudio_{DateTime.Now:yyyy-MM-dd_HHmmss}_vor-wiederherstellung.db");
        foreach (var ext in new[] { "", "-wal", "-shm" }) if (File.Exists(db + ext)) File.Move(db + ext, keep + ext);
        File.Move(staged, db);
    }

    public void ExportCsv(string path)
    {
        static string Q(string s) => '"' + s.Replace("\"", "\"\"") + '"';
        var albums = Albums.SelectMany(a => a.All.Select(p => (p, a.Name))).ToLookup(x => x.p, x => x.Name);
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        w.WriteLine("Datei;Aufgenommen;Sterne;Kategorien;Alben;Breite;Höhe;Kamera");
        foreach (var p in Photos)
            w.WriteLine(string.Join(';', Q(p.FullPath), p.Date.ToString("yyyy-MM-dd HH:mm:ss"), p.Rating, Q(p.CategoryText), Q(string.Join(", ", albums[p])), p.Width, p.Height, Q(p.Camera)));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _drives.Stop();
        _rescan.Stop();
        foreach (var w in _watchers.Values) w.Dispose();
        lock (_dbLock) _db.Dispose();
    }
}
