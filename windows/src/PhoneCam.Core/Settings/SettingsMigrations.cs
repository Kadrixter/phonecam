using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneCam.Core.Settings;

/// <summary>
/// Migracje pliku ustawień między wersjami schematu, wykonywane na drzewie <see cref="JsonObject"/>
/// przed deserializacją. Dodanie wersji 2: podnieść <see cref="AppSettings.CurrentSchemaVersion"/>
/// do 2 i dopisać do <see cref="Steps"/> metodę <c>MigrateV1ToV2</c> (Steps[n] przenosi plik z wersji n do n+1).
/// </summary>
internal static class SettingsMigrations
{
    private const string Tag = "Settings";
    internal const string VersionKey = "schemaVersion";

    /// <summary>Kroki migracji: element o indeksie n przenosi plik z wersji n do n+1.</summary>
    private static readonly Action<JsonObject>[] Steps =
    {
        MigrateV0ToV1,
    };

    static SettingsMigrations()
    {
        if (Steps.Length != AppSettings.CurrentSchemaVersion)
            throw new InvalidOperationException("Liczba kroków migracji ustawień nie zgadza się z CurrentSchemaVersion.");
    }

    /// <summary>Wersja schematu zapisana w pliku; brak pola albo niepoprawna wartość = 0.</summary>
    public static int ReadVersion(JsonObject root)
    {
        var node = SettingsJson.FindProperty(root, VersionKey);
        if (node is not JsonValue v) return 0;
        try
        {
            return v.GetValueKind() switch
            {
                JsonValueKind.Number when v.TryGetValue<int>(out var n) => Math.Max(0, n),
                JsonValueKind.Number => (int)Math.Clamp(v.GetValue<double>(), 0, int.MaxValue),
                JsonValueKind.String when int.TryParse(v.GetValue<string>(), out var s) => Math.Max(0, s),
                _ => 0,
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Doprowadza drzewo do bieżącej wersji schematu. Zwraca wersję odczytaną z pliku.
    /// Wersja nowsza niż obsługiwana: drzewo zostaje bez zmian (wczytane zostaną znane pola), z ostrzeżeniem w logu.
    /// </summary>
    public static int Migrate(JsonObject root)
    {
        var version = ReadVersion(root);
        if (version > AppSettings.CurrentSchemaVersion)
        {
            Log.Warn(Tag, $"Plik ustawień ma nowszą wersję schematu ({version}) niż obsługiwana ({AppSettings.CurrentSchemaVersion}) – wczytano znane pola.");
            return version;
        }
        for (var v = version; v < AppSettings.CurrentSchemaVersion; v++)
        {
            Steps[v](root);
            SetVersion(root, v + 1);
            Log.Info(Tag, $"Zmigrowano ustawienia z wersji {v} do {v + 1}.");
        }
        return version;
    }

    private static void SetVersion(JsonObject root, int version)
    {
        var existing = SettingsJson.FindPropertyName(root, VersionKey);
        if (existing != null && existing != VersionKey) root.Remove(existing);
        root[VersionKey] = version;
    }

    /// <summary>
    /// Wersja 0 = pliki bez pola schemaVersion (wersje deweloperskie sprzed wersjonowania).
    /// Układ pól jest taki sam jak w wersji 1; jedyna różnica to dopisanie numeru wersji, a nieobecne
    /// sekcje uzupełnia później <see cref="AppSettings.Normalize"/>.
    /// </summary>
    private static void MigrateV0ToV1(JsonObject root)
    {
        // Wartości null w sekcjach głównych zamieniamy na brak pola, żeby deserializacja zostawiła domyślne obiekty.
        foreach (var key in root.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
            root.Remove(key);
    }
}
