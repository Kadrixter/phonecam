namespace PhoneCam.Core.Settings;

/// <summary>Akcje dostępne pod globalnymi skrótami klawiszowymi.</summary>
public static class HotkeyActions
{
    public const string SwitchCamera = "switch_camera";
    public const string ZoomIn = "zoom_in";
    public const string ZoomOut = "zoom_out";
    public const string Torch = "torch";
    public const string MuteMic = "mute_mic";
    public const string StartStop = "start_stop";

    public static IReadOnlyList<string> All { get; } = new[] { SwitchCamera, ZoomIn, ZoomOut, Torch, MuteMic, StartStop };

    /// <summary>Domyślne skróty (format jak w <see cref="HotkeyFormat"/>).</summary>
    public static IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string>
    {
        [SwitchCamera] = "Ctrl+Alt+C",
        [ZoomIn] = "Ctrl+Alt+OemPlus",
        [ZoomOut] = "Ctrl+Alt+OemMinus",
        [Torch] = "Ctrl+Alt+L",
        [MuteMic] = "Ctrl+Alt+M",
        [StartStop] = "Ctrl+Alt+S",
    };

    /// <summary>Polska nazwa akcji do UI.</summary>
    public static string Label(string action) => action switch
    {
        SwitchCamera => "Przełącz kamerę",
        ZoomIn => "Zoom +",
        ZoomOut => "Zoom -",
        Torch => "Latarka",
        MuteMic => "Wycisz mikrofon",
        StartStop => "Połącz / rozłącz",
        _ => action,
    };
}

public sealed class HotkeySettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Akcja (<see cref="HotkeyActions"/>) -> skrót, np. "Ctrl+Alt+C"; "" = wyłączony.</summary>
    public Dictionary<string, string> Bindings { get; set; } = new(HotkeyActions.Defaults);

    /// <summary>Skrót przypisany do akcji ("" gdy wyłączony; domyślny, gdy brak wpisu).</summary>
    public string Get(string action)
    {
        if (Bindings != null && Bindings.TryGetValue(action, out var v) && v != null) return v;
        return HotkeyActions.Defaults.TryGetValue(action, out var d) ? d : "";
    }

    internal void Normalize()
    {
        var source = Bindings ?? new Dictionary<string, string>();
        var result = new Dictionary<string, string>();
        foreach (var action in HotkeyActions.All)
        {
            if (source.TryGetValue(action, out var raw) && HotkeyFormat.TryNormalize(raw, out var norm))
                result[action] = norm;
            else
                result[action] = HotkeyActions.Defaults[action];
        }
        Bindings = result;
    }
}

/// <summary>
/// Format skrótu: modyfikatory Ctrl, Alt, Shift, Win (w tej kolejności) i nazwa klawisza
/// z WPF <c>System.Windows.Input.Key</c>, połączone znakiem "+", np. "Ctrl+Alt+OemPlus". "" = brak skrótu.
/// </summary>
public static class HotkeyFormat
{
    public const string Ctrl = "Ctrl";
    public const string Alt = "Alt";
    public const string Shift = "Shift";
    public const string Win = "Win";

    /// <summary>Składa skrót w formacie kanonicznym.</summary>
    public static string Format(bool ctrl, bool alt, bool shift, bool win, string key)
    {
        var parts = new List<string>(5);
        if (ctrl) parts.Add(Ctrl);
        if (alt) parts.Add(Alt);
        if (shift) parts.Add(Shift);
        if (win) parts.Add(Win);
        parts.Add(key);
        return string.Join("+", parts);
    }

    /// <summary>
    /// Sprawdza i sprowadza skrót do postaci kanonicznej (kolejność modyfikatorów, wielkość liter modyfikatorów).
    /// Pusty tekst jest poprawny (skrót wyłączony). Zwraca false dla null i niepoprawnego formatu.
    /// </summary>
    public static bool TryNormalize(string? text, out string normalized)
    {
        normalized = "";
        if (text is null) return false;
        var t = text.Trim();
        if (t.Length == 0) return true;

        bool ctrl = false, alt = false, shift = false, win = false;
        string? key = null;
        foreach (var raw in t.Split('+'))
        {
            var p = raw.Trim();
            if (p.Length == 0) return false;
            switch (p.ToLowerInvariant())
            {
                case "ctrl" or "control": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                case "win" or "windows" or "meta": win = true; break;
                default:
                    if (key != null || !IsKeyName(p)) return false;
                    key = p.Length == 1 ? p.ToUpperInvariant() : char.ToUpperInvariant(p[0]) + p[1..];
                    break;
            }
        }
        if (key is null) return false;
        normalized = Format(ctrl, alt, shift, win, key);
        return true;
    }

    /// <summary>Rozkłada poprawny skrót na modyfikatory i klawisz.</summary>
    public static bool TryParse(string? text, out bool ctrl, out bool alt, out bool shift, out bool win, out string key)
    {
        ctrl = alt = shift = win = false;
        key = "";
        if (!TryNormalize(text, out var norm) || norm.Length == 0) return false;
        var parts = norm.Split('+');
        foreach (var p in parts[..^1])
        {
            switch (p)
            {
                case Ctrl: ctrl = true; break;
                case Alt: alt = true; break;
                case Shift: shift = true; break;
                case Win: win = true; break;
            }
        }
        key = parts[^1];
        return true;
    }

    private static bool IsKeyName(string s) => char.IsAsciiLetter(s[0]) && s.All(char.IsAsciiLetterOrDigit);
}
