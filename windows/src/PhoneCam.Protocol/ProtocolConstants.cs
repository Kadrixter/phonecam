namespace PhoneCam.Protocol;

/// <summary>Stałe protokołu (PROTOCOL.md 1).</summary>
public static class ProtocolConstants
{
    public const int Version = 1;

    public const int ControlTlsPort = 47100;
    public const int VideoTlsPort = 47101;
    public const int DiscoveryUdpPort = 47102;
    public const int ControlLocalPort = 47110;
    public const int VideoLocalPort = 47111;

    /// <summary>Maksymalny rozmiar JSON w ramce kontrolnej (1 MiB).</summary>
    public const int MaxControlFrameLength = 1024 * 1024;

    /// <summary>Maksymalny rozmiar payloadu ramki wideo (16 MiB).</summary>
    public const int MaxVideoPayload = 16 * 1024 * 1024;

    public const int VideoHeaderSize = 13;

    /// <summary>Magiczny prefiks otwarcia kanału wideo (2.7).</summary>
    public static ReadOnlySpan<byte> VideoChannelMagic => "PCV1"u8;

    public const int SessionTokenLength = 16;
    public const int PairingNonceLength = 32;
}

/// <summary>Nazwy typów wiadomości kontrolnych.</summary>
public static class MessageTypes
{
    public const string Hello = "hello";
    public const string HelloOk = "hello_ok";
    public const string PairingRequired = "pairing_required";
    public const string Pair = "pair";
    public const string Error = "error";
    public const string Ok = "ok";
    public const string GetCapabilities = "get_capabilities";
    public const string Capabilities = "capabilities";
    public const string SetParams = "set_params";
    public const string ParamsOk = "params_ok";
    public const string RequestKeyframe = "request_keyframe";
    public const string TapFocus = "tap_focus";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Unpair = "unpair";
    public const string Bye = "bye";
    public const string Event = "event";
    public const string Discover = "discover";
    public const string Announce = "announce";
}

/// <summary>Wartości pola <c>auth</c> w hello_ok (2.5).</summary>
public static class AuthModes
{
    public const string Trusted = "trusted";
    public const string Paired = "paired";
    public const string Local = "local";
}

/// <summary>Wartości pola <c>source</c> w set_params (2.8).</summary>
public static class ParamSources
{
    public const string User = "user";
    public const string Abr = "abr";
    public const string Preset = "preset";
}

/// <summary>Powody w wiadomości bye (2.11).</summary>
public static class ByeReasons
{
    public const string UserStop = "user_stop";
    public const string Replaced = "replaced";
    public const string Shutdown = "shutdown";
    public const string Unpaired = "unpaired";
    /// <summary>PC: użytkownik rozłączył.</summary>
    public const string Disconnect = "disconnect";
    /// <summary>PC: użytkownik anulował parowanie.</summary>
    public const string PairingCancelled = "pairing_cancelled";
}
