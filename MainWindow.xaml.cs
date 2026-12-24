using System.Windows;

namespace FotoStudio;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Manager.EditRequested += OpenEditor;
        Editor.CloseRequested += OpenManager;
    }

    public void OpenEditor(Photo p)
    {
        Editor.Load(p);
        Manager.Visibility = Visibility.Collapsed;
        Editor.Visibility = Visibility.Visible;
        Title = $"Foto Studio – Bearbeiten – {p.Name} (Entwurf)";
    }

    public void OpenManager()
    {
        Editor.Visibility = Visibility.Collapsed;
        Manager.Visibility = Visibility.Visible;
        Title = "Foto Studio – Entwurf";
    }
}
