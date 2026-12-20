using System.Windows.Threading;
using PhoneCam.Core;
using PhoneCam.Core.Settings;

namespace PhoneCam.App.Services;

/// <summary>
/// Ustawienia aplikacji w pamięci + zapis do pliku z opóźnieniem (żeby suwaki nie zapisywały pliku co chwilę).
/// Obiekt <see cref="Current"/> zmieniamy tylko na wątku UI.
/// </summary>
public sealed class SettingsService
{
    private readonly SettingsStore _store;
    private readonly DispatcherTimer _timer;

    public SettingsService(string? path = null)
    {
        _store = new SettingsStore(path);
        Current = _store.Load();
        LoadError = _store.LastLoadError;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            SaveNow();
        };
    }

    public AppSettings Current { get; }

    /// <summary>Komunikat, gdy plik ustawień był uszkodzony (zastąpiony domyślnymi).</summary>
    public string? LoadError { get; }

    public string FilePath => _store.Path;

    /// <summary>Zapisz za chwilę (kolejne wywołania przesuwają termin).</summary>
    public void SaveSoon()
    {
        _timer.Stop();
        _timer.Start();
    }

    public void SaveNow()
    {
        _timer.Stop();
        if (!_store.TrySave(Current, out var error))
        {
            Log.Warn("Ustawienia", $"Nie udało się zapisać ustawień: {error}");
            NotificationService.Current?.Error("Nie zapisano ustawień", error ?? "Nieznany błąd zapisu.");
        }
    }
}
