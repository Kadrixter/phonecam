using System.Text.Json.Serialization;

namespace PhoneCam.Protocol;

/// <summary>
/// Parametry strumienia (PROTOCOL.md 2.9). Wszystkie pola opcjonalne: w <c>set_params</c>
/// wysyła się tylko zmieniane, w <c>hello_ok</c>/<c>params_ok</c>/<c>params_changed</c> przychodzi pełny obiekt.
/// </summary>
public sealed record StreamParams
{
    public string? CameraId { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public int? Fps { get; init; }
    /// <summary>"h264" albo "h265", patrz <see cref="Codecs"/>.</summary>
    public string? Codec { get; init; }
    /// <summary>bit/s.</summary>
    public int? Bitrate { get; init; }
    /// <summary>Sekundy między klatkami kluczowymi.</summary>
    public double? KeyframeInterval { get; init; }
    /// <summary>"auto", "continuous", "manual", patrz <see cref="AfModes"/>.</summary>
    public string? AfMode { get; init; }
    /// <summary>Dioptrie przy af_mode=manual (0 = nieskończoność).</summary>
    public double? FocusDistance { get; init; }
    public double? Ev { get; init; }
    public bool? ManualExposure { get; init; }
    public int? Iso { get; init; }
    public long? ExposureNs { get; init; }
    /// <summary>Tryb balansu bieli, patrz <see cref="AwbModes"/>.</summary>
    public string? Awb { get; init; }
    public double? Zoom { get; init; }
    public bool? Torch { get; init; }
    public bool? Stabilization { get; init; }
    /// <summary>Poziomowanie horyzontu czujnikiem grawitacji (obraz zawsze prosto, z dynamicznym przycięciem).</summary>
    public bool? HorizonLock { get; init; }
    /// <summary>0/90/180/270, obrót w prawo.</summary>
    public int? Rotation { get; init; }
    public bool? Mirror { get; init; }
    public bool? Audio { get; init; }
    public bool? Hdr { get; init; }
    public bool? Night { get; init; }
    public bool? BatterySaver { get; init; }
    /// <summary>Wygaszanie ekranu telefonu po N s od połączenia, 0 = wyłączone.</summary>
    public int? ScreenOffS { get; init; }
    public bool? Preview { get; init; }

    /// <summary>Pełne parametry domyślne – takie same jak na telefonie (StreamParams.DEFAULT w Androidzie).</summary>
    public static StreamParams Default { get; } = new()
    {
        CameraId = "0",
        Width = 1920,
        Height = 1080,
        Fps = 30,
        Codec = Codecs.H264,
        Bitrate = 8_000_000,
        KeyframeInterval = 1.0,
        AfMode = AfModes.Continuous,
        FocusDistance = 0,
        Ev = 0,
        ManualExposure = false,
        Iso = 400,
        ExposureNs = 16_666_666,
        Awb = AwbModes.Auto,
        Zoom = 1.0,
        Torch = false,
        Stabilization = true,
        HorizonLock = false,
        Rotation = 0,
        Mirror = false,
        Audio = false,
        Hdr = false,
        Night = false,
        BatterySaver = false,
        ScreenOffS = 5,
        Preview = true,
    };

    /// <summary>Nowy obiekt: pola z <paramref name="patch"/> różne od null nadpisują pola tego obiektu.</summary>
    public StreamParams Merge(StreamParams? patch)
    {
        if (patch is null) return this;
        return new StreamParams
        {
            CameraId = patch.CameraId ?? CameraId,
            Width = patch.Width ?? Width,
            Height = patch.Height ?? Height,
            Fps = patch.Fps ?? Fps,
            Codec = patch.Codec ?? Codec,
            Bitrate = patch.Bitrate ?? Bitrate,
            KeyframeInterval = patch.KeyframeInterval ?? KeyframeInterval,
            AfMode = patch.AfMode ?? AfMode,
            FocusDistance = patch.FocusDistance ?? FocusDistance,
            Ev = patch.Ev ?? Ev,
            ManualExposure = patch.ManualExposure ?? ManualExposure,
            Iso = patch.Iso ?? Iso,
            ExposureNs = patch.ExposureNs ?? ExposureNs,
            Awb = patch.Awb ?? Awb,
            Zoom = patch.Zoom ?? Zoom,
            Torch = patch.Torch ?? Torch,
            Stabilization = patch.Stabilization ?? Stabilization,
            HorizonLock = patch.HorizonLock ?? HorizonLock,
            Rotation = patch.Rotation ?? Rotation,
            Mirror = patch.Mirror ?? Mirror,
            Audio = patch.Audio ?? Audio,
            Hdr = patch.Hdr ?? Hdr,
            Night = patch.Night ?? Night,
            BatterySaver = patch.BatterySaver ?? BatterySaver,
            ScreenOffS = patch.ScreenOffS ?? ScreenOffS,
            Preview = patch.Preview ?? Preview,
        };
    }

    /// <summary>True, gdy żadne pole nie jest ustawione (pusty patch).</summary>
    [JsonIgnore] public bool IsEmpty => this == Empty;

    /// <summary>Pusty patch.</summary>
    public static StreamParams Empty { get; } = new();

    /// <summary>
    /// Patch z polami, które w <paramref name="other"/> mają inną (niepustą) wartość niż w tym obiekcie.
    /// </summary>
    public StreamParams DiffTo(StreamParams other) => new()
    {
        CameraId = Pick(CameraId, other.CameraId),
        Width = Pick(Width, other.Width),
        Height = Pick(Height, other.Height),
        Fps = Pick(Fps, other.Fps),
        Codec = Pick(Codec, other.Codec),
        Bitrate = Pick(Bitrate, other.Bitrate),
        KeyframeInterval = Pick(KeyframeInterval, other.KeyframeInterval),
        AfMode = Pick(AfMode, other.AfMode),
        FocusDistance = Pick(FocusDistance, other.FocusDistance),
        Ev = Pick(Ev, other.Ev),
        ManualExposure = Pick(ManualExposure, other.ManualExposure),
        Iso = Pick(Iso, other.Iso),
        ExposureNs = Pick(ExposureNs, other.ExposureNs),
        Awb = Pick(Awb, other.Awb),
        Zoom = Pick(Zoom, other.Zoom),
        Torch = Pick(Torch, other.Torch),
        Stabilization = Pick(Stabilization, other.Stabilization),
        HorizonLock = Pick(HorizonLock, other.HorizonLock),
        Rotation = Pick(Rotation, other.Rotation),
        Mirror = Pick(Mirror, other.Mirror),
        Audio = Pick(Audio, other.Audio),
        Hdr = Pick(Hdr, other.Hdr),
        Night = Pick(Night, other.Night),
        BatterySaver = Pick(BatterySaver, other.BatterySaver),
        ScreenOffS = Pick(ScreenOffS, other.ScreenOffS),
        Preview = Pick(Preview, other.Preview),
    };

    /// <summary>
    /// True, gdy patch zmienia pole wymagające rekonfiguracji kamery i enkodera
    /// (camera_id, width, height, fps, codec, hdr, night – PROTOCOL.md 2.9).
    /// </summary>
    [JsonIgnore]
    public bool RequiresReconfigure =>
        CameraId != null || Width != null || Height != null || Fps != null || Codec != null || Hdr != null || Night != null;

    private static T? Pick<T>(T? mine, T? other) where T : class =>
        other != null && !Equals(mine, other) ? other : null;

    private static T? Pick<T>(T? mine, T? other) where T : struct =>
        other.HasValue && !Equals(mine, other) ? other : null;
}

public static class Codecs
{
    public const string H264 = "h264";
    public const string H265 = "h265";

