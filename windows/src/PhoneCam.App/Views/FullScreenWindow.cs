using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PhoneCam.App.ViewModels;
using PhoneCam.Media;
using PhoneCam.Media.Rendering;

namespace PhoneCam.App.Views;

/// <summary>Podgląd na pełnym ekranie. Esc albo dwuklik zamyka, klik = ustawienie ostrości.</summary>
public sealed class FullScreenWindow : Window
{
    private readonly VideoView _view;

    public FullScreenWindow(VideoPipeline pipeline, PreviewViewModel preview)
    {
        Title = "PhoneCam – pełny ekran (Esc, aby wyjść)";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Background = Brushes.Black;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Topmost = true;
        _view = new VideoView { Pipeline = pipeline };
        _view.PreviewClicked += preview.OnPreviewClicked;
        _view.PreviewDoubleClicked += Close;
        Content = _view;
        Loaded += (_, _) =>
        {
            WindowState = WindowState.Maximized;
            Activate();
            Focus();
        };
        // Okno potomne podglądu nie przekazuje klawiszy – przechwytujemy je na poziomie okna.
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => Topmost = false;
        Activated += (_, _) => Topmost = true;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.F11)
        {
            e.Handled = true;
            Close();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _view.Pipeline = null;
        base.OnClosed(e);
    }
}
