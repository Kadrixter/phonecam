using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PhoneCam.Core.Security;

namespace PhoneCam.Core.Settings;

/// <summary>
/// Odczyt i zapis <see cref="AppSettings"/>. Odczyt nigdy nie rzuca (w razie problemu – ustawienia domyślne),
/// zapis jest atomowy i bezpieczny wątkowo. Hasła (RTSP, SRT) trafiają do pliku zaszyfrowane DPAPI
/// (bieżący użytkownik) jako "dpapi:&lt;base64&gt;"; jawny tekst bez prefiksu też jest akceptowany przy odczycie.
/// </summary>
public sealed class SettingsStore
{
    private const string Tag = "Settings";
    internal const string DpapiPrefix = "dpapi:";
    private static readonly byte[] DpapiEntropy = "PhoneCam.Settings.v1"u8.ToArray();

    /// <summary>Pola z sekretami: ścieżka obiektu (camelCase) i nazwa pola.</summary>
    private static readonly (string[] Path, string Field)[] SecretFields =
    {
        (new[] { "outputs", "rtsp" }, "password"),
        (new[] { "outputs", "srt" }, "passphrase"),
    };

    private readonly object _lock = new();

    public SettingsStore(string? path = null)
    {
        Path = System.IO.Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? DefaultPath : path);
    }

    /// <summary>%APPDATA%\PhoneCam\settings.json.</summary>
    public static string DefaultPath { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneCam", "settings.json");

    public string Path { get; }

    /// <summary>Komunikat po polsku z ostatniego <see cref="Load"/>, gdy plik był uszkodzony lub nieczytelny; null gdy OK.</summary>
    public string? LastLoadError { get; private set; }

    /// <summary>
    /// Wczytuje ustawienia. Brak pliku: domyślne. Uszkodzony plik: kopia "settings.json.bad-RRRRMMDD-GGMMSS",
    /// domyślne ustawienia i komunikat w <see cref="LastLoadError"/>. Zawsze migruje i normalizuje.
    /// </summary>
    public AppSettings Load()
    {
        lock (_lock)
        {
            LastLoadError = null;
            try
            {
                return LoadCore();
            }
            catch (Exception ex)
            {
                LastLoadError = $"Nie udało się wczytać ustawień: {ex.Message}. Użyto ustawień domyślnych.";
                Log.Error(Tag, "Nieoczekiwany błąd wczytywania ustawień.", ex);
                return Defaults();
            }
        }
    }

    /// <summary>Zapisuje ustawienia atomowo. Nie rzuca; przy błędzie zwraca false i komunikat po polsku.</summary>
    public bool TrySave(AppSettings settings, out string? error)
    {
        if (settings is null)
        {
            error = "Brak ustawień do zapisania.";
            return false;
        }
        lock (_lock)
        {
            try
            {
                if (JsonSerializer.SerializeToNode(settings, SettingsJson.Options) is not JsonObject root)
                    throw new InvalidOperationException("Serializacja ustawień nie dała obiektu JSON.");
                ProtectSecrets(root);
                AtomicFile.WriteAllText(Path, root.ToJsonString(SettingsJson.Options));
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Nie udało się zapisać ustawień ({Path}): {ex.Message}";
                Log.Warn(Tag, error, ex);
                return false;
            }
        }
    }

    private AppSettings LoadCore()
    {
        if (!File.Exists(Path)) return Defaults();

        string text;
        try
        {
            text = File.ReadAllText(Path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastLoadError = $"Nie udało się odczytać pliku ustawień: {ex.Message}. Użyto ustawień domyślnych.";
            Log.Warn(Tag, LastLoadError, ex);
            return Defaults();
        }

        AppSettings? settings;
        try
        {
            if (JsonNode.Parse(text, documentOptions: SettingsJson.DocumentOptions) is not JsonObject root)
                throw new JsonException("Plik nie zawiera obiektu JSON.");
            SettingsMigrations.Migrate(root);
            UnprotectSecrets(root);
            settings = root.Deserialize<AppSettings>(SettingsJson.Options);
            if (settings is null) throw new JsonException("Plik nie zawiera obiektu JSON.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            var backup = BackupCorrupted();
            LastLoadError = backup != null
                ? $"Plik ustawień był uszkodzony ({ex.Message}). Przywrócono ustawienia domyślne, a kopię zapisano jako {System.IO.Path.GetFileName(backup)}."
                : $"Plik ustawień był uszkodzony ({ex.Message}). Przywrócono ustawienia domyślne (nie udało się zrobić kopii).";
            Log.Warn(Tag, LastLoadError);
            return Defaults();
        }

        settings.Normalize();
        return settings;
    }

    private static AppSettings Defaults()
    {
        var s = new AppSettings();
        s.Normalize();
        return s;
    }

    /// <summary>Kopiuje uszkodzony plik obok (nazwa z datą). Zwraca ścieżkę kopii albo null.</summary>
    private string? BackupCorrupted()
    {
        try
        {
            var baseName = $"{Path}.bad-{DateTime.Now:yyyyMMdd-HHmmss}";
            var target = baseName;
            for (var i = 1; File.Exists(target); i++) target = $"{baseName}-{i}";
            File.Copy(Path, target);
            return target;
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, "Nie udało się skopiować uszkodzonego pliku ustawień.", ex);
            return null;
        }
    }

    private static void ProtectSecrets(JsonObject root)
    {
        foreach (var (path, field) in SecretFields)
        {
            var obj = SettingsJson.GetObject(root, path);
            if (obj?[field] is JsonValue v && v.TryGetValue<string>(out var plain) && plain.Length > 0)
                obj[field] = Protect(plain);
        }
    }

    private static void UnprotectSecrets(JsonObject root)
    {
        foreach (var (path, field) in SecretFields)
        {
            var obj = SettingsJson.GetObject(root, path);
            if (obj is null) continue;
            var name = SettingsJson.FindPropertyName(obj, field);
            if (name != null && obj[name] is JsonValue v && v.TryGetValue<string>(out var stored))
                obj[name] = Unprotect(stored, string.Join(".", path) + "." + field);
        }
    }

    internal static string Protect(string plain) =>
        DpapiPrefix + Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), DpapiEntropy, DataProtectionScope.CurrentUser));

    /// <summary>Odszyfrowuje "dpapi:..."; jawny tekst zwraca bez zmian; błąd (np. inny użytkownik) = "" i ostrzeżenie.</summary>
    internal static string Unprotect(string stored, string fieldName)
    {
        if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return stored;
        try
        {
            var data = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, DpapiEntropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            Log.Warn(Tag, $"Nie udało się odszyfrować pola {fieldName} (inny użytkownik lub komputer?) – pole wyczyszczone.", ex);
            return "";
        }
    }
}
