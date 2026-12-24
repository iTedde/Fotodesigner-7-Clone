using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace FotoStudio;

/// <summary>Ein in die Datenbank aufgenommener Ordner. Serial erkennt eine Platte auch unter anderem Laufwerksbuchstaben.</summary>
public class Root
{
    public long Id;
    public string Path = "";
    public uint Serial;
    public volatile bool Online;
}

public class Category
{
    public long Id;
    public string Name { get; set; } = "";
}

public class Album
{
    public long Id;
    public string Name { get; set; } = "";
    /// <summary>Alle Fotos in Reihenfolge, auch gerade fehlende.</summary>
    public List<Photo> All = [];
    public ObservableCollection<Photo> Shown { get; } = [];
    public void Refresh()
    {
        Shown.Clear();
        foreach (var p in All) if (!p.Missing) Shown.Add(p);
    }
}

public class Photo : INotifyPropertyChanged
{
    /// <summary>0 = nur angezeigt, nicht in der Datenbank.</summary>
    public long Id;
    public Root Root = null!;
    /// <summary>Ordner relativ zu Root, leer für Root selbst.</summary>
    public string RelFolder = "";
    public long Size;
    public long MTime;
    public bool Indexed, Missing;
    public List<Category>? Cats;
    /// <summary>Gefundene Gesichter; die Liste wird bei erneuter Suche ersetzt.</summary>
    public List<Face>? Faces;
    /// <summary>Zustand der Datei bei der letzten Gesichtersuche, leer = noch nie.</summary>
    internal string FaceStamp = "";

    int _rating, _rotation, _width, _height;
    DateTime _date;
    BitmapSource? _thumb;
    internal bool ThumbRequested;
    /// <summary>Nur im Importfenster: Das Foto liegt auf einem Handy und hat keinen Dateipfad.</summary>
    internal PhoneFile? Phone;

    public string Name { get; set; } = "";
    public string Camera { get; set; } = "";
    public DateTime Date { get => _date; set { _date = value; Raise(nameof(Date)); } }
    public int Width { get => _width; set { _width = value; Raise(nameof(Dimensions)); } }
    public int Height { get => _height; set { _height = value; Raise(nameof(Dimensions)); } }
    public int Rating { get => _rating; set { _rating = value; Raise(nameof(Stars)); } }
    /// <summary>Drehung der Anzeige in Grad; die Datei selbst bleibt unverändert.</summary>
    public int Rotation { get => _rotation; set { _rotation = value; ResetThumb(); Raise(nameof(Dimensions)); } }

    public string Folder => RelFolder == "" ? Root.Path : System.IO.Path.Combine(Root.Path, RelFolder);
    public string FolderName => System.IO.Path.GetFileName(Folder.TrimEnd('\\')) is { Length: > 0 } n ? n : Folder;
    public string FullPath => System.IO.Path.Combine(Folder, Name);
    public bool IsVideo => Images.IsVideo(Name);
    public string Stars => new('★', Rating);
    public string Dimensions => Width == 0 ? "" : Rotation % 180 == 0 ? $"{Width} × {Height}" : $"{Height} × {Width}";
    public string CategoryText => Cats is null ? "" : string.Join(", ", Cats.Select(c => c.Name));
    public string PersonText => Faces is null ? "" : string.Join(", ", Faces.Where(f => f.Person is not null).Select(f => f.Person!.Name).Distinct().Order());
    public Visibility OfflineVisibility => Root.Online ? Visibility.Collapsed : Visibility.Visible;
    public Visibility VideoVisibility => IsVideo ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Wird beim ersten Zugriff im Hintergrund geladen.</summary>
    public BitmapSource? Thumb
    {
        get
        {
            if (_thumb is null) ThumbLoader.Request(this);
            return _thumb;
        }
    }
    internal void SetThumb(BitmapSource? b) { _thumb = b; Raise(nameof(Thumb)); }
    internal void DropThumb() { _thumb = null; ThumbRequested = false; }
    public void ResetThumb() { DropThumb(); Raise(nameof(Thumb)); }

    public void RaiseState() { Raise(nameof(OfflineVisibility)); Raise(nameof(CategoryText)); }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string p) => PropertyChanged?.Invoke(this, new(p));

    public static Photo FromFile(Root root, FileInfo f) => new()
    {
        Root = root, Name = f.Name, Size = f.Length, MTime = f.LastWriteTimeUtc.Ticks, Date = f.LastWriteTime,
        RelFolder = RelativeFolder(root.Path, f.DirectoryName!),
    };

    public static string RelativeFolder(string root, string folder)
    {
        var r = System.IO.Path.GetRelativePath(root, folder);
        return r == "." ? "" : r;
    }
}
