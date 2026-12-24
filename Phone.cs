using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using ComStream = System.Runtime.InteropServices.ComTypes.IStream;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using STATSTG = System.Runtime.InteropServices.ComTypes.STATSTG;

namespace FotoStudio;

/// <summary>Das Gerät antwortet nicht oder verweigert das Lesen.</summary>
public class PhoneException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Handys und Kameras ohne Laufwerksbuchstaben (MTP/PTP), gelesen über die Windows-Shell wie im Explorer.
/// Es gibt hier absichtlich keine schreibenden oder löschenden Zugriffe auf das Gerät.
/// Alle Gerätezugriffe laufen nacheinander auf einem eigenen Thread, weil die Shell-Objekte an ihn gebunden sind.
/// </summary>
public static class Phone
{
    static readonly BlockingCollection<Action> Queue = [];

    static Phone()
    {
        var t = new Thread(() => { foreach (var a in Queue.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "Handy" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    internal static Task<T> Invoke<T>(Func<T> f)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() =>
        {
            try { done.SetResult(f()); }
            catch (OperationCanceledException e) { done.SetCanceled(e.CancellationToken); }
            // Fehler beim Schreiben am PC bleiben IOException, alles andere kommt vom Gerät.
            catch (Exception e) when (e is not (IOException or UnauthorizedAccessException)) { done.SetException(new PhoneException("Das Gerät hat das Lesen abgebrochen.", e)); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }

    public record Device(string Name, string Path);

    /// <summary>Angeschlossene Geräte unter „Dieser PC“, die kein Laufwerk sind.</summary>
    public static Task<List<Device>> FindAsync() => Invoke(() =>
    {
        var found = new List<Device>();
        var pc = Parse("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}");
        foreach (var i in Children(pc))
        {
            var path = Display(i, DesktopAbsoluteParsing);
            // Nur echte Geräte (\\?\usb#…), keine Medienserver aus dem Netzwerk.
            if (!Has(i, FileSystem) && path.Contains(@"\\?\")) found.Add(new(Display(i, NormalDisplay), path));
            Marshal.ReleaseComObject(i);
        }
        Marshal.ReleaseComObject(pc);
        return found;
    });

    /// <summary>
    /// Sucht Fotos und Videos: in jedem Speicher des Geräts die Ordner DCIM und Pictures; gibt es beide nicht
    /// (iPhone zeigt oft direkt Monatsordner), den ganzen Speicher.
    /// </summary>
    public static Task<(List<Photo> Photos, int Failed)> ListAsync(string device, IProgress<int>? progress, CancellationToken ct) => Invoke(() =>
    {
        var photos = new List<Photo>();
        int failed = 0;
        var root = new Root { Path = device, Online = true };
        var top = Parse(device);
        try
        {
            foreach (var storage in Children(top))
            {
                if (!IsFolder(storage)) { Marshal.ReleaseComObject(storage); continue; }
                try
                {
                    var parts = Children(storage).ToList();
                    var media = parts.Where(p => IsFolder(p) && Display(p, NormalDisplay).ToLowerInvariant() is "dcim" or "pictures").ToList();
                    foreach (var p in parts)
                        if (media.Count == 0 || media.Contains(p)) Walk(p, 0);
                        else Marshal.ReleaseComObject(p);
                }
                catch (COMException) { failed++; }
                Marshal.ReleaseComObject(storage);
            }
        }
        catch { foreach (var p in photos) p.Phone!.Drop(); throw; }
        finally { Marshal.ReleaseComObject(top); }
        return (photos, failed);

        void Walk(IShellItem2 item, int depth)
        {
            bool keep = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (IsFolder(item))
                {
                    // Punktordner enthalten nur Vorschaubilder und Gelöschtes.
                    if (depth > 12 || Display(item, NormalDisplay).StartsWith('.')) return;
                    foreach (var c in Children(item)) Walk(c, depth + 1);
                    return;
                }
                var name = FileName(item);
                if (name.StartsWith('.') || !Images.IsMedia(name)) return;
                var date = Time(item, Modified) ?? Time(item, Created) ?? DateTime.Now;
                long size = item.GetUInt64(Size, out var s) == 0 ? (long)s : 0;
                photos.Add(new Photo { Root = root, Name = name, Size = size, Date = date, Phone = new PhoneFile(item) });
                keep = true;
                if (photos.Count % 50 == 0) progress?.Report(photos.Count);
            }
            catch (COMException) { failed++; }
            finally { if (!keep) Marshal.ReleaseComObject(item); }
        }
    });

    /// <summary>Gibt die Verweise auf das Gerät frei, damit es sich sauber abziehen lässt.</summary>
    public static void Release(IEnumerable<Photo> photos)
    {
        var files = photos.Select(p => p.Phone).OfType<PhoneFile>().ToList();
        if (files.Count > 0) Queue.Add(() => files.ForEach(f => f.Drop()));
    }

    /// <summary>Kopiert ein Foto auf den PC. null = dort schon vorhanden. Nicht auf dem UI-Thread aufrufen.</summary>
    public static string? Import(Photo p, string target, bool byDate, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        var tmp = Path.Combine(target, $"{p.Name}.{Guid.NewGuid():N}.kopie");
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew)) p.Phone!.CopyTo(f, p.Size, ct);
            File.SetLastWriteTime(tmp, p.Date);
            var date = p.Date;
            if (byDate && !p.IsVideo)
                try
                {
                    using var s = File.OpenRead(tmp);
                    date = Images.ReadInfo(s, p.Name).Taken ?? date;
                }
                catch (Exception e) when (e is not IOException) { } // ohne lesbare Aufnahmedaten zählt das Dateidatum
            var folder = byDate ? Path.Combine(target, $"{date:yyyy-MM-dd}") : target;
            Directory.CreateDirectory(folder);
            if (Dialogs.NewName(tmp, folder, p.Name) is not { } to) return null;
            File.Move(tmp, to);
            return to;
        }
        finally { File.Delete(tmp); }
    }

    // ---- Shell-Objekte; nur auf dem Geräte-Thread benutzen ----

    const uint NormalDisplay = 0, ParentRelativeEditing = 0x80031001, DesktopAbsoluteParsing = 0x80028000;
    const uint Folder = 0x20000000, FileSystem = 0x40000000, Stream = 0x00400000;
    static readonly Guid BhidEnum = new("94f60519-2850-4924-aa5a-d15e84868039"), BhidStream = new("1cebb3ab-7c10-499a-a417-92ca16c4cb83");
    static readonly Guid Storage = new("b725f130-47ef-101a-a5f1-02608c9eebac");
    static readonly PROPERTYKEY Size = new(Storage, 12), Modified = new(Storage, 14), Created = new(Storage, 15);
    static readonly PROPERTYKEY SystemFileName = new(new("41cf5ae0-f75a-4806-bd87-59c7d9248eb9"), 100), Extension = new(new("e4f10a3c-49e6-405d-8288-a23bd4eeaa6c"), 100);
    static readonly PROPERTYKEY OriginalFileName = new(new("ef6b490d-5cd8-437a-affc-da8b60ee4a3c"), 12); // WPD

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal readonly struct PROPERTYKEY(Guid set, uint id) { readonly Guid _set = set; readonly uint _id = id; }

    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem2
    {
        // IShellItem
        [return: MarshalAs(UnmanagedType.IUnknown)] object BindToHandler(IntPtr ctx, in Guid handler, in Guid iid);
        void GetParent(out IntPtr parent);
        [PreserveSig] int GetDisplayName(uint form, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        void Compare(IntPtr other, uint hint, out int order);
        // IShellItem2; die Reihenfolge muss der Windows-Schnittstelle entsprechen
        void GetPropertyStore(int flags, in Guid iid, out IntPtr store);
        void GetPropertyStoreWithCreateObject(int flags, IntPtr create, in Guid iid, out IntPtr store);
        void GetPropertyStoreForKeys(IntPtr keys, uint count, int flags, in Guid iid, out IntPtr store);
        void GetPropertyDescriptionList(in PROPERTYKEY key, in Guid iid, out IntPtr list);
        void Update(IntPtr ctx);
        void GetProperty(in PROPERTYKEY key, IntPtr value);
        void GetCLSID(in PROPERTYKEY key, out Guid value);
        [PreserveSig] int GetFileTime(in PROPERTYKEY key, out FILETIME value);
        [PreserveSig] int GetInt32(in PROPERTYKEY key, out int value);
        [PreserveSig] int GetString(in PROPERTYKEY key, out IntPtr value);
        [PreserveSig] int GetUInt32(in PROPERTYKEY key, out uint value);
        [PreserveSig] int GetUInt64(in PROPERTYKEY key, out ulong value);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumShellItems { [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.IUnknown)] out object? item, out uint fetched); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr ctx, in Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object item);

    static IShellItem2 Parse(string path)
    {
        SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItem2).GUID, out var item);
        return (IShellItem2)item;
    }

    static IEnumerable<IShellItem2> Children(IShellItem2 folder)
    {
        var e = (IEnumShellItems)folder.BindToHandler(IntPtr.Zero, BhidEnum, typeof(IEnumShellItems).GUID);
        try
        {
            while (true)
            {
                int hr = e.Next(1, out var item, out uint n);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr); // sonst sähe ein Abbruch wie das Ende der Liste aus
                if (hr != 0 || n == 0 || item is null) yield break;
                yield return (IShellItem2)item;
            }
        }
        finally { Marshal.ReleaseComObject(e); }
    }

