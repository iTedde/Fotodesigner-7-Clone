using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

public record ImageInfo(int Width, int Height, DateTime? Taken, string Camera, int Orientation);

/// <summary>Laden und Speichern von Bilddateien. Öffnet Originale ausschließlich lesend.</summary>
public static class Images
{
    /// <summary>Setzt die fertige Datei an ihren Platz. Liest gerade jemand die alte (Sammlung, Virenscanner), wird kurz gewartet.</summary>
    public static void Replace(string tmp, string path)
    {
        for (int i = 0; ; i++)
        {
            try { File.Move(tmp, path, true); return; }
            catch (Exception x) when (i < 30 && File.Exists(path) && x is (IOException or UnauthorizedAccessException)) { Thread.Sleep(100); }
        }
    }

    static readonly HashSet<string> Photo = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif", ".webp" };
    static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".m4v", ".avi", ".wmv", ".mkv", ".mts", ".m2ts", ".mpg", ".mpeg", ".3gp" };

    public static bool IsVideo(string name) => Video.Contains(Path.GetExtension(name));
    public static bool IsMedia(string name) => Photo.Contains(Path.GetExtension(name)) || Raw.IsRaw(name) || IsVideo(name);

    /// <summary>Nur in der Cloud liegende Dateien (OneDrive) würden beim Lesen heruntergeladen.</summary>
    public static bool IsCloudOnly(string path) => ((int)File.GetAttributes(path) & 0x400000) != 0;

    static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);

    static bool IsHeif(string path) => Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif";

    public static ImageInfo ReadInfo(string path)
    {
        using var s = Open(path);
        return ReadInfo(s, path);
    }

    /// <summary>null: keine RAW-Datei oder eine ohne fertiges Bild; dann bleibt der Versuch mit den Bildformaten von Windows.</summary>
    static Raw? RawOf(Stream s, string path)
    {
        if (!Raw.IsRaw(path)) return null;
        try { return new Raw(s); }
        catch (NotSupportedException) { s.Position = 0; return null; }
    }

    /// <summary>Ist das enthaltene Bild klein, kann Windows die RAW-Daten oft selbst entwickeln: Größe dieser Fassung oder null.</summary>
    static (int W, int H)? Developed(Stream s, Raw r)
    {
        int have = Math.Max(r.Width, r.Height);
        if (have >= 2500) return null;
        s.Position = 0;
        var size = Try<object>(() => { var f = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0]; return (f.PixelWidth, f.PixelHeight); });
        return size is (int w, int h) && Math.Max(w, h) > have * 1.3 ? (w, h) : null;
    }

    static ImageInfo InfoOf(Raw r, (int W, int H)? size)
    {
        var (w, h) = size ?? (r.Width, r.Height);
        return r.Orientation >= 5 ? new(h, w, r.Taken, r.Camera, r.Orientation) : new(w, h, r.Taken, r.Camera, r.Orientation);
    }

    public static ImageInfo ReadInfo(Stream s, string path)
    {
        if (RawOf(s, path) is { } raw) return InfoOf(raw, Developed(s, raw));
        var frame = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
        int w = frame.PixelWidth, h = frame.PixelHeight, o = 1;
        DateTime? taken = null;
        string cam = "";
        if (Try(() => frame.Metadata as BitmapMetadata) is { } m)
        {
            // Der HEIF-Decoder von Windows dreht die Pixel selbst.
            if (!IsHeif(path) && Try(() => m.GetQuery("System.Photo.Orientation")) is ushort v and >= 1 and <= 8) o = v;
            if (Try(() => m.DateTaken) is { } d && DateTime.TryParse(d, out var t) && t.Year > 1900) taken = t;
            cam = Try(() => m.CameraModel)?.Trim('\0', ' ') ?? "";
        }
        return o >= 5 ? new(h, w, taken, cam, o) : new(w, h, taken, cam, o);
    }

    static T? Try<T>(Func<T?> f) { try { return f(); } catch { return default; } }

    /// <summary>Lädt richtig herum gedreht; maxPx begrenzt die längere Seite, 0 = volle Größe.</summary>
    public static BitmapSource Load(string path, int maxPx, int rotation = 0) => Load(path, maxPx, rotation, out _);

    public static BitmapSource Load(string path, int maxPx, int rotation, out ImageInfo info)
    {
        using var s = Open(path);
        return Load(s, path, maxPx, rotation, out info);
    }

    public static BitmapSource Load(Stream s, string path, int maxPx, int rotation, out ImageInfo info)
    {
        if (RawOf(s, path) is { } raw)
        {
            var size = Developed(s, raw);
            info = InfoOf(raw, size);
            // Entwickeln dauert mehrere Sekunden; zum Ansehen genügt das enthaltene Bild.
            if (size is { } big && (maxPx == 0 || maxPx > Math.Max(raw.Width, raw.Height) * 1.6))
                try { s.Position = 0; return Decode(s, big.W, big.H, maxPx, info.Orientation, rotation); }
                catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or OverflowException or COMException) { }
            return Decode(raw.Open(maxPx), raw.Width, raw.Height, maxPx, info.Orientation, rotation);
        }
        info = ReadInfo(s, path);
        s.Position = 0;
        bool swapped = info.Orientation >= 5;
        return Decode(s, swapped ? info.Height : info.Width, swapped ? info.Width : info.Height, maxPx, info.Orientation, rotation);
    }

    static BitmapSource Decode(Stream s, int rawW, int rawH, int maxPx, int orientation, int rotation)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        b.StreamSource = s;
        if (maxPx > 0 && Math.Max(rawW, rawH) > maxPx)
            if (rawW >= rawH) b.DecodePixelWidth = maxPx; else b.DecodePixelHeight = maxPx;
        b.EndInit();
        b.Freeze();
        return Rotate(Orient(b, orientation), rotation);
    }

    static BitmapSource Orient(BitmapSource b, int o) => o switch
    {
        2 => Transform(b, new ScaleTransform(-1, 1)),
        3 => Transform(b, new RotateTransform(180)),
        4 => Transform(b, new ScaleTransform(1, -1)),
        5 => Transform(Transform(b, new RotateTransform(90)), new ScaleTransform(-1, 1)),
        6 => Transform(b, new RotateTransform(90)),
        7 => Transform(Transform(b, new RotateTransform(270)), new ScaleTransform(-1, 1)),
        8 => Transform(b, new RotateTransform(270)),
        _ => b,
    };

    public static BitmapSource Rotate(BitmapSource b, int degrees) => degrees % 360 == 0 ? b : Transform(b, new RotateTransform(degrees));

    static BitmapSource Transform(BitmapSource b, Transform t)
    {
        t.Freeze();
        var cached = new CachedBitmap(new TransformedBitmap(b, t), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        cached.Freeze();
        return cached;
    }

    /// <summary>Aufnahmedetails für den Reiter "Dateiinformation".</summary>
    public static string Details(string path)
    {
        using var s = Open(path);
        var raw = RawOf(s, path);
        var frame = raw is null ? BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0] : null;
        var m = Try(() => frame?.Metadata as BitmapMetadata);
        if (m is null && raw is null) return "";
        var lines = new List<string>();
        void Add(string label, string query, Func<double, string> format)
        {
            object? v = raw is null ? Try(() => m!.GetQuery(query)) : query switch
            {
                "System.Photo.FNumber" => raw.FNumber, "System.Photo.ExposureTime" => raw.Exposure, "System.Photo.ISOSpeed" => raw.Iso, _ => raw.Focal,
            };
            if (v is not null && Try<object>(() => Convert.ToDouble(v)) is double d && d > 0) lines.Add($"{label}: {format(d)}");
        }
        Add("Blende", "System.Photo.FNumber", d => $"f/{d:0.#}");
        Add("Belichtung", "System.Photo.ExposureTime", d => d < 0.5 ? $"1/{1 / d:0} s" : $"{d:0.#} s");
        Add("ISO", "System.Photo.ISOSpeed", d => $"{d:0}");
        Add("Brennweite", "System.Photo.FocalLength", d => $"{d:0.#} mm");
        if (raw is not null) lines.Add("RAW-Foto");
        return string.Join("\n", lines);
    }

    /// <summary>Schreibt eine neue Datei und überschreibt nie eine vorhandene. metaFrom liefert Aufnahmedatum und Kameradaten.</summary>
    public static void SaveJpeg(BitmapSource img, string target, string? metaFrom = null, DateTime? taken = null, int quality = 95)
    {
        BitmapMetadata? meta = null;
        if (metaFrom is not null && Path.GetExtension(metaFrom).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif")
            meta = Try(() =>
            {
                using var s = Open(metaFrom);
                var m = (BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0].Metadata as BitmapMetadata)?.Clone();
                m?.SetQuery("System.Photo.Orientation", (ushort)1);
                return m;
            });
        if (meta is null)
        {
            meta = new BitmapMetadata("jpg");
            if (taken is { } t) meta.SetQuery("/app1/ifd/exif/{ushort=36867}", t.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        }
        try { Write(meta); }
        catch (Exception e) when (e is not IOException) { Write(null); } // beschädigte Metadaten: Bild geht vor

        void Write(BitmapMetadata? m)
        {
            var enc = new JpegBitmapEncoder { QualityLevel = quality };
            enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(OnWhite(img), PixelFormats.Bgr24, null, 0), null, m, null));
            using var mem = new MemoryStream();
            enc.Save(mem);
            using var f = new FileStream(target, FileMode.CreateNew);
            mem.WriteTo(f);
        }
    }

    // JPG kennt keine Transparenz.
    static BitmapSource OnWhite(BitmapSource img)
    {
        var f = img.Format;
        if (f != PixelFormats.Bgra32 && f != PixelFormats.Pbgra32 && f != PixelFormats.Rgba64 && f != PixelFormats.Prgba64 && f.BitsPerPixel > 8) return img;
        var (d, stride) = Effects.Read(img);
        bool any = false;
        for (int i = 0; i < d.Length; i += 4)
        {
            int a = d[i + 3];
            if (a == 255) continue;
            any = true;
            for (int c = i; c < i + 3; c++) d[c] = (byte)((d[c] * a + 255 * (255 - a) + 127) / 255);
            d[i + 3] = 255;
        }
        return any ? Effects.Write(img.PixelWidth, img.PixelHeight, d, stride) : img;
    }

    public static void SavePng(BitmapSource img, string target)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(img));
        using var f = new FileStream(target, FileMode.CreateNew);
        enc.Save(f);
    }

    /// <summary>Freier Dateiname: Bild_bearbeitet.jpg, Bild_bearbeitet_2.jpg …</summary>
    public static string FreeName(string folder, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name), p = Path.Combine(folder, name);
        for (int i = 2; File.Exists(p); i++) p = Path.Combine(folder, $"{stem}_{i}{ext}");
        return p;
    }

    // ---- Vorschau über Windows, vor allem für Videos ----

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbm); }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr ctx, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

    public static BitmapSource? ShellThumb(string path, int px)
    {
        try
        {
            SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var item);
            return ShellThumb(item, px);
        }
        catch { return null; }
    }

    public static BitmapSource? ShellThumb(object shellItem, int px)
    {
        try
        {
            var item = (IShellItemImageFactory)shellItem;
            // 8 = nur echte Vorschau, kein Dateisymbol
            if (item.GetImage(new SIZE { cx = px, cy = px }, 8, out var h) != 0) return null;
            try
            {
                var b = Imaging.CreateBitmapSourceFromHBitmap(h, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                b.Freeze();
                return b;
            }
            finally { DeleteObject(h); }
        }
        catch { return null; }
    }
}

