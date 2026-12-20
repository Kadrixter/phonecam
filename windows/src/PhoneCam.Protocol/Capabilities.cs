using System.Text.Json.Serialization;

namespace PhoneCam.Protocol;

/// <summary>Możliwości telefonu (PROTOCOL.md 2.10) – ciało wiadomości <c>capabilities</c>.</summary>
public sealed class Capabilities
{
    public List<CameraCaps> Cameras { get; set; } = new();
    public List<CodecCaps> Codecs { get; set; } = new();
    public AudioCaps Audio { get; set; } = new();
    public FeatureCaps Features { get; set; } = new();

    public CameraCaps? FindCamera(string? id) => id == null ? null : Cameras.FirstOrDefault(c => c.Id == id);

    public CodecCaps? FindCodec(string? name) => name == null ? null : Codecs.FirstOrDefault(c => c.Name == name);

    public bool SupportsCodec(string name) => FindCodec(name) != null;
}

public sealed class CameraCaps
{
    /// <summary>Id do StreamParams.camera_id; dla fizycznych: "&lt;logical&gt;:&lt;physical&gt;".</summary>
    public string Id { get; set; } = "";
    public string LogicalId { get; set; } = "";
    public string? PhysicalId { get; set; }
    /// <summary>"back", "front", "external".</summary>
    public string Facing { get; set; } = "";
    /// <summary>"wide", "ultrawide", "tele" itd.</summary>
    public string Lens { get; set; } = "";
    /// <summary>Etykieta po polsku do UI, np. "Tył – ultrawide".</summary>
    public string Label { get; set; } = "";
    public double FocalLengthMm { get; set; }
    public int SensorOrientation { get; set; }
    public List<SizeCaps> Sizes { get; set; } = new();
    /// <summary>Pary [min, max] z CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES.</summary>
    public List<int[]> FpsRanges { get; set; } = new();
    public ZoomRange Zoom { get; set; } = new();
    public List<string> AfModes { get; set; } = new();
    /// <summary>Dioptrie; 0 = ostrość stała.</summary>
    public double MinFocusDistance { get; set; }
    public bool ManualSensor { get; set; }
    /// <summary>[min, max] albo null, gdy brak ręcznej ekspozycji.</summary>
    public int[]? IsoRange { get; set; }
    public long[]? ExposureNsRange { get; set; }
    public double[] EvRange { get; set; } = { 0, 0 };
    public double EvStep { get; set; }
    public List<string> AwbModes { get; set; } = new();
    public bool Ois { get; set; }
    public bool Eis { get; set; }
    public bool Flash { get; set; }
    public bool Hdr { get; set; }
    public bool NightExtension { get; set; }
    public bool NightScene { get; set; }

    [JsonIgnore] public bool SupportsNight => NightExtension || NightScene;
    [JsonIgnore] public bool SupportsStabilization => Ois || Eis;
    [JsonIgnore] public bool SupportsManualFocus => AfModes.Contains(global::PhoneCam.Protocol.AfModes.Manual) && MinFocusDistance > 0;

    /// <summary>Wartości FPS dostępne dla podanej rozdzielczości (pusta lista, gdy rozdzielczość nieobsługiwana).</summary>
    public IReadOnlyList<int> FpsFor(int width, int height) =>
        Sizes.FirstOrDefault(s => s.W == width && s.H == height)?.Fps ?? (IReadOnlyList<int>)Array.Empty<int>();

    public override string ToString() => string.IsNullOrEmpty(Label) ? Id : Label;
}

public sealed class SizeCaps
{
    public int W { get; set; }
    public int H { get; set; }
    public List<int> Fps { get; set; } = new();

    public override string ToString() => $"{W}x{H}";
}

public sealed class ZoomRange
{
    public double Min { get; set; } = 1.0;
    public double Max { get; set; } = 1.0;
}

public sealed class CodecCaps
{
    public string Name { get; set; } = "";
    public int MaxW { get; set; }
    public int MaxH { get; set; }
    public bool Hw { get; set; }
    public bool Main10 { get; set; }
}

public sealed class AudioCaps
{
    public bool Available { get; set; }
    public List<string> Codecs { get; set; } = new();
}

public sealed class FeatureCaps
{
    public bool ScreenOff { get; set; } = true;
    public bool Thermal { get; set; } = true;
    public bool BatterySaver { get; set; } = true;
    public bool TapFocus { get; set; } = true;
    /// <summary>Telefon ma czujnik grawitacji/akcelerometr – można włączyć poziomowanie horyzontu.</summary>
    public bool HorizonLock { get; set; }
}