    static bool Has(IShellItem2 i, uint flag) => i.GetAttributes(flag, out var a) >= 0 && (a & flag) != 0;
    /// <summary>ZIP-Dateien gelten der Shell als Ordner und Datei zugleich; hier zählen sie als Datei.</summary>
    static bool IsFolder(IShellItem2 i) => Has(i, Folder) && !Has(i, Stream);

    static string Take(int hr, IntPtr text)
    {
        if (hr != 0 || text == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUni(text) ?? ""; } finally { Marshal.FreeCoTaskMem(text); }
    }

    static string Display(IShellItem2 i, uint form) { int hr = i.GetDisplayName(form, out var p); return Take(hr, p); }
    static string Text(IShellItem2 i, in PROPERTYKEY key) { int hr = i.GetString(key, out var p); return Take(hr, p); }

    // Je nach Gerät und Explorer-Einstellung fehlt im Anzeigenamen die Endung.
    static string FileName(IShellItem2 i)
    {
        var name = Text(i, SystemFileName);
        if (!Images.IsMedia(name)) name = Text(i, OriginalFileName);
        if (!Images.IsMedia(name)) name = Display(i, ParentRelativeEditing);
        if (!Images.IsMedia(name)) name = Display(i, NormalDisplay);
        if (!Images.IsMedia(name)) name += Text(i, Extension);
        // Der Name kommt vom Gerät und darf nie in einen anderen Ordner führen.
        return string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
    }

