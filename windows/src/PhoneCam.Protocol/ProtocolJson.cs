using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PhoneCam.Protocol;

/// <summary>Wspólne ustawienia JSON protokołu: snake_case, bez nulli, nieznane pola ignorowane.</summary>
public static class ProtocolJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = false,
            // Tolerancja: liczby zapisane jako tekst ("30") też są akceptowane.
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            WriteIndented = false,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };
        o.MakeReadOnly(populateMissingResolver: true);
        return o;
    }

    public static byte[] SerializeToUtf8(object value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), Options);

    public static string Serialize(object value) =>
        JsonSerializer.Serialize(value, value.GetType(), Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8) => JsonSerializer.Deserialize<T>(utf8, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>
    /// Buduje wiadomość z dowolnego obiektu-ciała: najpierw v/type/id/re, potem pola obiektu.
    /// Przydaje się dla wiadomości, których ciało jest modelem (np. capabilities).
    /// </summary>
    public static byte[] BuildMessage(string type, object? body, int? id = null, int? re = null)
    {
        var obj = new JsonObject
        {
            ["v"] = ProtocolConstants.Version,
            ["type"] = type,
        };
        if (id is { } i) obj["id"] = i;
        if (re is { } r) obj["re"] = r;
        if (body != null)
        {
            var node = JsonSerializer.SerializeToNode(body, body.GetType(), Options) as JsonObject
                       ?? throw new ArgumentException("Ciało wiadomości musi być obiektem JSON.", nameof(body));
            foreach (var (key, value) in node.ToList())
            {
                if (key is "v" or "type" or "id" or "re") continue;
                node.Remove(key);
                obj[key] = value;
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(obj, Options);
    }
}
