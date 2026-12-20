using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>Wynik walidacji set_params: pełne parametry + ostrzeżenia albo błąd z nazwą pola.</summary>
internal sealed record ValidationResult(StreamParams? Params, List<string> Warnings, string? ErrorParam, string? ErrorMessage)
{
    public bool IsOk => Params != null;
    public static ValidationResult Ok(StreamParams p, List<string> w) => new(p, w, null, null);
    public static ValidationResult Error(string param, string message) => new(null, new List<string>(), param, message);
}

/// <summary>
/// Walidacja set_params jak na telefonie (port ParamValidation.kt z aplikacji Android): atomowo – albo
/// wszystko się zgadza, albo błąd <c>unsupported_param</c> z nazwą pola i polskim komunikatem.
/// Pola zależne od kamery, których PC nie podał, są dopasowywane do wybranej kamery (z ostrzeżeniem).
/// </summary>
internal static class ParamValidator
{
    private const double Eps = 1e-3;
    public static readonly int[] AllowedFps = { 15, 24, 30, 60, 120 };
    public const int MinBitrate = 100_000;
    public const int MaxBitrate = 100_000_000;

    public static ValidationResult Validate(StreamParams current, StreamParams patch, Capabilities caps)
    {
        // 1. Sprawdzenia niezależne od kamery.
        if (patch.Codec is { } c && caps.FindCodec(c) == null)
            return Err("codec", c == Codecs.H265 ? "Ten telefon nie ma sprzętowego enkodera H.265" : $"Nieznany kodek: {c}");
        if (patch.Bitrate is { } br && (br < MinBitrate || br > MaxBitrate))
            return Err("bitrate", "Bitrate musi być w zakresie 0,1–100 Mb/s");
        if (patch.KeyframeInterval is { } ki && (double.IsNaN(ki) || ki < 0.1 || ki > 10))
            return Err("keyframe_interval", "Odstęp klatek kluczowych musi być w zakresie 0,1–10 s");
        if (patch.Rotation is { } rot && rot is not (0 or 90 or 180 or 270))
            return Err("rotation", "Obrót musi wynosić 0, 90, 180 albo 270 stopni");
        if (patch.Fps is { } fps0 && !AllowedFps.Contains(fps0))
            return Err("fps", "Dozwolone FPS to 15, 24, 30, 60 i 120");
        if (patch.ScreenOffS is { } so && (so < 0 || so > 3600))
            return Err("screen_off_s", "Czas wygaszania musi być w zakresie 0–3600 s");
        if (patch.Audio == true && !caps.Audio.Available)
            return Err("audio", "Mikrofon jest niedostępny (brak zgody albo sprzętu)");
        if (patch.AfMode is { } af0 && af0 is not (AfModes.Auto or AfModes.Continuous or AfModes.Manual))
            return Err("af_mode", $"Nieznany tryb ostrości: {af0}");
        if (patch.Awb is { } awb0 && !AwbModes.All.Contains(awb0))
            return Err("awb", $"Nieznany balans bieli: {awb0}");

        // 2. Kamera docelowa.
        var merged0 = StreamParams.Default.Merge(current).Merge(patch);
        var cam = caps.FindCamera(merged0.CameraId);
        if (cam == null)
        {
            if (patch.CameraId != null) return Err("camera_id", $"Nie ma kamery o id {patch.CameraId}");
            cam = caps.Cameras.FirstOrDefault();
            if (cam == null) return Err("camera_id", "Telefon nie zgłasza żadnej kamery");
        }
        var warnings = new List<string>();
        var p = merged0 with { CameraId = cam.Id };

        // 3. Pola podane przez PC – sprawdzane ściśle względem kamery.
        if ((patch.Width != null || patch.Height != null) && SizeCaps(cam, p.Width, p.Height) == null)
            return Err(patch.Width != null ? "width" : "height", $"Kamera {cam.Label} nie obsługuje rozdzielczości {p.Width}x{p.Height}");
        if (patch.Fps is { } pf)
        {
            var sc = SizeCaps(cam, p.Width, p.Height) ?? ClosestSize(cam, p.Width ?? 1920, p.Height ?? 1080);
            if (sc == null || !sc.Fps.Contains(pf))
                return Err("fps", $"Ta kamera nie obsługuje {pf} FPS w rozdzielczości {sc?.W ?? p.Width}x{sc?.H ?? p.Height}");
        }
        if (patch.AfMode is { } af && !cam.AfModes.Contains(af))
            return Err("af_mode", $"Kamera {cam.Label} nie obsługuje trybu ostrości \"{af}\"");
        if (patch.FocusDistance is { } fd && (fd < 0 || (cam.MinFocusDistance > 0 && fd > cam.MinFocusDistance + Eps)))
            return Err("focus_distance", $"Odległość ostrzenia musi być w zakresie 0–{cam.MinFocusDistance} dioptrii");
        if (patch.Ev is { } ev)
        {
            double lo = cam.EvRange.ElementAtOrDefault(0), hi = cam.EvRange.ElementAtOrDefault(1);
            if (ev < lo - Eps || ev > hi + Eps) return Err("ev", $"Kompensacja ekspozycji musi być w zakresie {lo}..{hi} EV");
        }
        if (patch.ManualExposure == true && !cam.ManualSensor)
            return Err("manual_exposure", $"Kamera {cam.Label} nie obsługuje ręcznej ekspozycji");
        if (cam.ManualSensor)
        {
            if (patch.Iso is { } iso && cam.IsoRange is { Length: 2 } ir && (iso < ir[0] || iso > ir[1]))
                return Err("iso", $"ISO musi być w zakresie {ir[0]}–{ir[1]}");
            if (patch.ExposureNs is { } en && cam.ExposureNsRange is { Length: 2 } er && (en < er[0] || en > er[1]))
                return Err("exposure_ns", "Czas naświetlania poza zakresem kamery");
        }
        if (patch.Awb is { } awb && awb != AwbModes.Auto && !cam.AwbModes.Contains(awb))
            return Err("awb", $"Kamera {cam.Label} nie obsługuje balansu bieli \"{awb}\"");
        if (patch.Zoom is { } z && (z < cam.Zoom.Min - Eps || z > cam.Zoom.Max + Eps))
            return Err("zoom", $"Zoom musi być w zakresie {cam.Zoom.Min}–{cam.Zoom.Max}");
        if (patch.Torch == true && !cam.Flash)
            return Err("torch", $"Kamera {cam.Label} nie ma latarki");
        if (patch.Hdr == true)
        {
            if (!cam.Hdr) return Err("hdr", $"Kamera {cam.Label} nie obsługuje HDR (HLG10)");
            if (patch.Codec == Codecs.H264) return Err("hdr", "HDR wymaga kodeka H.265");
            if (p.Night == true) return Err("hdr", "HDR i tryb nocny nie mogą działać jednocześnie");
        }
        if (patch.Night == true)
        {
            if (!cam.NightExtension && !cam.NightScene) return Err("night", $"Kamera {cam.Label} nie ma trybu nocnego");
            if (p.Hdr == true && patch.Hdr != false) return Err("night", "Tryb nocny i HDR nie mogą działać jednocześnie");
        }
        if (patch.Codec == Codecs.H264 && p.Hdr == true && patch.Hdr == null)
            return Err("codec", "HDR wymaga kodeka H.265 – najpierw wyłącz HDR");

        // 4. HDR wymusza H.265.
        if (p.Hdr == true && p.Codec != Codecs.H265)
        {
            if (!caps.Codecs.Any(x => x.Name == Codecs.H265 && x.Main10)) return Err("hdr", "Brak enkodera HEVC Main10");
            p = p with { Codec = Codecs.H265 };
            warnings.Add("HDR wymaga H.265 – przełączono kodek na H.265");
        }

        // 5. Dopasowanie pól, których PC nie podał, do kamery.
        var (norm, w2) = Normalize(p, cam, caps);
        warnings.AddRange(w2);
        var codec = caps.FindCodec(norm.Codec);
        if (codec != null && !CodecSupportsSize(codec, norm.Width!.Value, norm.Height!.Value))
            return Err(patch.Codec != null ? "codec" : "width", $"Enkoder {norm.Codec} nie obsługuje {norm.Width}x{norm.Height}");
        return ValidationResult.Ok(norm, warnings);
    }