    public static VideoCodec? Parse(string? name) => name switch
    {
        H264 => VideoCodec.H264,
        H265 => VideoCodec.H265,
        _ => null,
    };

    public static string ToWire(VideoCodec codec) => codec == VideoCodec.H265 ? H265 : H264;
}

public static class AfModes
{
    public const string Auto = "auto";
    public const string Continuous = "continuous";
    public const string Manual = "manual";
}

public static class AwbModes
{
    public const string Auto = "auto";
    public const string Incandescent = "incandescent";
    public const string Fluorescent = "fluorescent";
    public const string WarmFluorescent = "warm_fluorescent";
    public const string Daylight = "daylight";
    public const string Cloudy = "cloudy";
    public const string Twilight = "twilight";
    public const string Shade = "shade";

    public static IReadOnlyList<string> All { get; } =
        new[] { Auto, Incandescent, Fluorescent, WarmFluorescent, Daylight, Cloudy, Twilight, Shade };

    /// <summary>Polska nazwa trybu do UI.</summary>
    public static string Label(string mode) => mode switch
    {
        Auto => "Automatyczny",
        Incandescent => "Żarówka",
        Fluorescent => "Świetlówka",
        WarmFluorescent => "Ciepła świetlówka",
        Daylight => "Światło dzienne",
        Cloudy => "Pochmurno",
        Twilight => "Zmierzch",
        Shade => "Cień",
        _ => mode,
    };
}
