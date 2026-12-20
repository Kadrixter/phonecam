using System.Buffers.Binary;
using System.Text.Json;

namespace PhoneCam.Protocol;

/// <summary>Błąd formatu danych protokołu (ramka za długa, ucięta, zły JSON). Zawsze kończy połączenie.</summary>
public sealed class ProtocolFormatException : Exception
{
    public ProtocolFormatException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Odebrana wiadomość kontrolna: pola wspólne + surowy JSON do deserializacji na właściwy typ.
/// </summary>
public sealed class ControlEnvelope
{
    private ControlEnvelope(byte[] json, string type, int? id, int? re, int v)
    {
        Json = json;
        Type = type;
        Id = id;
        Re = re;
        V = v;
    }

    public byte[] Json { get; }
    public string Type { get; }
    public int? Id { get; }
    public int? Re { get; }
    public int V { get; }

    /// <summary>PcClock.NowUs w chwili odebrania (ustawiane przez czytającego).</summary>
    public long ReceivedAtUs { get; init; }

    public bool IsError => Type == MessageTypes.Error;

    /// <summary>Deserializuje całość na podany typ (nieznane pola są ignorowane).</summary>
    public T As<T>() where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Json, ProtocolJson.Options)
                   ?? throw new ProtocolFormatException($"Pusta wiadomość '{Type}'.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolFormatException($"Nieprawidłowa wiadomość '{Type}': {ex.Message}", ex);
        }
    }

    /// <summary>Parsuje JSON (obiekt z polem "type"). Rzuca <see cref="ProtocolFormatException"/>.</summary>
    public static ControlEnvelope Parse(byte[] json, long receivedAtUs = 0)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ProtocolFormatException("Wiadomość kontrolna nie jest obiektem JSON.");
            if (!root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
                throw new ProtocolFormatException("Wiadomość kontrolna nie ma pola 'type'.");
            int? id = TryInt(root, "id");
            int? re = TryInt(root, "re");
            int v = TryInt(root, "v") ?? 0;
            return new ControlEnvelope(json, t.GetString()!, id, re, v) { ReceivedAtUs = receivedAtUs };
        }
        catch (JsonException ex)
        {
            throw new ProtocolFormatException($"Nieprawidłowy JSON: {ex.Message}", ex);
        }
    }

    private static int? TryInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) ? i : null;

    public override string ToString() => System.Text.Encoding.UTF8.GetString(Json);
}

/// <summary>Ramki kanału kontrolnego: u32 BE długość + JSON (PROTOCOL.md 2.1).</summary>
public static class ControlFrameCodec
{
    /// <summary>Koduje JSON do ramki (prefiks długości + dane).</summary>
    public static byte[] Encode(ReadOnlySpan<byte> json)
    {
        ValidateLength(json.Length);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)json.Length);
        json.CopyTo(frame.AsSpan(4));
        return frame;
    }

    /// <summary>Serializuje wiadomość i koduje do ramki.</summary>
    public static byte[] Encode(ControlMessage message) => Encode(ProtocolJson.SerializeToUtf8(message));

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> json, CancellationToken ct = default)
    {
        var frame = Encode(json.Span);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteAsync(Stream stream, ControlMessage message, CancellationToken ct = default) =>
        WriteAsync(stream, ProtocolJson.SerializeToUtf8(message), ct);

    /// <summary>
    /// Czyta jedną ramkę i zwraca JSON. Null = czysty koniec strumienia na granicy ramki.
    /// Rzuca <see cref="ProtocolFormatException"/> przy złej długości albo uciętej ramce.
    /// </summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        int got = await ReadFullyAsync(stream, header, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < 4) throw new ProtocolFormatException("Ucięty nagłówek ramki kontrolnej.");
        uint len = BinaryPrimitives.ReadUInt32BigEndian(header);
        ValidateLength(len);
        var json = new byte[len];
        got = await ReadFullyAsync(stream, json, ct).ConfigureAwait(false);
        if (got < len) throw new ProtocolFormatException($"Ucięta ramka kontrolna ({got} z {len} bajtów).");
        return json;
    }

    /// <summary>Czyta ramkę i od razu parsuje ją do koperty.</summary>
    public static async Task<ControlEnvelope?> ReadEnvelopeAsync(Stream stream, CancellationToken ct = default)
    {
        var json = await ReadAsync(stream, ct).ConfigureAwait(false);
        return json == null ? null : ControlEnvelope.Parse(json, PcClock.NowUs);
    }

    private static void ValidateLength(long len)
    {
        if (len == 0) throw new ProtocolFormatException("Ramka kontrolna o długości 0.");
        if (len > ProtocolConstants.MaxControlFrameLength)
            throw new ProtocolFormatException($"Ramka kontrolna za długa: {len} B (limit {ProtocolConstants.MaxControlFrameLength} B).");
    }

    /// <summary>Czyta aż do zapełnienia bufora albo końca strumienia; zwraca liczbę przeczytanych bajtów.</summary>
    internal static async Task<int> ReadFullyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
