using PhoneCam.Protocol;

namespace PhoneCam.App.ViewModels;

/// <summary>
/// Dopasowuje zapamiętane parametry do możliwości bieżącego telefonu (inny telefon / inna kamera):
/// usuwa pola, których telefon nie obsługuje, i przycina wartości do zakresów.
/// </summary>
public static class ParamsSanitizer
{
    public static StreamParams Sanitize(StreamParams saved, Capabilities caps, StreamParams current)
    {
        var p = saved;
        var cam = caps.FindCamera(p.CameraId);
        if (cam == null)
        {
            p = p with { CameraId = null };
            cam = caps.FindCamera(current.CameraId) ?? caps.Cameras.FirstOrDefault();
        }
        if (cam == null) return StreamParams.Empty;

        int w = p.Width ?? current.Width ?? 0, h = p.Height ?? current.Height ?? 0;
        if (!cam.Sizes.Any(s => s.W == w && s.H == h))
        {
            p = p with { Width = null, Height = null, Fps = null };
        }
        else if (p.Fps is { } fps && !cam.FpsFor(w, h).Contains(fps))
        {
            p = p with { Fps = null };
        }
        if (p.Codec != null && !caps.SupportsCodec(p.Codec)) p = p with { Codec = null };
        if (p.Bitrate is { } br) p = p with { Bitrate = Math.Clamp(br, 300_000, 80_000_000) };
        if (p.AfMode != null && !cam.AfModes.Contains(p.AfMode)) p = p with { AfMode = null };
        if (p.AfMode == AfModes.Manual && !cam.SupportsManualFocus) p = p with { AfMode = null, FocusDistance = null };
        if (p.FocusDistance is { } fd) p = p with { FocusDistance = Math.Clamp(fd, 0, Math.Max(0, cam.MinFocusDistance)) };
        if (p.Ev is { } ev) p = p with { Ev = Math.Clamp(ev, cam.EvRange[0], cam.EvRange[1]) };
        if (!cam.ManualSensor) p = p with { ManualExposure = null, Iso = null, ExposureNs = null };
        else
        {
            if (p.Iso is { } iso && cam.IsoRange is { Length: 2 } ir) p = p with { Iso = Math.Clamp(iso, ir[0], ir[1]) };
            if (p.ExposureNs is { } ex && cam.ExposureNsRange is { Length: 2 } er) p = p with { ExposureNs = Math.Clamp(ex, er[0], er[1]) };
        }
        if (p.Awb != null && cam.AwbModes.Count > 0 && !cam.AwbModes.Contains(p.Awb)) p = p with { Awb = null };
        if (p.Zoom is { } z) p = p with { Zoom = Math.Clamp(z, cam.Zoom.Min, Math.Max(cam.Zoom.Min, cam.Zoom.Max)) };
        if (!cam.Flash) p = p with { Torch = null };
        if (!cam.SupportsStabilization) p = p with { Stabilization = null };
        if (!cam.Hdr) p = p with { Hdr = null };
        if (!cam.SupportsNight) p = p with { Night = null };
        if (!caps.Audio.Available) p = p with { Audio = null };
        if (!caps.Features.BatterySaver) p = p with { BatterySaver = null };
        if (!caps.Features.ScreenOff) p = p with { ScreenOffS = null };
        if (!caps.Features.HorizonLock) p = p with { HorizonLock = null };
        if (p.Rotation is { } r && r is not (0 or 90 or 180 or 270)) p = p with { Rotation = null };
        // Latarki nie włączamy automatycznie po ponownym uruchomieniu – mogłaby oślepić.
        p = p with { Torch = null };
        return p;
    }
}
