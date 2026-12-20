using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using PhoneCam.Core;

namespace PhoneCam.App.Infrastructure;

/// <summary>
/// Globalne skróty klawiszowe (RegisterHotKey) na osobnym oknie typu message-only – działają też,
/// gdy główne okno jest zminimalizowane albo schowane do zasobnika. Wątek UI.
/// </summary>
public sealed class GlobalHotkeys : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    private readonly HwndSource _source;
    private readonly Dictionary<int, string> _idToAction = new();
    private readonly Dictionary<string, (int Id, HotkeyGesture Gesture)> _registered = new();
    private readonly Dictionary<string, HotkeyGesture> _wanted = new();
    private int _nextId = 0x2000;
    private bool _suspended;

    public GlobalHotkeys()
    {
        var p = new HwndSourceParameters("PhoneCamHotkeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
        Current = this;
    }

    /// <summary>Bieżąca instancja (pole przechwytywania skrótu wstrzymuje skróty na czas edycji).</summary>
    public static GlobalHotkeys? Current { get; private set; }

    /// <summary>Naciśnięto skrót – argument to nazwa akcji (HotkeyActions).</summary>
    public event Action<string>? Pressed;

    /// <summary>
    /// Rejestruje (albo zmienia) skrót dla akcji. Pusty gest = wyłączony. Zwraca null przy sukcesie
    /// albo komunikat po polsku, gdy kombinacja jest zajęta przez inny program.
    /// </summary>
    public string? Register(string action, HotkeyGesture gesture)
    {
        _wanted[action] = gesture;
        Unregister(action);
        if (gesture.IsEmpty || _suspended) return null;
        return RegisterCore(action, gesture);
    }

    private string? RegisterCore(string action, HotkeyGesture gesture)
    {
        foreach (var (other, reg) in _registered)
            if (other != action && reg.Gesture == gesture)
                return $"Kombinacja {gesture.ToDisplayString()} jest już przypisana do innej akcji PhoneCam.";
        int id = _nextId++;
        uint mods = MOD_NOREPEAT;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= MOD_ALT;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Control)) mods |= MOD_CONTROL;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= MOD_SHIFT;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= MOD_WIN;
        uint vk = (uint)KeyInterop.VirtualKeyFromKey(gesture.Key);
        if (!RegisterHotKey(_source.Handle, id, mods, vk))
        {
            int err = Marshal.GetLastWin32Error();
            Log.Warn("Skróty", $"RegisterHotKey {gesture.ToStorageString()} nieudane (kod {err})");
            return err == ERROR_HOTKEY_ALREADY_REGISTERED
                ? $"Kombinacja {gesture.ToDisplayString()} jest już używana przez inny program. Wybierz inną."
                : $"Nie udało się zarejestrować skrótu {gesture.ToDisplayString()} (błąd systemu {err}).";
        }
        _registered[action] = (id, gesture);
        _idToAction[id] = action;
        return null;
    }

    public void Unregister(string action)
    {
        if (!_registered.Remove(action, out var reg)) return;
        UnregisterHotKey(_source.Handle, reg.Id);
        _idToAction.Remove(reg.Id);
    }

    public void UnregisterAll()
    {
        foreach (var action in _registered.Keys.ToList()) Unregister(action);
    }

    /// <summary>Wstrzymuje skróty (np. podczas wpisywania nowej kombinacji) i przywraca je.</summary>
    public void SetSuspended(bool suspended)
    {
        if (_suspended == suspended) return;
        _suspended = suspended;
        if (suspended)
        {
            UnregisterAll();
        }
        else
        {
            foreach (var (action, g) in _wanted)
                if (!g.IsEmpty) RegisterCore(action, g);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && _idToAction.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            try { Pressed?.Invoke(action); }
            catch (Exception ex) { Log.Error("Skróty", $"Błąd obsługi skrótu {action}", ex); }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.RemoveHook(WndProc);
        _source.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
