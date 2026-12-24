using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FotoStudio;

/// <summary>Vollbild-Diashow; 7 Sekunden je Bild wie im Original.</summary>
public class Slideshow : Window
{
    readonly List<Photo> _photos;
    readonly Image _image = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(7) };
    int _index, _request;

    public Slideshow(List<Photo> photos, int start)
    {
        _photos = photos;
        _index = start;
        Title = "Diashow";
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Black;
        Cursor = Cursors.None;
        ShowInTaskbar = false;
        Content = _image;
        _timer.Tick += (_, _) => Step(1);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key is Key.Right or Key.Space) Step(1);
            else if (e.Key == Key.Left) Step(-1);
        };
        MouseLeftButtonDown += (_, _) => Step(1);
        Closed += (_, _) => { _timer.Stop(); _request = -1; };
        Step(0);
    }

    async void Step(int d)
    {
        _timer.Stop();
        _index = (_index + d + _photos.Count) % _photos.Count;
        var p = _photos[_index];
        int request = ++_request;
        BitmapSource? img = null;
        try { img = await Task.Run(() => p.Root.Online ? Images.Load(p.FullPath, 2560, p.Rotation) : null); }
        catch { /* unlesbar: Vorschau zeigen */ }
        if (request != _request) return; // inzwischen weitergeblättert oder geschlossen
        _image.Source = img ?? p.Thumb;
        _image.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(600)));
        _timer.Start();
    }
}
