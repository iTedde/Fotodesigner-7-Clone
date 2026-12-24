using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

public class Photo : INotifyPropertyChanged
{
    int _rating;
    BitmapSource _image = null!;

    public string Name { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Category { get; init; } = "";
    public DateTime Date { get; init; }
    public bool Offline { get; init; }
    public BitmapSource Image { get => _image; set { _image = value; Raise(nameof(Image)); } }
    public int Rating { get => _rating; set { _rating = value; Raise(nameof(Rating)); Raise(nameof(Stars)); } }
    public string Stars => new('★', Rating);
    public string Dimensions => $"{Image.PixelWidth} × {Image.PixelHeight}";
    public Visibility OfflineVisibility => Offline ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string p) => PropertyChanged?.Invoke(this, new(p));
}

public record FolderInfo(string Name, DateTime Date, int Count, BitmapSource Cover, bool Offline)
{
    public string Info => $"{Date:dd.MM.yyyy} · {Count} Bilder" + (Offline ? "\nnicht verbunden" : "");
}

/// <summary>Künstliche Beispielbilder für den Entwurf. Fällt weg, sobald echte Ordner eingelesen werden.</summary>
public static class Demo
{
    public static readonly List<Photo> All = Create();
    public static readonly ObservableCollection<Photo> Album = new(All.Where(p => p.Category == "Natur").Take(4));

    public static IEnumerable<FolderInfo> Folders => All.GroupBy(p => p.Folder)
        .Select(g => new FolderInfo(g.Key, g.Max(p => p.Date), g.Count(), g.First().Image, g.First().Offline))
        .OrderByDescending(f => f.Date);

    static List<Photo> Create()
    {
        (string Folder, string Category, DateTime Date, bool Offline)[] sets =
        [
            ("Sommerurlaub", "Urlaub", new(2025, 7, 12), false),
            ("Wanderung", "Natur", new(2025, 5, 3), false),
            ("Abende am See", "Freizeit & Hobby", new(2024, 9, 21), false),
            ("Archiv (Platte E:)", "Familie & Freunde", new(2019, 8, 2), true),
        ];
        var list = new List<Photo>();
        for (int i = 0; i < 28; i++)
        {
            var s = sets[i / 7];
            list.Add(new Photo
            {
                Name = $"DSC_{1201 + i * 7}.JPG", Folder = s.Folder, Category = s.Category, Offline = s.Offline,
                Date = s.Date.AddDays(i % 7).AddMinutes(600 + i * 23), Rating = i % 6, Image = Paint(i, i % 5 == 3),
            });
        }
        return list;
    }

    static BitmapSource Paint(int seed, bool portrait)
    {
        var rnd = new Random(seed * 97 + 5);
        double w = portrait ? 600 : 900, h = portrait ? 900 : 600;
        (string Top, string Low, string Land)[] moods =
        [
            ("#2F7FD0", "#CFE8F7", "#3F7D3A"), ("#2B3A6B", "#F59A4A", "#2D2A3A"),
            ("#5AA6DC", "#F3EBD2", "#A8763F"), ("#6B8FA8", "#E3E9EC", "#4C6B57"),
        ];
        var m = moods[(seed / 7 + seed) % 4];
        static Color C(string s) => (Color)ColorConverter.ConvertFromString(s);

        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(C(m.Top), C(m.Low), 90), null, new Rect(0, 0, w, h));
            var sun = new Point(w * (0.15 + rnd.NextDouble() * 0.7), h * (0.15 + rnd.NextDouble() * 0.25));
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(230, 255, 246, 200), Color.FromArgb(0, 255, 240, 190)), null, sun, 150, 150);
            dc.DrawEllipse(Brushes.LightYellow, null, sun, 34, 34);

            for (int layer = 0; layer < 4; layer++)
            {
                double y = h * (0.45 + layer * 0.12), phase = rnd.NextDouble() * 6, amp = h * (0.11 - layer * 0.018);
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(new Point(0, h), true, true);
                    for (double x = 0; x <= w; x += 6)
                        c.LineTo(new Point(x, y - amp * Math.Sin(x / w * (4 + layer * 2) + phase) - amp * 0.35 * Math.Sin(x / 37 + phase * 3)), true, false);
                    c.LineTo(new Point(w, h), true, false);
                }
                var land = C(m.Land) * (float)(1.45 - layer * 0.28);
                land.A = 255;
                dc.DrawGeometry(new SolidColorBrush(land), null, g);
            }
            for (int t = 0; t < 14; t++)
            {
                double x = rnd.NextDouble() * w, y = h * (0.86 + rnd.NextDouble() * 0.12), s = 26 + rnd.NextDouble() * 34;
                var tree = new StreamGeometry();
                using (var c = tree.Open())
                {
                    c.BeginFigure(new Point(x, y - s * 2), true, true);
                    c.LineTo(new Point(x + s * 0.5, y), true, false);
                    c.LineTo(new Point(x - s * 0.5, y), true, false);
                }
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(24, 38, 28)), null, tree);
            }
        }
        var bmp = new RenderTargetBitmap((int)w, (int)h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }
}
