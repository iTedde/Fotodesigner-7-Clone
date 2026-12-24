using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace FotoStudio;

public partial class MainWindow : Window
{
    readonly Library _lib;

    public MainWindow(Library lib)
    {
        _lib = lib;
        InitializeComponent();
        Manager.Attach(lib);
        Manager.EditRequested += async p => await OpenEditor(p);
        Editor.PhotoPicked += async p => await OpenEditor(p);
        Editor.CloseRequested += OpenManager;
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
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Manager.ConfirmClose()) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _lib.Dispose();
    }
}
