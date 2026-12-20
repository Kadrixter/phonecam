using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.App.ViewModels;
using PhoneCam.Core;

namespace PhoneCam.App;

public partial class App : Application
{
    private const string Tag = "App";
    private SingleInstance? _single;
    private MainViewModel? _vm;
    private MainWindow? _window;
    private TrayIconService? _tray;
    private bool _exiting;

    public static new App Current => (App)Application.Current;

    public bool IsExiting => _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = CommandLineOptions.Parse(e.Args);
        _single = SingleInstance.TryAcquire(e.Args, args => Dispatcher.BeginInvoke(() => OnActivated(args)));
        if (_single == null)
        {
            Shutdown(0);
            return;
        }
        InstallExceptionHandlers();

        try
        {
            var settings = new SettingsService(options.ProfileDir != null ? System.IO.Path.Combine(options.ProfileDir, "settings.json") : null);
            Log.MinLevel = settings.Current.General.ParsedLogLevel();
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            Log.Info(Tag, $"Start PhoneCam {version} (argumenty: {string.Join(' ', e.Args)})");

            var services = new AppServices(settings, options);
            _vm = new MainViewModel(services);
            _window = new MainWindow(_vm);
            _tray = new TrayIconService(_vm, ShowMainWindow, () => Ui.Run(ExitAsync, "Zamykanie"));
            services.Notify.IsWindowVisible = () => _window.IsVisible && _window.WindowState != WindowState.Minimized;
            _vm.Dialogs.EnsureWindowVisible = ShowMainWindow;

            if (AutostartManager.IsEnabled()) AutostartManager.RefreshPathIfEnabled();
            settings.Current.General.Autostart = AutostartManager.IsEnabled();

            if (!options.Minimized) _window.Show();

            var problems = _vm.Hotkeys.ApplyAll();
            if (problems.Count > 0)
                services.Notify.Warning("Skróty klawiszowe", "Niektórych skrótów nie udało się włączyć:\n" + string.Join("\n", problems));
            if (settings.LoadError != null)
                services.Notify.Warning("Ustawienia", settings.LoadError);
            if (services.MediaError != null)
                services.Notify.Error("Dekoder wideo niedostępny", services.MediaError);

            await _vm.Outputs.RestoreAsync();
            await services.StartupConnectAsync();
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd uruchamiania", ex);
            Log.Flush();
            MessageBox.Show($"Nie udało się uruchomić PhoneCam:\n\n{ex.Message}\n\nSzczegóły zapisano w dzienniku:\n{Log.Directory}",
                "PhoneCam", MessageBoxButton.OK, MessageBoxImage.Error);
            _single?.Dispose();
            Shutdown(1);
        }
    }

    /// <summary>Pokazuje główne okno (z zasobnika, z drugiej instancji, przed oknem PIN-u).</summary>
    public void ShowMainWindow()
    {
        if (_window == null || _exiting) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    /// <summary>Druga instancja przekazała argumenty: pokaż okno, przejdź na stronę, połącz.</summary>
    private void OnActivated(string[] args)
    {
        if (_window == null || _vm == null || _exiting) return;
        var o = CommandLineOptions.Parse(args);
        Log.Info(Tag, $"Aktywacja z drugiej instancji (argumenty: {string.Join(' ', args)})");
        if (!o.Minimized) ShowMainWindow();
        if (o.Page != null) _window.Navigate(global::PhoneCam.App.MainWindow.StartPage(o.Page));
        var services = _vm.App;
        Ui.Run(() => services.RunConnectSwitchesAsync(o), "Łączenie");
    }

    /// <summary>Pełne zamknięcie aplikacji: zapis ustawień, zatrzymanie wyjść, rozłączenie.</summary>
    public async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        Log.Info(Tag, "Zamykanie aplikacji");
        try
        {
            _window?.SavePlacement();
            _vm?.App.Settings.SaveNow();
            _tray?.Dispose();
            _window?.Close();
            if (_vm != null)
            {
                var dispose = _vm.DisposeAsync().AsTask();
                if (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))) != dispose)
                    Log.Warn(Tag, "Zamykanie trwało zbyt długo – kończę mimo to");
            }
        }
        catch (Exception ex)
        {
            Log.Error(Tag, "Błąd przy zamykaniu", ex);
        }
        finally
        {
            _single?.Dispose();
            Log.Flush();
            Shutdown(0);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        try
        {
            _window?.SavePlacement();
            _vm?.App.Settings.SaveNow();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Zapis przy wylogowaniu", ex);
        }
    }

    private void InstallExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(Tag, "Nieobserwowany wyjątek zadania", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error(Tag, $"Nieobsłużony wyjątek (kończenie: {e.IsTerminating})", e.ExceptionObject as Exception);
            Log.Flush();
        };
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(Tag, "Nieobsłużony wyjątek w wątku UI", e.Exception);
        e.Handled = true;
        if (NotificationService.Current is { } n)
            n.Error("Wystąpił nieoczekiwany błąd", $"{Ui.MessageOf(e.Exception)} Aplikacja działa dalej, szczegóły są w dzienniku.");
        else
            MessageBox.Show(e.Exception.Message, "PhoneCam", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
