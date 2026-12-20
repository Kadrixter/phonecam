using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using PhoneCam.App.Infrastructure;
using PhoneCam.App.Services;
using PhoneCam.Core;
using PhoneCam.Outputs.Common;

namespace PhoneCam.App.ViewModels.Outputs;

/// <summary>Adres URL odbiorcy z przyciskiem kopiowania.</summary>
public sealed record UrlItem(string Url);

/// <summary>Wspólna część wyjść sieciowych (NDI/RTSP/SRT): włącznik, stan, liczba odbiorców, przepływność.</summary>
public abstract class OutputViewModelBase : ObservableObject, IDisposable
{
    protected readonly AppServices App;
    private readonly OutputBase _output;
    private bool _enabled;
    private bool _busy;
    private string _status = "Wyłączone";
    private string _traffic = "";
    private OutputState _state;

    protected OutputViewModelBase(AppServices app, OutputBase output)
    {
        App = app;
        _output = output;
        output.StatusChanged += (_, e) => Ui.Post(() => { Status = e.Message; State = e.State; });
        output.KeyFrameRequested += (_, _) => app.RequestKeyframe();
        CopyUrlCommand = new RelayCommand(p => CopyUrl(p as UrlItem));
    }

    public abstract string Title { get; }
    public ICommand CopyUrlCommand { get; }
    public ObservableCollection<UrlItem> Urls { get; } = new();

    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) OnPropertyChanged(nameof(CanEdit)); } }

    /// <summary>Ustawienia można zmieniać tylko przy wyłączonym wyjściu.</summary>
    public bool CanEdit => !_enabled && !_busy;

    public string Status { get => _status; private set => Set(ref _status, value); }
    public OutputState State { get => _state; private set { if (Set(ref _state, value)) OnPropertyChanged(nameof(IsError)); } }
    public bool IsError => _state == OutputState.Error;
    public string Traffic { get => _traffic; private set => Set(ref _traffic, value); }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled || _busy) return;
            Ui.Run(() => SetEnabledAsync(value), $"Przełączanie wyjścia {Title}");
        }
    }

    /// <summary>Włącza/wyłącza wyjście (zapisuje stan w ustawieniach).</summary>
    public async Task SetEnabledAsync(bool value)
    {
        if (value == _enabled || _busy) return;
        IsBusy = true;
        try
        {
            if (value)
            {
                var error = Validate();
                if (error != null)
                {
                    App.Notify.Error($"{Title}: nieprawidłowe ustawienia", error);
                    return;
                }
                bool ok = await Task.Run(StartCore);
                if (!ok)
                {
                    App.Notify.Error($"Nie uruchomiono wyjścia {Title}", _output.Status);
                    return;
                }
                _enabled = true;
                AfterStart();
            }
            else
            {
                await Task.Run(StopCore);
                _enabled = false;
                Urls.Clear();
            }
            SaveEnabled(_enabled);
            App.Settings.SaveSoon();
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(Enabled));
            OnPropertyChanged(nameof(CanEdit));
            Status = _output.Status;
            State = _output.State;
        }
    }

    protected abstract string? Validate();
    protected abstract bool StartCore();
    protected abstract void StopCore();
    protected abstract void SaveEnabled(bool enabled);
    protected virtual IReadOnlyList<string> GetUrls() => Array.Empty<string>();

    protected virtual void AfterStart()
    {
        App.RequestKeyframe();
        RefreshUrls();
    }

    protected void RefreshUrls()
    {
        Urls.Clear();
        try
        {
            foreach (var u in GetUrls()) Urls.Add(new UrlItem(u));
        }
        catch (Exception ex)
        {
            Log.Warn("Wyjścia", $"{Title}: nie udało się ustalić adresów", ex);
        }
    }

    /// <summary>Odświeżenie liczników (co sekundę).</summary>
    public void Tick()
    {
        if (!_enabled)
        {
            Traffic = "";
            return;
        }
        double bps = _output.BytesPerSecond * 8;
        string rate = bps >= 1_000_000 ? $"{bps / 1_000_000:0.0} Mb/s" : $"{bps / 1000:0} kb/s";
        int clients = _output.ClientCount;
        Traffic = $"Odbiorcy: {clients} • {rate}";
    }

    private void CopyUrl(UrlItem? item)
    {
        if (item == null) return;
        try
        {
            Clipboard.SetText(item.Url);
            App.Notify.Success("Skopiowano", item.Url);
        }
        catch (Exception ex)
        {
            App.Notify.Error("Nie skopiowano", $"Schowek jest zajęty przez inny program ({ex.Message}).");
        }
    }

    public virtual void Dispose()
    {
        try
        {
            if (_enabled) StopCore();
        }
        catch (Exception ex)
        {
            Log.Warn("Wyjścia", $"Zatrzymywanie {Title}", ex);
        }
        _output.Dispose();
    }
}
