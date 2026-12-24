using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;

namespace FotoStudio;

public class Person
{
    public long Id;
    public string Name { get; set; } = "";
}

public enum FaceState { Unknown, Confirmed, Automatic, Ignored }

/// <summary>Ein Gesicht auf einem Foto. Box in Anteilen des angezeigten (gedrehten) Fotos.</summary>
public class Face : INotifyPropertyChanged
{
    public long Id;
    public Photo Photo = null!;
    public Rect Box;
    public double Pixels;
    public sbyte[] Code = [];
    public Person? Person;
    public FaceState State;
    /// <summary>Personen, von denen gesagt wurde: Das ist sie nicht.</summary>
    public HashSet<long>? Not;

    BitmapSource? _image;
    bool _asked;
    internal Func<Face, BitmapSource?>? Loader;
    /// <summary>Kleiner Ausschnitt; wird beim ersten Zugriff im Hintergrund geladen.</summary>
    public BitmapSource? Image { get { if (!_asked && Loader is not null) { _asked = true; _ = LoadAsync(); } return _image; } }
    async Task LoadAsync()
    {
        try { _image = await Task.Run(() => Loader!(this)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException) { return; }
        PropertyChanged?.Invoke(this, new(nameof(Image)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Gesichter und Personen. Alles bleibt in der Datenbank auf diesem PC.</summary>
public sealed partial class Library
{
    // Ähnlichkeit, ab der zwei Gesichter ohne Rückfrage als dieselbe Person gelten. In einer Probe mit 40 Personen: 0,02 % Verwechslungen.
    const float Sure = 0.55f, Maybe = 0.42f, Lead = 0.04f;
    const double GroupPixels = 45;
    const float One = 160000; // Pack bringt jedes Gesicht auf die Länge 400

    readonly SemaphoreSlim _faceGate = new(1), _assignGate = new(1);
    CancellationTokenSource? _faceStop;

    public List<Person> Persons { get; } = [];
    public bool FacesRunning => _faceStop is not null;
    string FaceDir => Path.Combine(Dir, "Gesichter");

    /// <summary>Personen, Namen oder Suche haben sich geändert (UI-Thread).</summary>
    public event Action? FacesChanged;

    void CreateFaceTables() => Exec("""
        CREATE TABLE IF NOT EXISTS Persons(Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS Faces(Id INTEGER PRIMARY KEY AUTOINCREMENT, PhotoId INTEGER NOT NULL REFERENCES Photos(Id) ON DELETE CASCADE,
            X REAL NOT NULL, Y REAL NOT NULL, W REAL NOT NULL, H REAL NOT NULL, Pixels REAL NOT NULL, Code BLOB NOT NULL,
            PersonId INTEGER REFERENCES Persons(Id) ON DELETE SET NULL, State INTEGER NOT NULL DEFAULT 0, Nope TEXT NOT NULL DEFAULT '');
        CREATE INDEX IF NOT EXISTS FacesPhoto ON Faces(PhotoId);
        CREATE INDEX IF NOT EXISTS FacesPerson ON Faces(PersonId);
        CREATE TABLE IF NOT EXISTS FaceScans(PhotoId INTEGER PRIMARY KEY REFERENCES Photos(Id) ON DELETE CASCADE, Stamp TEXT NOT NULL);
        """);

    void LoadFaces(Dictionary<long, Photo> photos)
    {
        var people = new Dictionary<long, Person>();
        Read("SELECT Id, Name FROM Persons ORDER BY Name", r => { var p = new Person { Id = r.GetInt64(0), Name = r.GetString(1) }; people[p.Id] = p; Persons.Add(p); });
        Read("SELECT Id, PhotoId, X, Y, W, H, Pixels, Code, PersonId, State, Nope FROM Faces", r =>
        {
            var nope = r.GetString(10);
            var f = new Face
            {
                Id = r.GetInt64(0), Photo = photos[r.GetInt64(1)], Box = new(r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5)), Pixels = r.GetDouble(6),
                Code = MemoryMarshal.Cast<byte, sbyte>((byte[])r[7]).ToArray(), Person = r.IsDBNull(8) ? null : people[r.GetInt64(8)], State = (FaceState)r.GetInt32(9),
                Not = nope == "" ? null : nope.Split(',').Select(long.Parse).ToHashSet(), Loader = FaceImage,
            };
            (f.Photo.Faces ??= []).Add(f);
        });
        Read("SELECT PhotoId, Stamp FROM FaceScans", r => photos[r.GetInt64(0)].FaceStamp = r.GetString(1));
    }

    static string StampOf(Photo p) => $"{p.Size:x}-{p.MTime:x}-{p.Rotation}";
    public bool FacesPending(Photo p) => !p.IsVideo && p.Indexed && p.Root.Online && p.FaceStamp != StampOf(p);

    public IEnumerable<Face> Faces => Photos.Where(p => p.Faces is not null).SelectMany(p => p.Faces!);
    public IEnumerable<Photo> PhotosOf(Person who) => Photos.Where(p => p.Faces?.Any(f => f.Person == who) == true);

    // ---- Suchen ----

    public void StopFaces() => _faceStop?.Cancel();

    /// <summary>Durchsucht alle neuen oder geänderten Fotos. Liefert eine Fehlermeldung oder null.</summary>
    public async Task<string?> FindFacesAsync()
    {
        if (!await _faceGate.WaitAsync(0)) return null;
        var stop = _faceStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        FaceEngine? engine = null;
        bool any = false;
        try
        {
            var open = Photos.Where(FacesPending).ToList();
            if (open.Count == 0) return null;
            FacesChanged?.Invoke();
            Progress?.Invoke("Gesichtserkennung startet …");
            engine = await Task.Run(() => new FaceEngine());
            int done = 0;
            var tried = open.ToHashSet();
            for (; open.Count > 0 && !stop.IsCancellationRequested; open = Photos.Where(p => FacesPending(p) && tried.Add(p)).ToList(), done = 0) // währenddessen dazugekommene
            foreach (var batch in open.Chunk(48))
            {
                if (stop.IsCancellationRequested) break;
                var ready = new ConcurrentBag<(Photo Photo, string Stamp, List<(FoundFace Found, BitmapSource? Crop)> Faces)>();
                var stored = new List<(Photo Photo, string Stamp, List<Face> Faces)>();
                await Task.Run(() =>
                {
                    Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, p =>
                    {
                        if (stop.IsCancellationRequested) return;
                        var stamp = StampOf(p);
                        if (FindOne(engine, p) is { } faces) ready.Add((p, stamp, faces));
                    });
                    Transaction(() => { foreach (var (p, stamp, faces) in ready) if (Store(p, stamp, faces) is { } list) stored.Add((p, stamp, list)); });
                });
                foreach (var (p, stamp, faces) in stored) { p.FaceStamp = stamp; p.Faces = faces.Count == 0 ? null : faces; }
                any |= stored.Count > 0;
                done += batch.Length;
                if (!stop.IsCancellationRequested) Progress?.Invoke($"Suche Gesichter: noch {open.Count - done:N0} Fotos");
            }
            return null;
        }
        catch (Exception) when (_stop.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException or BadImageFormatException or FileNotFoundException or DirectoryNotFoundException or EntryPointNotFoundException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
        {
            return "Die Gesichtserkennung lässt sich nicht starten. Wahrscheinlich fehlen Dateien im Programmordner: Bitte den ganzen Ordner kopieren, nicht nur die EXE.\n\n" + e.GetBaseException().Message;
        }
        catch (Exception e) when (e is IOException or SqliteException or UnauthorizedAccessException) { return "Die Suche nach Gesichtern wurde unterbrochen: " + e.Message; }
        finally
        {
            engine?.Dispose();
            _faceStop = null;
            _faceGate.Release();
            if (!_stop.IsCancellationRequested)
            {
                Progress?.Invoke("");
                if (any) await AssignFacesAsync(); else FacesChanged?.Invoke();
            }
        }
    }

    static List<(FoundFace, BitmapSource?)>? FindOne(FaceEngine engine, Photo p)
    {
        try
        {
            if (!File.Exists(p.FullPath) || Images.IsCloudOnly(p.FullPath)) return null;
            var img = Images.Load(p.FullPath, FaceEngine.LoadPx, p.Rotation);
            return engine.Find(img).Select(f => (f, (BitmapSource?)Crop(img, f.Box))).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // gesperrt oder Platte weg: später erneut
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or OverflowException or System.Runtime.InteropServices.COMException) { return []; } // kein lesbares Bild
    }

    static BitmapSource Crop(BitmapSource img, Rect box)
    {
        int w = img.PixelWidth, h = img.PixelHeight;
        double side = Math.Min(Math.Min(w, h), Math.Max(box.Width * w, box.Height * h) * 1.35);
        int s = Math.Max(1, (int)side), x = Math.Clamp((int)((box.X + box.Width / 2) * w - side / 2), 0, w - s), y = Math.Clamp((int)((box.Y + box.Height / 2) * h - side / 2), 0, h - s);
        double k = Math.Min(1, 160.0 / s);
        var b = new CachedBitmap(new TransformedBitmap(new CroppedBitmap(img, new Int32Rect(x, y, s, s)), new System.Windows.Media.ScaleTransform(k, k)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        b.Freeze();
        return b;
    }

    string FacePath(long id) => Path.Combine(FaceDir, (id % 256).ToString("x2"), id + ".jpg");

    void SaveCrop(long id, BitmapSource crop)
    {
        try
        {
            var path = FacePath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) Images.SaveJpeg(crop, path, quality: 85);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // wird bei Bedarf aus dem Foto neu erzeugt
    }

    BitmapSource? FaceImage(Face f)
    {
        if (File.Exists(FacePath(f.Id))) return Images.Load(FacePath(f.Id), 0);
        if (!f.Photo.Root.Online || !File.Exists(f.Photo.FullPath)) return null;
        var b = Crop(Images.Load(f.Photo.FullPath, FaceEngine.LoadPx, f.Photo.Rotation), f.Box);
        SaveCrop(f.Id, b);
        return b;
    }

    /// <summary>null, wenn das Foto inzwischen nicht mehr in der Datenbank ist.</summary>
    List<Face>? Store(Photo p, string stamp, List<(FoundFace Found, BitmapSource? Crop)> found)
    {
        if (Scalar("SELECT 1 FROM Photos WHERE Id=$0", p.Id) is null) return null;
        var old = p.Faces ?? [];
        var faces = found.Select(x => new Face { Photo = p, Box = x.Found.Box, Pixels = x.Found.Pixels, Code = x.Found.Code, Loader = FaceImage }).ToList();
        // Wurde das Foto gedreht oder neu gespeichert, behalten dieselben Gesichter ihre Namen.
        foreach (var o in old.Where(o => o.State != FaceState.Unknown || o.Not is not null))
            if (faces.Where(f => f.State == FaceState.Unknown).MaxBy(f => FaceEngine.Dot(f.Code, o.Code)) is { } same && FaceEngine.Dot(same.Code, o.Code) > 0.6f * One)
                (same.Person, same.State, same.Not) = (o.Person, o.State, o.Not);
        Exec("DELETE FROM Faces WHERE PhotoId=$0", p.Id);
        for (int i = 0; i < faces.Count; i++)
        {
            var f = faces[i];
            f.Id = Insert("INSERT INTO Faces(PhotoId, X, Y, W, H, Pixels, Code, PersonId, State, Nope) VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9)",
                p.Id, f.Box.X, f.Box.Y, f.Box.Width, f.Box.Height, f.Pixels, Blob(f.Code), (object?)f.Person?.Id ?? DBNull.Value, (int)f.State, NopeText(f));
            if (found[i].Crop is { } crop) SaveCrop(f.Id, crop);
        }
        foreach (var o in old) try { File.Delete(FacePath(o.Id)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Exec("INSERT OR REPLACE INTO FaceScans VALUES($0,$1)", p.Id, stamp);
        return faces;
    }

    static byte[] Blob(sbyte[] code) => MemoryMarshal.AsBytes<sbyte>(code).ToArray();

    static string NopeText(Face f) => f.Not is null ? "" : string.Join(',', f.Not);

    void Set(Face f, Person? who, FaceState state)
    {
        Exec("UPDATE Faces SET PersonId=$0, State=$1, Nope=$2 WHERE Id=$3", (object?)who?.Id ?? DBNull.Value, (int)state, NopeText(f), f.Id);
        (f.Person, f.State) = (who, state);
    }

    // ---- Zuordnen ----

    /// <summary>Bis zu 60 bestätigte Gesichter je Person als Vergleich.</summary>
    List<(Person Who, sbyte[][] Codes)> Examples() => _all.Where(p => p.Faces is not null).SelectMany(p => p.Faces!)
        .Where(f => f is { State: FaceState.Confirmed, Person: not null }).GroupBy(f => f.Person!)
        .Select(g => { var l = g.ToList(); return (g.Key, Enumerable.Range(0, Math.Min(60, l.Count)).Select(i => l[(int)((long)i * l.Count / Math.Min(60, l.Count))].Code).ToArray()); }).ToList();

    static float Score(sbyte[] code, sbyte[][] codes)
    {
        // Mittel der drei ähnlichsten: ein einzelner Ausreißer genügt nicht.
        int a = int.MinValue, b = int.MinValue, c = int.MinValue;
        foreach (var x in codes)
        {
            int d = FaceEngine.Dot(code, x);
            if (d > a) (a, b, c) = (d, a, b); else if (d > b) (b, c) = (d, b); else if (d > c) c = d;
        }
        return codes.Length switch { 0 => 0, 1 => a / One, 2 => (a + b) / (2 * One), _ => ((float)a + b + c) / (3 * One) };
    }

    static (Person? Who, float Score) Best(Face f, List<(Person Who, sbyte[][] Codes)> examples, float limit)
    {
        Person? who = null;
        float best = 0, second = 0;
        foreach (var (p, codes) in examples)
        {
            float s = Score(f.Code, codes);
            if (s > best) { second = best; best = s; who = p; } else if (s > second) second = s;
        }
        return who is not null && best > limit && best > second + Lead && f.Not?.Contains(who.Id) != true ? (who, best) : (null, 0);
    }

    /// <summary>Ordnet alle nicht von Hand bestätigten Gesichter neu zu.</summary>
    public async Task AssignFacesAsync()
    {
        await _assignGate.WaitAsync();
        try
        {
            var examples = Examples();
            var photos = _all.Where(p => p.Faces is not null).Select(p => (Photo: p, Faces: p.Faces!.ToArray(), Taken: p.Faces!.Where(f => f.State == FaceState.Confirmed).Select(f => f.Person).ToHashSet())).ToList();
            var plan = await Task.Run(() => photos.AsParallel().SelectMany(x =>
            {
                var free = x.Faces.Where(f => f.State is FaceState.Unknown or FaceState.Automatic).Select(f => (Face: f, Hit: Best(f, examples, Sure))).ToList();
                // Niemand ist auf einem Foto zweimal.
                return free.Select(y => (y.Face, Who: y.Hit.Who is { } w && !x.Taken.Contains(w) && !free.Any(z => z.Face != y.Face && z.Hit.Who == w && z.Hit.Score > y.Hit.Score) ? w : null));
            }).Where(x => x.Who != x.Face.Person).ToList());
            if (_stop.IsCancellationRequested) return;
            Transaction(() =>
            {
                foreach (var (f, who) in plan)
                    // Inzwischen kann der Nutzer etwas geändert haben.
                    if (f.State is FaceState.Unknown or FaceState.Automatic && (who is null || Persons.Contains(who) && f.Not?.Contains(who.Id) != true))
                        Set(f, who, who is null ? FaceState.Unknown : FaceState.Automatic);
            });
        }
        finally { _assignGate.Release(); }
        FacesChanged?.Invoke();
    }

    /// <summary>Unbekannte Gesichter, nach Ähnlichkeit gebündelt, die häufigsten zuerst.</summary>
    public async Task<List<List<Face>>> GroupFacesAsync(CancellationToken ct = default)
    {
        var faces = Faces.Where(f => f.State == FaceState.Unknown && f.Pixels >= GroupPixels).OrderByDescending(f => f.Pixels).ToList();
        return await Task.Run(() =>
        {
            var groups = new List<(List<Face> Faces, HashSet<Photo> On, int[] Sum, sbyte[] Center)>();
            foreach (var chunk in faces.Chunk(1000))
            {
                ct.ThrowIfCancellationRequested();
                int known = groups.Count;
                var hit = new (int Group, int Dot)[chunk.Length];
                Parallel.For(0, chunk.Length, i => hit[i] = Nearest(chunk[i], 0, known));
                for (int i = 0; i < chunk.Length; i++)
                {
                    var f = chunk[i];
                    var late = Nearest(f, known, groups.Count); // in diesem Durchgang neu entstandene Gruppen
                    var (g, d) = late.Dot > hit[i].Dot ? late : hit[i];
                    if (g >= 0 && groups[g].On.Contains(f.Photo)) (g, d) = Nearest(f, 0, groups.Count); // eben erst dazugekommen
                    if (g < 0 || d < Sure * One) { groups.Add(([f], [f.Photo], Array.ConvertAll(f.Code, c => (int)c), f.Code)); continue; }
                    var (list, on, sum, _) = groups[g];
                    list.Add(f);
                    on.Add(f.Photo);
                    for (int k = 0; k < sum.Length; k++) sum[k] += f.Code[k];
                    if (list.Count < 20 || list.Count % 10 == 0) groups[g] = (list, on, sum, FaceEngine.Pack(Array.ConvertAll(sum, v => (float)v)));
                }
            }
            return groups.Select(g => g.Faces).OrderByDescending(g => g.Count).ToList();

            (int Group, int Dot) Nearest(Face f, int from, int to)
            {
                // Niemand ist auf einem Foto zweimal; so bleiben auch Geschwister getrennt.
                int best = -1, dot = int.MinValue;
                for (int g = from; g < to; g++) { int d = FaceEngine.Dot(f.Code, groups[g].Center); if (d > dot && !groups[g].On.Contains(f.Photo)) (best, dot) = (g, d); }
                return (best, dot);
            }
        }, ct);
    }

    /// <summary>Wer es sein könnte, zum Nachfragen.</summary>
    public Person? Suggest(IReadOnlyList<Face> group)
    {
        var examples = Examples();
        var votes = group.Take(8).Select(f => Best(f, examples, Maybe).Who).ToList();
        return votes.OfType<Person>().GroupBy(p => p).MaxBy(g => g.Count()) is { } top && top.Count() * 2 > votes.Count ? top.Key : null;
    }

    // ---- Von Hand ----

    public Person NameFaces(IReadOnlyCollection<Face> faces, string name)
    {
        name = name.Trim();
        var who = Persons.FirstOrDefault(p => p.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        Transaction(() =>
        {
            who ??= new Person { Id = Insert("INSERT INTO Persons(Name) VALUES($0)", name), Name = name };
            foreach (var f in faces) { f.Not?.Remove(who.Id); if (f.Not?.Count == 0) f.Not = null; Set(f, who, FaceState.Confirmed); }
        });
        if (!Persons.Contains(who!)) { Persons.Add(who!); SortPersons(); }
        return who!;
    }

    void SortPersons() => Persons.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));

    public void IgnoreFaces(IEnumerable<Face> faces) => Transaction(() => { foreach (var f in faces) Set(f, null, FaceState.Ignored); });

    public void NotPerson(IEnumerable<Photo> photos, Person who)
    {
        Transaction(() =>
        {
            foreach (var f in photos.SelectMany(p => p.Faces ?? []).Where(f => f.Person == who).ToList()) { (f.Not ??= []).Add(who.Id); Set(f, null, FaceState.Unknown); }
        });
        FacesChanged?.Invoke();
    }

    /// <summary>Gibt es den Namen schon, werden beide Personen zusammengelegt.</summary>
    public Person RenamePerson(Person who, string name)
    {
        name = name.Trim();
        if (Persons.FirstOrDefault(p => p != who && p.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) is { } other)
        {
            Transaction(() =>
            {
                foreach (var f in FacesOf(who)) Set(f, other, f.State);
                Exec("DELETE FROM Persons WHERE Id=$0", who.Id);
            });
            Persons.Remove(who);
            who = other;
        }
        else { Exec("UPDATE Persons SET Name=$0 WHERE Id=$1", name, who.Id); who.Name = name; SortPersons(); }
        FacesChanged?.Invoke();
        return who;
    }

    List<Face> FacesOf(Person who) => _all.SelectMany(p => p.Faces ?? []).Where(f => f.Person == who).ToList();

    public void DeletePerson(Person who)
    {
        Transaction(() => { foreach (var f in FacesOf(who)) Set(f, null, FaceState.Unknown); Exec("DELETE FROM Persons WHERE Id=$0", who.Id); });
        Persons.Remove(who);
        FacesChanged?.Invoke();
    }

    /// <summary>Entfernt alle Gesichter und Namen; die Fotos bleiben.</summary>
    public async Task ClearFacesAsync()
    {
        StopFaces();
        await _faceGate.WaitAsync();
        try
        {
            Exec("PRAGMA secure_delete=ON");
            Transaction(() => Exec("DELETE FROM Faces; DELETE FROM Persons; DELETE FROM FaceScans;"));
            Exec("PRAGMA secure_delete=OFF");
            Persons.Clear();
            foreach (var p in _all) { p.Faces = null; p.FaceStamp = ""; }
            await Task.Run(() => { if (Directory.Exists(FaceDir)) Directory.Delete(FaceDir, true); });
        }
        finally { _faceGate.Release(); }
        FacesChanged?.Invoke();
    }

    /// <summary>Beim Löschen doppelter Dateien: bestätigte Namen gehen auf das behaltene Foto über.</summary>
    void InheritFaces(Photo from, Photo to)
    {
        foreach (var f in from.Faces?.Where(f => f.State == FaceState.Confirmed) ?? [])
            if (to.Faces?.MaxBy(t => FaceEngine.Dot(t.Code, f.Code)) is { } same && same.State != FaceState.Confirmed && FaceEngine.Dot(same.Code, f.Code) > 0.8f * One) Set(same, f.Person, FaceState.Confirmed);
    }

    internal Face AddFaceForTest(Photo p, sbyte[] code)
    {
        List<Face> kept = p.Faces ?? [];
        var f = new Face { Photo = p, Box = new(0.3, 0.3, 0.2, 0.3), Pixels = 100, Code = code, Loader = FaceImage };
        f.Id = Insert("INSERT INTO Faces(PhotoId, X, Y, W, H, Pixels, Code) VALUES($0,0.3,0.3,0.2,0.3,100,$1)", p.Id, Blob(code));
        p.Faces = [.. kept, f];
        return f;
    }
}
