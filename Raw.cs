using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace FotoStudio;

/// <summary>
/// Liest RAW-Dateien großer Kameras. Fast alle enthalten das von der Kamera fertig entwickelte Bild als JPG;
/// genau das wird gezeigt und bearbeitet. Die RAW-Datei wird nur gelesen.
/// </summary>
public sealed class Raw
{
    static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
        { ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".sr2", ".dng", ".raf", ".orf", ".rw2", ".pef", ".srw" };
    public static bool IsRaw(string name) => Known.Contains(Path.GetExtension(name));
    public static string Pattern => string.Join(";", Known.Select(e => "*" + e));

    public int Orientation { get; private set; } = 1;
    public DateTime? Taken { get; private set; }
    public string Camera { get; private set; } = "";
    public double FNumber { get; private set; }
    public double Exposure { get; private set; }
    public double Iso { get; private set; }
    public double Focal { get; private set; }
    /// <summary>Größe des größten enthaltenen Bilds, noch ungedreht.</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }

    readonly record struct Jpeg(long At, long Length, int W, int H) { public int Long => Math.Max(W, H); }

    readonly Stream _s;
    readonly long _size;
    readonly List<Jpeg> _found = [];

    public Raw(Stream s)
    {
        _s = s;
        _size = s.Length;
        var head = Bytes(0, 160);
        bool dng = false;
        if (Text(head, 0, 15) == "FUJIFILMCCD-RAW")
        {
            long at = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(84)), length = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(88));
            Add(at, length);
            Exif(at);
        }
        else if (Text(head, 4, 7) == "ftypcrx")
        {
            // Canon CR3: Aufnahmedaten stehen als kleine TIFF-Blöcke im Kopf.
            var top = Bytes(0, (int)Math.Min(_size, 1 << 16));
            foreach (var name in new[] { "CMT1", "CMT2" })
                if (top.AsSpan().IndexOf(Encoding.ASCII.GetBytes(name)) is >= 0 and var i) Tiff(i + 4, name == "CMT2");
        }
        else if (Text(head, 0, 2) is "II" or "MM") dng = Tiff(0, false);
        else throw new FileFormatException("Keine bekannte RAW-Datei.");
        // Manche Hersteller verstecken das große Bild; dann die Datei danach durchsuchen.
        if (!dng && (_found.Count == 0 || _found.Max(j => j.Long) < 2500)) Search();
        if (_found.Count == 0) throw new NotSupportedException("Diese RAW-Datei enthält kein fertiges Bild.");
        var best = _found.MaxBy(j => (long)j.W * j.H);
        (Width, Height) = (best.W, best.H);
    }

    /// <summary>Das enthaltene JPG; für kleine Ansichten genügt ein kleineres.</summary>
    public MemoryStream Open(int maxPx)
    {
        double aspect = (double)Width / Height;
        // Vorschaubilder mit schwarzen Balken haben andere Seitenverhältnisse.
        var pick = _found.Where(j => maxPx > 0 && j.Long >= maxPx && Math.Abs((double)j.W / j.H / aspect - 1) < 0.02).OrderBy(j => j.Long).Append(_found.MaxBy(j => (long)j.W * j.H)).First();
        return new MemoryStream(Bytes(pick.At, (int)Math.Min(int.MaxValue, pick.Length)));
    }

    // ---- Lesen ----

    byte[] Bytes(long at, int count)
    {
        if (at < 0 || count < 0 || at >= _size) return new byte[Math.Clamp(count, 0, 1 << 16)];
        _s.Position = at;
        // Hinter dem Dateiende stehen Nullen; bei großen Bereichen wird nur so viel angelegt, wie es gibt.
        var b = new byte[count > 1 << 16 ? (int)Math.Min(count, _size - at) : count];
        _s.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
        return b;
    }

    static string Text(byte[] b, int at, int n) => at + n <= b.Length ? Encoding.ASCII.GetString(b, at, n) : "";

    /// <summary>Liest die Verzeichnisse ab start. Rückgabe: Es ist eine DNG-Datei.</summary>
    bool Tiff(long start, bool exifOnly)
    {
        var head = Bytes(start, 8);
        bool little = head[0] == 'I';
        if (head[0] != head[1] || head[0] is not ((byte)'I' or (byte)'M')) return false;
        ushort U16(byte[] b, int i) => little ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i)) : BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i));
        uint U32(byte[] b, int i) => little ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
        bool dng = false;
        var todo = new Queue<(long At, bool Exif, bool First)>([(U32(head, 4), exifOnly, true)]);
        var seen = new HashSet<long>();
        while (todo.TryDequeue(out var dir) && seen.Count < 40)
        {
            if (dir.At <= 0 || start + dir.At >= _size || !seen.Add(dir.At)) continue;
            int n = U16(Bytes(start + dir.At, 2), 0);
            if (n is 0 or > 1000) continue;
            var d = Bytes(start + dir.At + 2, n * 12 + 4);
            long strip = 0, stripLength = 0, jpeg = 0, jpegLength = 0;
            for (int e = 0; e < n; e++)
            {
                int i = e * 12, tag = U16(d, i), type = U16(d, i + 2);
                long count = U32(d, i + 4), value = type == 3 ? U16(d, i + 8) : U32(d, i + 8);
                long[] Values() // Zahlen, die nicht in den Eintrag passen, liegen an anderer Stelle
                {
                    int size = type == 3 ? 2 : 4, m = (int)Math.Min(count, 4096);
                    if (m * size <= 4) return Enumerable.Range(0, m).Select(k => type == 3 ? U16(d, i + 8 + k * 2) : (long)U32(d, i + 8)).ToArray();
                    var b = Bytes(start + value, m * size);
                    return Enumerable.Range(0, m).Select(k => type == 3 ? U16(b, k * 2) : (long)U32(b, k * 4)).ToArray();
                }
                string String() => Encoding.ASCII.GetString(count <= 4 ? d.AsSpan(i + 8, (int)count) : Bytes(start + value, (int)Math.Min(count, 200))).Split('\0')[0].Trim();
                double Fraction() { var b = Bytes(start + value, 8); uint q = U32(b, 4); return q == 0 ? 0 : (double)U32(b, 0) / q; }
                if (dir.Exif)
                    switch (tag)
                    {
                        case 0x9003: SetDate(String()); break;
                        case 0x829A when type == 5: Exposure = Fraction(); break;
                        case 0x829D when type == 5: FNumber = Fraction(); break;
                        case 0x920A when type == 5: Focal = Fraction(); break;
                        case 0x8827: Iso = value; break;
                    }
                else
                    switch (tag)
                    {
                        case 0x0110 when dir.First: Camera = String(); break;
                        case 0x0112 when dir.First && value is >= 1 and <= 8: Orientation = (int)value; break;
                        case 0x0111: strip = Values().FirstOrDefault(); break;
                        case 0x0117: stripLength = Values().Sum(); break;
                        case 0x0201: jpeg = value; break;
                        case 0x0202: jpegLength = value; break;
                        case 0x002E: Add(start + value, count); break; // Panasonic
                        case 0x014A: foreach (var v in Values().Take(12)) todo.Enqueue((v, false, false)); break;
                        case 0x8769: todo.Enqueue((value, true, false)); break;
                        case 0xC612: dng = true; break;
                    }
            }
            if (dir.Exif) continue;
            if (strip > 0) Add(start + strip, stripLength);
            if (jpeg > 0) Add(start + jpeg, jpegLength);
            todo.Enqueue((U32(d, n * 12), false, false));
        }
        return dng;
    }

    void SetDate(string s)
    {
        if (DateTime.TryParseExact(s, "yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) && t.Year > 1900) Taken = t;
    }

    /// <summary>Aufnahmedaten aus dem Kopf eines JPG (Fuji).</summary>
    void Exif(long jpeg)
    {
        var b = Bytes(jpeg, 64);
        int i = b.AsSpan().IndexOf("Exif\0\0"u8);
        if (i >= 0) Tiff(jpeg + i + 6, false);
    }

    void Add(long at, long length)
    {
        if (at <= 0 || length < 100 || at + 100 > _size || _found.Any(j => j.At == at)) return;
        if (Frame(at) is { } f) _found.Add(new(at, Math.Min(length, _size - at), f.W, f.H));
    }

    /// <summary>Maße, wenn hier ein gewöhnliches Farb-JPG beginnt. Die eigentlichen RAW-Daten sind oft auch JPG, aber verlustfrei und nicht anzeigbar.</summary>
    (int W, int H, long Scan)? Frame(long at)
    {
        if (Bytes(at, 2) is not [0xFF, 0xD8]) return null;
        long p = at + 2;
        (int W, int H)? size = null;
        for (int k = 0; k < 60; k++)
        {
            var m = Bytes(p, 12);
            if (m[0] != 0xFF || m[1] is 0 or 0xD9 or (>= 0xD0 and <= 0xD8)) return null;
            if (m[1] == 0xFF) { p++; continue; }
            int length = m[2] << 8 | m[3];
            if (length < 2) return null;
            if (m[1] == 0xDA) return size is { } s ? (s.W, s.H, p + 2 + length) : null;
            if (m[1] is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (m[1] > 0xC2 || m[4] != 8 || m[9] != 3) return null;
                size = (m[7] << 8 | m[8], m[5] << 8 | m[6]);
                if (size is not { W: > 16, H: > 16 }) return null;
            }
            p += 2 + length;
        }
        return null;
    }

    void Search()
    {
        const int Block = 1 << 20;
        for (long at = 0; at < _size;)
        {
            var b = Bytes(at, (int)Math.Min(Block + 2, _size - at));
            int i = b.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
            if (i < 0) { at += Block; continue; }
            long here = at + i;
            at = here + 2;
            if (Frame(here) is not { } f) continue;
            long end = End(f.Scan);
            if (_found.All(j => j.At != here)) _found.Add(new(here, end - here, f.W, f.H));
            at = end;
            if (Math.Max(f.W, f.H) >= 3000) return; // größer wird es nicht
        }
    }

    long End(long from)
    {
        const int Block = 1 << 20;
        for (long at = from; at < _size; at += Block)
        {
            int i = Bytes(at, (int)Math.Min(Block + 1, _size - at)).AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]);
            if (i >= 0) return at + i + 2;
        }
        return _size;
    }
}