/// <summary>Vorschaubilder: Zwischenspeicher auf der Platte, die zuletzt angeforderten zuerst, begrenzter Arbeitsspeicher.</summary>
public static class ThumbLoader
{
    public const int Px = 320;
    const int MaxInMemory = 700, MaxWaiting = 400;
    static readonly LinkedList<Photo> Waiting = new();
    static readonly LinkedList<Photo> Recent = new();
    static readonly SemaphoreSlim Signal = new(0);
    public static string CacheDir = "";

    static ThumbLoader()
    {
        for (int i = 0; i < 3; i++)
            new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Vorschau" }.Start();
    }

    public static void Request(Photo p)
    {
        lock (Waiting)
        {
            if (p.ThumbRequested) return;
            p.ThumbRequested = true;
            Waiting.AddFirst(p);
            if (Waiting.Count > MaxWaiting) { Waiting.Last!.Value.ThumbRequested = false; Waiting.RemoveLast(); }
        }
        Signal.Release();
    }

    static void Work()
    {
        while (true)
        {
            Signal.Wait();
            Photo? p;
            lock (Waiting)
            {
                p = Waiting.First?.Value;
                if (p is null) continue;
                Waiting.RemoveFirst();
            }
            BitmapSource? b = null;
            try { b = Get(p); } catch { /* unlesbare Datei: bleibt ohne Vorschau */ }
            if (b is null) continue;
            p.SetThumb(b);
            lock (Recent)
            {
                Recent.AddFirst(p);
                if (Recent.Count > MaxInMemory) { Recent.Last!.Value.DropThumb(); Recent.RemoveLast(); }
            }
        }
    }

