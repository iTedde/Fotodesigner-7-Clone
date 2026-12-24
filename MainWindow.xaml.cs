using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace FotoStudio;

public partial class MainWindow : Window
{
    readonly Library _lib;
    bool _leave; // Nachfrage im Editor ist beantwortet

    public MainWindow(Library lib)
    {
        _lib = lib;
        InitializeComponent();
        Manager.Attach(lib);
        Manager.ModeChanged += ApplyMode;
        Manager.EditRequested += async p => await OpenEditor(p);
        Editor.PhotoPicked += async p => await OpenEditor(p);
        Editor.CloseRequested += OpenManager;
        Editor.Saved += async path => { if (_lib.RootOf(Path.GetDirectoryName(path)!) is { } root) await _lib.ScanAsync(root); };
        ApplyMode();
    }

    public void ApplyMode()
    {
        double k = Settings.Current.Scale;
        Root.LayoutTransform = k == 1 ? null : new System.Windows.Media.ScaleTransform(k, k);
        Manager.ApplyMode();
        Editor.ApplyMode();
    }

    public async Task OpenEditor(Photo p)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var img = await Task.Run(() => Images.Load(p.FullPath, 0, p.Rotation));
            Editor.Load(p, img, Manager.Visible.Where(x => !x.IsVideo && x.Root.Online).ToList());
            Manager.Visibility = Visibility.Collapsed;
            Editor.Visibility = Visibility.Visible;
            Title = $"Foto Studio – Bearbeiten – {p.Name}";
        }
        catch (Exception x) when (x is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"{p.Name} lässt sich nicht öffnen:\n{x.Message}", "Bearbeiten", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { Mouse.OverrideCursor = null; }
    }

    public void OpenManager()
    {
        Editor.Visibility = Visibility.Collapsed;
        Manager.Visibility = Visibility.Visible;
        Title = "Foto Studio";
        if (Editor.LastSaved != "") Manager.ShowPhoto(Editor.LastSaved);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (Editor.IsBusy) e.Cancel = true; // gerade wird gerechnet oder gespeichert
        else if (!_leave && Editor.IsVisible && Editor.IsDirty)
        {
            // Speichern läuft im Hintergrund, deshalb erst abbrechen und danach erneut schließen.
            e.Cancel = true;
            Dispatcher.BeginInvoke(async () => { if (await Editor.AskLeave()) { _leave = true; Close(); _leave = false; } });
        }
        else if (!Manager.ConfirmClose()) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _lib.Dispose();
    }
}
