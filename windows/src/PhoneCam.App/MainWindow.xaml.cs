using System.ComponentModel;
using System.Windows;
using PhoneCam.App.ViewModels;
using PhoneCam.App.Views;
using PhoneCam.Core;
using PhoneCam.Core.Settings;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PhoneCam.App;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<Type, object> _pages;
    private FullScreenWindow? _fullScreen;
    private bool _trayHintShown;

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        RestorePlacement();

        _pages = new Dictionary<Type, object>
        {
            [typeof(PreviewPage)] = new PreviewPage(vm.Preview),
            [typeof(DevicesPage)] = new DevicesPage(vm.Devices),
            [typeof(OutputsPage)] = new OutputsPage(vm.Outputs),
            [typeof(SettingsPage)] = new SettingsPage(vm.Settings),
            [typeof(AboutPage)] = new AboutPage(vm.About),
        };
        Navigation.SetPageProviderService(new PageProvider(_pages));
        Navigation.Navigated += (_, e) => OnNavigated(e.Page);
        vm.App.Notify.SetPresenter(Snackbars);
        vm.Dialogs.SetHost(DialogHost);
        vm.NavigateRequested += Navigate;
        vm.Preview.FullScreenRequested += EnterFullScreen;

        Loaded += (_, _) =>
        {
            ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.Mica);
            Navigate(StartPage(vm.App.Options.Page));
        };
    }

    public static AppPage StartPage(string? name) => name switch
    {
        "urzadzenia" or "devices" => AppPage.Devices,
        "wyjscia" or "outputs" => AppPage.Outputs,
        "ustawienia" or "settings" => AppPage.Settings,
        "oprogramie" or "about" => AppPage.About,
        _ => AppPage.Preview,
    };

    public void Navigate(AppPage page)
    {
        Type t = page switch
        {
            AppPage.Devices => typeof(DevicesPage),
            AppPage.Outputs => typeof(OutputsPage),
            AppPage.Settings => typeof(SettingsPage),
            AppPage.About => typeof(AboutPage),
            _ => typeof(PreviewPage),
        };
        Navigation.Navigate(t);
    }

    private void OnNavigated(object? page)
    {
        // SelectedItem bywa jeszcze nieustawione w chwili zdarzenia – patrzymy na samą stronę.
        bool devices = page is DevicesPage;
        // Wspólny ScrollViewer nawigacji pamięta przewinięcie poprzedniej strony – nowa strona zaczyna od góry.
        Dispatcher.BeginInvoke(ScrollContentToTop, System.Windows.Threading.DispatcherPriority.Loaded);
        if (devices) _vm.Devices.Activate();
        else _vm.Devices.Deactivate();
    }

    private void ScrollContentToTop()
    {
        if (FindFirst<NavigationViewContentPresenter>(Navigation) is { } presenter && FindFirst<System.Windows.Controls.ScrollViewer>(presenter) is { } sv)
            sv.ScrollToTop();
    }

    /// <summary>Pierwszy (najpłytszy) element danego typu w drzewie wizualnym.</summary>
    private static T? FindFirst<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
                if (child is T t) return t;
                queue.Enqueue(child);
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ pełny ekran

    private void EnterFullScreen()
    {
        if (_fullScreen != null || _vm.App.Pipeline == null) return;
        _vm.Preview.SetFullScreen(true);
        _fullScreen = new FullScreenWindow(_vm.App.Pipeline, _vm.Preview) { Owner = this };
        _fullScreen.Closed += (_, _) =>
        {
            _fullScreen = null;
            _vm.Preview.SetFullScreen(false);
            Activate();
        };
        _fullScreen.Show();
    }

    // ------------------------------------------------------------------ zamykanie i położenie okna

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (App.Current.IsExiting) return;
        e.Cancel = true;
        if (_vm.App.Config.General.CloseToTray)
        {
            SavePlacement();
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _vm.App.Notify.BalloonSink?.Invoke("PhoneCam działa w tle",
                    "Aplikacja jest w zasobniku systemowym. Kliknij ikonę, aby otworzyć okno, albo wybierz „Zakończ PhoneCam” z menu.", false);
            }
        }
        else
        {
            _ = App.Current.ExitAsync();
        }
    }

    public void SavePlacement()
    {
        try
        {
            var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (r.Width < 100 || r.Height < 100 || double.IsInfinity(r.Left)) return;
            _vm.App.Config.Window = new WindowPlacement
            {
                Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height,
                Maximized = WindowState == WindowState.Maximized,
            };
            _vm.App.Settings.SaveSoon();
        }
        catch (Exception ex)
        {
            Log.Warn("Okno", "Nie udało się zapamiętać położenia okna", ex);
        }
    }

    private void RestorePlacement()
    {
        var p = _vm.App.Config.Window;
        if (p == null || p.Width < MinWidth || p.Height < MinHeight) return;
        // Okno musi być choć częściowo widoczne na którymś ekranie.
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var r = new Rect(p.Left, p.Top, p.Width, p.Height);
        if (!screen.IntersectsWith(new Rect(r.Left + 40, r.Top + 10, Math.Max(1, r.Width - 80), 40))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = r.Left;
        Top = r.Top;
        Width = Math.Min(r.Width, screen.Width);
        Height = Math.Min(r.Height, screen.Height);
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    private sealed class PageProvider(Dictionary<Type, object> pages) : INavigationViewPageProvider
    {
        public object? GetPage(Type pageType) => pages.TryGetValue(pageType, out var p) ? p : null;
    }
}
