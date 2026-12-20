using System.Windows.Input;

namespace PhoneCam.App.Infrastructure;

/// <summary>Skrót klawiszowy w formacie "Ctrl+Alt+C" (modyfikatory Ctrl, Alt, Shift, Win + nazwa klawisza WPF).</summary>
public readonly record struct HotkeyGesture(ModifierKeys Modifiers, Key Key)
{
    public bool IsEmpty => Key == Key.None;

    public static HotkeyGesture Empty => new(ModifierKeys.None, Key.None);

    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = Empty;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var mods = ModifierKeys.None;
        Key key = Key.None;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= ModifierKeys.Control; continue;
                case "alt": mods |= ModifierKeys.Alt; continue;
                case "shift": mods |= ModifierKeys.Shift; continue;
                case "win": case "windows": mods |= ModifierKeys.Windows; continue;
            }
            if (key != Key.None || !Enum.TryParse(raw, true, out key)) return false;
        }
        if (key == Key.None || IsModifierKey(key)) return false;
        gesture = new HotkeyGesture(mods, key);
        return true;
    }

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    /// <summary>Format zapisu do ustawień, np. "Ctrl+Alt+OemPlus".</summary>
    public string ToStorageString()
    {
        if (IsEmpty) return "";
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(Key.ToString());
        return string.Join("+", parts);
    }

    /// <summary>Czytelna forma do UI, np. "Ctrl + Alt + Plus".</summary>
    public string ToDisplayString()
    {
        if (IsEmpty) return "Brak";
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyLabel(Key));
        return string.Join(" + ", parts);
    }

    public static string DisplayOf(string? storage) =>
        TryParse(storage, out var g) ? g.ToDisplayString() : storage ?? "";

    private static string KeyLabel(Key key) => key switch
    {
        Key.OemPlus or Key.Add => "Plus",
        Key.OemMinus or Key.Subtract => "Minus",
        Key.OemComma => "Przecinek",
        Key.OemPeriod => "Kropka",
        Key.Space => "Spacja",
        Key.Return => "Enter",
        Key.Prior => "PageUp",
        Key.Next => "PageDown",
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (int)(key - Key.NumPad0),
        _ => key.ToString(),
    };
}
