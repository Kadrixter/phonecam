using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PhoneCam.Core.Settings;

/// <summary>Opcje JSON pliku ustawień: camelCase, wcięcia, bez nulli, nieznane pola ignorowane, enumy jako tekst.</summary>
public static class SettingsJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    internal static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    /// <summary>Obiekt pod ścieżką kluczy (camelCase) albo null, gdy któregoś poziomu brak.</summary>
    internal static JsonObject? GetObject(JsonObject root, params string[] path)
    {
        JsonObject? cur = root;
        foreach (var key in path)
        {
            cur = FindProperty(cur, key) as JsonObject;
            if (cur is null) return null;
        }
        return cur;
    }

    /// <summary>Wartość właściwości z tolerancją wielkości liter (tak jak przy deserializacji).</summary>
    internal static JsonNode? FindProperty(JsonObject obj, string key)
    {
        if (obj.TryGetPropertyValue(key, out var exact)) return exact;
        foreach (var (k, v) in obj)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>Rzeczywista nazwa właściwości w obiekcie (z tolerancją wielkości liter) albo null.</summary>
    internal static string? FindPropertyName(JsonObject obj, string key)
    {
        if (obj.ContainsKey(key)) return key;
        foreach (var (k, _) in obj)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return k;
        return null;
    }
}
