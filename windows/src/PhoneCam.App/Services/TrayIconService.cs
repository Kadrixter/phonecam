using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.ViewModels;
using PhoneCam.Core;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;

namespace PhoneCam.App.Services;

/// <summary>Ikona w zasobniku: stan w podpowiedzi, szybkie akcje, dymki z powiadomieniami.</summary>
public sealed class TrayIconService : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly TaskbarIcon _icon;
    private readonly MenuItem _connectItem, _torchItem, _micItem, _vcamItem;

    public TrayIconService(MainViewModel vm, Action showWindow, Action exit)
    {
        _vm = vm;

        var menu = new ContextMenu();
        menu.Items.Add(Item("Pokaż okno", SymbolRegular.Window24, showWindow));
        menu.Items.Add(new Separator());
        _connectItem = Item("Połącz", SymbolRegular.PlugConnected24, () => Ui.Run(vm.App.ToggleConnectionAsync, "Zasobnik: połącz/rozłącz"));
        _torchItem = Item("Latarka", SymbolRegular.Flashlight24, vm.Params.ToggleTorch);
        _micItem = Item("Mikrofon telefonu", SymbolRegular.Mic24, vm.Params.ToggleMic);
        _vcamItem = Item("Wirtualna kamera", SymbolRegular.Camera24, vm.Outputs.VirtualCamera.Toggle);
        _torchItem.IsCheckable = _micItem.IsCheckable = _vcamItem.IsCheckable = true;
        menu.Items.Add(_connectItem);
        menu.Items.Add(_torchItem);
        menu.Items.Add(_micItem);
        menu.Items.Add(_vcamItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Zakończ PhoneCam", SymbolRegular.Power24, exit));
        menu.Opened += (_, _) => UpdateMenu();

        _icon = new TaskbarIcon
        {
            ToolTipText = "PhoneCam",
            ContextMenu = menu,
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Assets/PhoneCam.ico")),
            NoLeftClickDelay = true,
            DoubleClickCommand = new RelayCommand(showWindow),
            LeftClickCommand = new RelayCommand(showWindow),
        };
        _icon.ForceCreate(false);

        vm.ConnectionChanged += UpdateTooltip;
        vm.Outputs.VirtualCamera.PropertyChanged += (_, _) => UpdateTooltip();
        vm.App.Notify.BalloonSink = ShowBalloon;
        UpdateTooltip();
    }

    private static MenuItem Item(string header, SymbolRegular symbol, Action action)
    {
        var item = new MenuItem { Header = header, Icon = new SymbolIcon(symbol) };
        item.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception ex)
            {
                Log.Error("Zasobnik", header, ex);
                Ui.ReportError(ex);
            }
        };
        return item;
    }

    private void UpdateMenu()
    {
        bool connected = _vm.App.Connection.IsConnected;
        _connectItem.Header = _vm.App.IsBusyOrConnected ? "Rozłącz" : "Połącz z ostatnim telefonem";
        _torchItem.IsEnabled = connected && _vm.Params.HasFlash;
        _torchItem.IsChecked = _vm.Params.Torch;
        _micItem.IsEnabled = connected && _vm.Params.HasAudio;
        _micItem.IsChecked = _vm.Params.Audio;
        _vcamItem.IsEnabled = _vm.Outputs.VirtualCamera.IsRegistered && !_vm.Outputs.VirtualCamera.IsBusy;
        _vcamItem.IsChecked = _vm.Outputs.VirtualCamera.Enabled;
    }

    private void UpdateTooltip()
    {
        try { _icon.ToolTipText = _vm.TrayTooltip; }
        catch (Exception ex) { Log.Warn("Zasobnik", "Nie udało się zmienić podpowiedzi", ex); }
    }

    private void ShowBalloon(string title, string message, bool warning)
    {
        try
        {
            _icon.ShowNotification(title, message, warning ? NotificationIcon.Warning : NotificationIcon.Info);
        }
        catch (Exception ex)
        {
            Log.Warn("Zasobnik", "Nie udało się pokazać dymka", ex);
        }
    }

    public void Dispose()
    {
        _vm.App.Notify.BalloonSink = null;
        _icon.Dispose();
    }
}
