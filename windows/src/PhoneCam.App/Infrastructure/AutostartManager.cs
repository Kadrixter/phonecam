using Microsoft.Win32;
using PhoneCam.Core;

namespace PhoneCam.App.Infrastructure;

/// <summary>
/// Autostart z Windowsem: wartość "PhoneCam" w HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// (usuwana przez deinstalator), uruchamia aplikację z parametrem --minimized.
/// </summary>
public static class AutostartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "PhoneCam";

    private static string? ExePath => Environment.ProcessPath;

    private static string? Command => ExePath is { } p ? $"\"{p}\" --minimized" : null;

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch (Exception ex)
        {
            Log.Warn("Autostart", "Nie udało się odczytać rejestru", ex);
            return false;
        }
    }

    /// <summary>Włącza lub wyłącza autostart. Zwraca komunikat błędu albo null.</summary>
    public static string? Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (enabled)
            {
                var cmd = Command ?? throw new InvalidOperationException("Nie można ustalić ścieżki programu.");
                key.SetValue(ValueName, cmd, RegistryValueKind.String);
            }
            else if (key.GetValue(ValueName) != null)
            {
                key.DeleteValue(ValueName, false);
            }
            Log.Info("Autostart", enabled ? "Włączono autostart" : "Wyłączono autostart");
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn("Autostart", "Nie udało się zmienić autostartu", ex);
            return $"Nie udało się zmienić autostartu: {ex.Message}";
        }
    }

    /// <summary>Gdy autostart jest włączony, a program zmienił położenie – poprawia ścieżkę.</summary>
    public static void RefreshPathIfEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (key?.GetValue(ValueName) is string current && Command is { } cmd &&
                !string.Equals(current, cmd, StringComparison.OrdinalIgnoreCase))
                key.SetValue(ValueName, cmd, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            Log.Warn("Autostart", "Nie udało się odświeżyć ścieżki autostartu", ex);
        }
    }
}