    static DateTime? Time(IShellItem2 i, in PROPERTYKEY key)
    {
        if (i.GetFileTime(key, out var t) != 0) return null;
        long v = (long)t.dwHighDateTime << 32 | (uint)t.dwLowDateTime;
        if (v <= 0 || v > DateTime.MaxValue.AddDays(-2).ToFileTimeUtc()) return null;
        var d = DateTime.FromFileTime(v);
        return d.Year >= 1980 ? d : null; // manche Geräte melden 1970 für „unbekannt“
    }

    internal static ComStream OpenStream(IShellItem2 i) => (ComStream)i.BindToHandler(IntPtr.Zero, BhidStream, typeof(ComStream).GUID);

    internal static long Length(ComStream s)
    {
        try { s.Stat(out STATSTG st, 1); return st.cbSize; } catch (Exception e) when (e is COMException or NotImplementedException) { return 0; }
    }
}

/// <summary>Eine Datei auf dem Gerät.</summary>
public sealed class PhoneFile
{
    const long MaxPreviewRead = 15_000_000;
    Phone.IShellItem2? _item;
    internal PhoneFile(Phone.IShellItem2 item) => _item = item;

    internal void Drop()
    {
        if (_item is null) return;
        Marshal.ReleaseComObject(_item);
        _item = null;
    }

    Phone.IShellItem2 Item => _item ?? throw new PhoneException("Die Verbindung zum Gerät ist beendet.");

    /// <summary>Vorschau vom Gerät; kennt es keine, wird ein nicht zu großes Bild selbst verkleinert.</summary>
    public BitmapSource? Thumb(Photo p)
    {
        if (Phone.Invoke(() => _item is null ? null : Images.ShellThumb(_item, ThumbLoader.Px)).GetAwaiter().GetResult() is { } b) return b;
        if (p.IsVideo || p.Size is 0 or > MaxPreviewRead) return null;
        using var mem = new MemoryStream();
        CopyTo(mem, p.Size, default);
        mem.Position = 0;
        return Images.Load(mem, p.Name, ThumbLoader.Px, 0, out _);
    }

    public void CopyTo(Stream target, long size, CancellationToken ct) => Phone.Invoke(() =>
    {
        ct.ThrowIfCancellationRequested();
        var s = Phone.OpenStream(Item);
        var count = Marshal.AllocCoTaskMem(4);
        try
        {
            if (size == 0) size = Phone.Length(s);
            var buffer = new byte[1 << 18];
            long total = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                s.Read(buffer, buffer.Length, count);
                int n = Marshal.ReadInt32(count);
                if (n == 0) break;
                target.Write(buffer, 0, n);
                total += n;
            }
            if (total == 0 || (size > 0 && total != size)) throw new PhoneException($"Unvollständig übertragen ({total:N0} von {size:N0} Bytes).");
            return total;
        }
        finally { Marshal.FreeCoTaskMem(count); Marshal.ReleaseComObject(s); }
    }).GetAwaiter().GetResult();
}
