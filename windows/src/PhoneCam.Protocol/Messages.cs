using System.Text.Json.Serialization;

namespace PhoneCam.Protocol;

/// <summary>
/// Baza wiadomości kontrolnych. Kolejność pól w JSON: v, type, id, re, potem pola wiadomości
/// (zgodnie z wektorem testowym PROTOCOL.md 7).
/// </summary>
public abstract class ControlMessage
{
    protected ControlMessage(string type) => Type = type;

    [JsonPropertyOrder(-10)] public int V { get; set; } = ProtocolConstants.Version;
    [JsonPropertyOrder(-9)] public string Type { get; set; }
    [JsonPropertyOrder(-8)] public int? Id { get; set; }
    [JsonPropertyOrder(-7)] public int? Re { get; set; }
}

public sealed class ClientInfo
{
    public string Name { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string Platform { get; set; } = "windows";
    public string Id { get; set; } = "";
}

/// <summary>Opis telefonu z hello_ok / pairing_required.</summary>
public sealed class ServerInfo
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Android { get; set; } = "";
    public int Sdk { get; set; }
    public string AppVersion { get; set; } = "";
    public string Id { get; set; } = "";

    /// <summary>Nazwa do wyświetlenia: nazwa urządzenia albo model.</summary>
    [JsonIgnore] public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name : !string.IsNullOrWhiteSpace(Model) ? Model : Id;
}

public sealed class HelloMessage : ControlMessage
{
    public HelloMessage() : base(MessageTypes.Hello) { }
    public int MinV { get; set; } = ProtocolConstants.Version;
    public int MaxV { get; set; } = ProtocolConstants.Version;
    public ClientInfo Client { get; set; } = new();
}

public sealed class HelloOkMessage : ControlMessage
{
    public HelloOkMessage() : base(MessageTypes.HelloOk) { }
    public ServerInfo Server { get; set; } = new();
    /// <summary>"trusted", "paired" albo "local" (<see cref="AuthModes"/>).</summary>
    public string Auth { get; set; } = "";
    /// <summary>Base64 z 16 bajtów.</summary>
    public string SessionToken { get; set; } = "";
    public StreamParams? Params { get; set; }
    /// <summary>Base64 HMAC, tylko przy auth = "paired".</summary>
    public string? ServerProof { get; set; }
}

public sealed class PairingRequiredMessage : ControlMessage
{
    public PairingRequiredMessage() : base(MessageTypes.PairingRequired) { }
    /// <summary>Base64 z 32 bajtów.</summary>
    public string Nonce { get; set; } = "";
    public ServerInfo Server { get; set; } = new();
}

public sealed class PairMessage : ControlMessage
{
    public PairMessage() : base(MessageTypes.Pair) { }
    public string Proof { get; set; } = "";
}

public sealed class ErrorMessage : ControlMessage
{
    public ErrorMessage() : base(MessageTypes.Error) { }
    public string Code { get; set; } = "";
    public string? Message { get; set; }
    public string? Param { get; set; }
}

public sealed class OkMessage : ControlMessage
{
    public OkMessage() : base(MessageTypes.Ok) { }
}

public sealed class GetCapabilitiesMessage : ControlMessage
{
    public GetCapabilitiesMessage() : base(MessageTypes.GetCapabilities) { }
}

public sealed class SetParamsMessage : ControlMessage
{
    public SetParamsMessage() : base(MessageTypes.SetParams) { }
    public StreamParams Params { get; set; } = StreamParams.Empty;
    public string Source { get; set; } = ParamSources.User;
}

public sealed class ParamsOkMessage : ControlMessage
{
    public ParamsOkMessage() : base(MessageTypes.ParamsOk) { }
    public StreamParams? Applied { get; set; }
    public bool Reconfigured { get; set; }
    public List<string>? Warnings { get; set; }
}

public sealed class RequestKeyframeMessage : ControlMessage
{
    public RequestKeyframeMessage() : base(MessageTypes.RequestKeyframe) { }
}

public sealed class TapFocusMessage : ControlMessage
{
    public TapFocusMessage() : base(MessageTypes.TapFocus) { }
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class PingMessage : ControlMessage
{
    public PingMessage() : base(MessageTypes.Ping) { }
    public long TPc { get; set; }
}

public sealed class PongMessage : ControlMessage
{
    public PongMessage() : base(MessageTypes.Pong) { }
    public long TPc { get; set; }
    public long TPhone { get; set; }
}

public sealed class UnpairMessage : ControlMessage
{
    public UnpairMessage() : base(MessageTypes.Unpair) { }
}

public sealed class ByeMessage : ControlMessage
{
    public ByeMessage() : base(MessageTypes.Bye) { }
    public string? Reason { get; set; }
}

/// <summary>
/// Surowa wiadomość <c>event</c> (2.11) – suma pól wszystkich rodzajów zdarzeń.
/// Typowany obiekt daje <see cref="PhoneEvent.From"/>.
/// </summary>
public sealed class EventMessage : ControlMessage
{
    public EventMessage() : base(MessageTypes.Event) { }
    public string Event { get; set; } = "";
    public string? Status { get; set; }
    public double? BatteryTempC { get; set; }
    public string? Action { get; set; }
    public string? Message { get; set; }
    public StreamParams? Params { get; set; }
    public string? Reason { get; set; }
    public string? Code { get; set; }
    public bool? Recoverable { get; set; }
    public string? State { get; set; }
    public int? Level { get; set; }
    public bool? Charging { get; set; }
    public double? TempC { get; set; }
}

/// <summary>Zapytanie discovery (PROTOCOL.md 4).</summary>
/// <remarks>Nie dziedziczy po <see cref="ControlMessage"/>: w announce pole "id" to tekst (uuid telefonu).</remarks>
public sealed class DiscoverMessage
{
    [JsonPropertyOrder(-10)] public int V { get; set; } = ProtocolConstants.Version;
    [JsonPropertyOrder(-9)] public string Type { get; set; } = MessageTypes.Discover;
    public string Client { get; set; } = "PhoneCam-PC";
}

/// <summary>Odpowiedź telefonu na discovery (PROTOCOL.md 4).</summary>
public sealed class AnnounceMessage
{
    [JsonPropertyOrder(-10)] public int V { get; set; } = ProtocolConstants.Version;
    [JsonPropertyOrder(-9)] public string Type { get; set; } = MessageTypes.Announce;
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Id { get; set; } = "";
    public int ControlPort { get; set; } = ProtocolConstants.ControlTlsPort;
    public int VideoPort { get; set; } = ProtocolConstants.VideoTlsPort;
    public bool Tls { get; set; } = true;
    public string? Fingerprint { get; set; }
    public string? AppVersion { get; set; }
    public bool Busy { get; set; }
}