    /// <summary>Dopasowuje pełne parametry do kamery (bez błędów – tylko poprawki z ostrzeżeniami).</summary>
    public static (StreamParams, List<string>) Normalize(StreamParams input, CameraCaps cam, Capabilities caps)
    {
        var w = new List<string>();
        var p = StreamParams.Default.Merge(input) with { CameraId = cam.Id };
        var size = SizeCaps(cam, p.Width, p.Height);
        if (size == null)
        {
            size = ClosestSize(cam, p.Width!.Value, p.Height!.Value);
            if (size != null)
            {
                w.Add($"Rozdzielczość {p.Width}x{p.Height} niedostępna – używam {size.W}x{size.H}");
                p = p with { Width = size.W, Height = size.H };
            }
        }
        if (size != null && !size.Fps.Contains(p.Fps!.Value))
        {
            var f = FpsAtMost(size, p.Fps!.Value);
            if (f != null)
            {
                w.Add($"{p.Fps} FPS niedostępne – używam {f} FPS");
                p = p with { Fps = f };
            }
        }
        if (caps.FindCodec(p.Codec) == null) p = p with { Codec = Codecs.H264 };
        if (!cam.AfModes.Contains(p.AfMode!))
        {
            var af = new[] { AfModes.Continuous, AfModes.Auto, AfModes.Manual }.FirstOrDefault(cam.AfModes.Contains);
            if (af != null) p = p with { AfMode = af };
        }
        if (cam.MinFocusDistance > 0) p = p with { FocusDistance = Math.Clamp(p.FocusDistance!.Value, 0, cam.MinFocusDistance) };
        if (cam.EvStep > 0) p = p with { Ev = RoundEv(p.Ev!.Value, cam) };
        else if (p.Ev != 0) p = p with { Ev = 0 };
        if (!cam.ManualSensor && p.ManualExposure == true)
        {
            w.Add("Ręczna ekspozycja niedostępna w tej kamerze – wyłączono");
            p = p with { ManualExposure = false };
        }
        if (cam.ManualSensor)
        {
            if (cam.IsoRange is { Length: 2 } ir) p = p with { Iso = Math.Clamp(p.Iso!.Value, ir[0], ir[1]) };
            if (cam.ExposureNsRange is { Length: 2 } er) p = p with { ExposureNs = Math.Clamp(p.ExposureNs!.Value, er[0], er[1]) };
        }
        if (p.Awb != AwbModes.Auto && !cam.AwbModes.Contains(p.Awb!)) p = p with { Awb = AwbModes.Auto };
        var zoom = Math.Clamp(p.Zoom!.Value, cam.Zoom.Min, cam.Zoom.Max);
        if (zoom != p.Zoom) p = p with { Zoom = zoom };
        if (p.Torch == true && !cam.Flash)
        {
            w.Add("Ta kamera nie ma latarki – wyłączono");
            p = p with { Torch = false };
        }
        if (p.Stabilization == true && !cam.Ois && !cam.Eis) w.Add("Ta kamera nie ma stabilizacji obrazu");
        if (p.Hdr == true && !cam.Hdr)
        {
            w.Add("Ta kamera nie obsługuje HDR – wyłączono");
            p = p with { Hdr = false };
        }
        if (p.Night == true && !cam.NightExtension && !cam.NightScene)
        {
            w.Add("Ta kamera nie ma trybu nocnego – wyłączono");
            p = p with { Night = false };
        }
        if (p.Audio == true && !caps.Audio.Available) p = p with { Audio = false };
        return (p, w);
    }

