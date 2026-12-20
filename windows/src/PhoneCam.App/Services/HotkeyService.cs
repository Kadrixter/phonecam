using PhoneCam.App.Infrastructure;
using PhoneCam.Core;
using PhoneCam.Core.Settings;

namespace PhoneCam.App.Services;

/// <summary>Globalne skróty z ustawień: rejestracja, konflikty, wywołanie akcji. Wątek UI.</summary>
public sealed class HotkeyService : IDisposable
{
    private readonly AppServices _app;
    private readonly GlobalHotkeys _hotkeys = new();
    private readonly Dictionary<string, Action> _handlers = new();
    private readonly Dictionary<string, string?> _errors = new();

    public HotkeyService(AppServices app)
    {
        _app = app;
        _hotkeys.Pressed += OnPressed;
    }

    /// <summary>Błąd rejestracji dla akcji (konflikt) albo null.</summary>
    public string? ErrorFor(string action) => _errors.TryGetValue(action, out var e) ? e : null;

    public event Action? ErrorsChanged;

    public void SetHandler(string action, Action handler) => _handlers[action] = handler;

    /// <summary>Rejestruje wszystkie skróty z ustawień. Zwraca listę konfliktów (puste = OK).</summary>
    public IReadOnlyList<string> ApplyAll()
    {
        var problems = new List<string>();
        var cfg = _app.Config.Hotkeys;
        foreach (var action in HotkeyActions.All)
        {
            string? err = cfg.Enabled ? Register(action, cfg.Get(action)) : Register(action, "");
            if (err != null) problems.Add($"{HotkeyActions.Label(action)}: {err}");
        }
        ErrorsChanged?.Invoke();
        return problems;
    }

    /// <summary>Zmienia skrót akcji. Zwraca null albo komunikat (np. kombinacja zajęta przez inny program).</summary>
    public string? Change(string action, string gesture)
    {
        var cfg = _app.Config.Hotkeys;
        cfg.Bindings[action] = gesture;
        _app.Settings.SaveSoon();
        string? err = cfg.Enabled ? Register(action, gesture) : null;
        ErrorsChanged?.Invoke();
        return err;
    }

    private string? Register(string action, string gesture)
    {
        string? err;
        if (!HotkeyGesture.TryParse(gesture, out var g))
            err = $"Nieprawidłowy skrót „{gesture}”.";
        else
            err = _hotkeys.Register(action, g);
        _errors[action] = err;
        return err;
    }

    private void OnPressed(string action)
    {
        Log.Info("Skróty", $"Skrót: {action}");
        if (_handlers.TryGetValue(action, out var h))
        {
            try { h(); }
            catch (Exception ex)
            {
                Log.Error("Skróty", $"Akcja {action}", ex);
                Ui.ReportError(ex);
            }
        }
    }

    public void Dispose() => _hotkeys.Dispose();
}