    // Größe und Änderungszeit im Namen: geänderte Dateien bekommen automatisch eine neue Vorschau.
    static string CachePath(Photo p) => Path.Combine(CacheDir, (p.Id % 256).ToString("x2"), $"{p.Id}_{p.Size:x}_{p.MTime:x}.jpg");

    static BitmapSource? Get(Photo p)
    {
        if (p.Phone is { } phone) return phone.Thumb(p);
        if (p.Id != 0 && File.Exists(CachePath(p))) return Images.Load(CachePath(p), 0, p.Rotation);
        if (!p.Root.Online || !File.Exists(p.FullPath)) return null;
        return Create(p, out _) is { } b ? Images.Rotate(b, p.Rotation) : null;
    }

    /// <summary>Kleines Bild in Anzeigerichtung, wenn möglich aus dem Zwischenspeicher.</summary>
    public static BitmapSource? Small(Photo p, int px)
    {
        if (p.Id != 0 && File.Exists(CachePath(p))) return Images.Load(CachePath(p), px, p.Rotation);
        return !Images.IsCloudOnly(p.FullPath) && Create(p, out _) is { } b ? Images.Rotate(b, p.Rotation) : null;
    }

    /// <summary>Erzeugt die Vorschau (ohne Drehung) und legt sie im Zwischenspeicher ab.</summary>
    public static BitmapSource? Create(Photo p, out ImageInfo? info)
    {
        info = null;
        BitmapSource? b;
        if (p.IsVideo || Images.IsCloudOnly(p.FullPath)) b = Images.ShellThumb(p.FullPath, Px);
        else
        {
            b = Images.Load(p.FullPath, Px, 0, out var i);
            info = i;
        }
        if (b is null || p.Id == 0) return b;
        var path = CachePath(p);
        if (!File.Exists(path))
        {
            // Anzeige und Einlesen können dieselbe Vorschau gleichzeitig erzeugen; wer zu spät kommt, verwirft seine.
            var tmp = $"{path}.{Environment.CurrentManagedThreadId}.tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Delete(tmp);
                Images.SaveJpeg(b, tmp, quality: 85);
                File.Move(tmp, path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            }
        }
        return b;
    }
}