    public static SizeCaps? SizeCaps(CameraCaps cam, int? w, int? h) => cam.Sizes.FirstOrDefault(s => s.W == w && s.H == h);

    /// <summary>Najbliższy obsługiwany rozmiar: preferuje tę samą proporcję, potem najmniejszą różnicę pola.</summary>
    public static SizeCaps? ClosestSize(CameraCaps cam, int w, int h)
    {
        if (cam.Sizes.Count == 0) return null;
        double ratio = (double)w / Math.Max(1, h);
        return cam.Sizes.MinBy(s =>
        {
            double r = (double)s.W / s.H;
            double penalty = Math.Abs(r - ratio) < 0.02 ? 0 : 1e12;
            return penalty + Math.Abs((double)s.W * s.H - (double)w * h);
        });
    }

    /// <summary>Największe obsługiwane FPS nie większe niż <paramref name="cap"/>; gdy brak – najmniejsze dostępne.</summary>
    public static int? FpsAtMost(SizeCaps? size, int cap)
    {
        if (size == null || size.Fps.Count == 0) return null;
        var fitting = size.Fps.Where(f => f <= cap).ToList();
        return fitting.Count > 0 ? fitting.Max() : size.Fps.Min();
    }

    public static double RoundEv(double ev, CameraCaps cam)
    {
        if (cam.EvStep <= 0) return 0;
        double lo = cam.EvRange.ElementAtOrDefault(0), hi = cam.EvRange.ElementAtOrDefault(1);
        double r = Math.Round(ev / cam.EvStep) * cam.EvStep;
        return Math.Round(Math.Clamp(r, lo, hi), 4);
    }

    public static bool CodecSupportsSize(CodecCaps c, int w, int h) =>
        Math.Max(w, h) <= Math.Max(c.MaxW, c.MaxH) && Math.Min(w, h) <= Math.Min(c.MaxW, c.MaxH);

    /// <summary>True, gdy zmiana wymaga przebudowy kamery/enkodera (PROTOCOL.md 2.9) albo zmienia wymiary obrazu (obrót).</summary>
    public static bool NeedsReconfigure(StreamParams a, StreamParams b) =>
        a.CameraId != b.CameraId || a.Width != b.Width || a.Height != b.Height || a.Fps != b.Fps || a.Codec != b.Codec ||
        a.Hdr != b.Hdr || a.Night != b.Night || IsPortrait(a.Rotation) != IsPortrait(b.Rotation);

    private static bool IsPortrait(int? rotation) => rotation is 90 or 270;

    private static ValidationResult Err(string param, string message) => ValidationResult.Error(param, message);
}
