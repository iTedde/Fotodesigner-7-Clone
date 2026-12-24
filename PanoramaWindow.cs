using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FotoStudio;

/// <summary>Zeigt das Panorama als Vorschau und speichert es auf Wunsch als neue Datei neben dem ersten Foto.</summary>
public class PanoramaWindow : Window
{
    readonly List<Photo> _photos;
    readonly Image _view = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    readonly CheckBox _crop = new() { Content = "Schiefe Ränder abschneiden", IsChecked = true, IsEnabled = false, Margin = new(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) };
    readonly ProgressBar _bar = new() { Height = 10, IsIndeterminate = true, Margin = new(0, 10, 0, 0) };
    readonly Button _save = new() { Content = "Speichern", IsDefault = true, IsEnabled = false, Padding = new(20, 5, 20, 5) };
    readonly Button _close = new() { Content = "Abbrechen", IsCancel = true, Padding = new(14, 5, 14, 5), Margin = new(6, 0, 0, 0) };
    readonly CancellationTokenSource _stop = new();
    Panorama? _pano;
    BitmapSource? _cut, _whole;
    bool _busy, _closing;

    /// <summary>Die gespeicherte Datei oder null.</summary>
    public string? Result { get; private set; }
    public string Info => _info.Text;
    public bool Ready => _pano is not null && !_busy;
    public bool Failed { get; private set; }

    public PanoramaWindow(List<Photo> photos)
    {
        _photos = photos;
        Title = "Panorama erstellen";
        Width = 1000; Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var buttons = Dialogs.Buttons(_save, _close);
        var bottom = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons); bottom.Children.Add(_info);
        var root = new DockPanel { Margin = new(14) };
        foreach (var e in new UIElement[] { bottom, _bar, _crop }) { DockPanel.SetDock(e, Dock.Bottom); root.Children.Add(e); }
        root.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77)), Padding = new(10), Child = _view });
        Content = root;
        Loaded += async (_, _) => await PreviewAsync();
        _crop.Click += (_, _) => _view.Source = _crop.IsChecked == true ? _cut : _whole;
        _save.Click += async (_, _) => await SaveAsync();
        _close.Click += (_, _) => Close();
        // Erst die laufende Rechnung anhalten, dann schließen
        Closing += (_, e) => { if (!_busy) return; e.Cancel = _closing = true; _info.Text = "Wird abgebrochen …"; _stop.Cancel(); };
    }

    async Task PreviewAsync()
    {
        await Work("Das Panorama lässt sich nicht berechnen", async progress =>
        {
            var small = new List<BitmapSource>();
            foreach (var p in _photos)
            {
                _stop.Token.ThrowIfCancellationRequested();
                progress.Report($"Lese {p.Name} …");
                try { small.Add(await Task.Run(() => Images.Load(p.FullPath, Panorama.SmallPx, p.Rotation))); }
                catch (Exception e) when (e is NotSupportedException or FileFormatException) { throw new IOException($"{p.Name} ist kein lesbares Bild."); }
            }
            var pano = await Task.Run(() => Panorama.Create(small, progress, _stop.Token));
            if (pano is null)
            {
                Failed = true;
                _info.Text = "Diese Fotos passen nicht zusammen. Benachbarte Fotos müssen sich etwa zu einem Drittel überlappen und vom selben Standpunkt aus aufgenommen sein.";
                return;
            }
            (_cut, _whole) = await Task.Run(() => (pano.Render(1800, 3_000_000, true, ct: _stop.Token), pano.Render(1800, 3_000_000, false, ct: _stop.Token)));
            _pano = pano;
            _view.Source = _crop.IsChecked == true ? _cut : _whole;
            var left = Enumerable.Range(0, _photos.Count).Except(pano.Used).Select(i => _photos[i].Name).ToList();
            _info.Text = left.Count == 0 ? $"Alle {_photos.Count} Fotos passen zusammen. Mit „Speichern“ entsteht eine neue Datei."
                : $"{pano.Used.Length} von {_photos.Count} Fotos passen zusammen. Nicht dabei: {string.Join(", ", left.Take(5))}{(left.Count > 5 ? " …" : "")}";
        });
    }

    public async Task SaveAsync()
    {
        if (!Ready || _pano is not { } pano) return;
        bool crop = _crop.IsChecked == true;
        await Work("Das Panorama lässt sich nicht speichern", async progress => Result = await Task.Run(() =>
        {
            var used = pano.Used.Select(i => _photos[i]).ToList();
            int longSide = used.Max(p => { var i = Images.ReadInfo(p.FullPath); return Math.Max(i.Width, i.Height); });
            var img = pano.Render(30000, 100_000_000, crop, (i, px) => Images.Load(_photos[i].FullPath, px, _photos[i].Rotation), longSide, progress, _stop.Token);
            progress.Report("Speichere …");
            var first = used[0];
            var target = Images.FreeName(Path.GetDirectoryName(first.FullPath)!, Path.GetFileNameWithoutExtension(first.Name) + "_Panorama.jpg");
            Images.SaveJpeg(img, target, first.FullPath, first.Date);
            return target;
        }));
        if (Result is not null && IsVisible) Close();
    }

    async Task Work(string problem, Func<IProgress<string>, Task> work)
    {
        _busy = true;
        _save.IsEnabled = _crop.IsEnabled = false;
        _bar.Visibility = Visibility.Visible;
        var progress = new Progress<string>(t => { if (_busy && !_closing) _info.Text = t; });
        try { await work(progress); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OverflowException or OutOfMemoryException or AggregateException or System.Runtime.InteropServices.COMException)
        {
            Failed = true;
            _info.Text = $"{problem}: {(e is OutOfMemoryException ? "Der Arbeitsspeicher reicht nicht." : e.GetBaseException().Message)}";
        }
        finally
        {
            _busy = false;
            _bar.Visibility = Visibility.Collapsed;
            _save.IsEnabled = _crop.IsEnabled = _pano is not null;
        }
        if (_closing) Close();
    }
}
