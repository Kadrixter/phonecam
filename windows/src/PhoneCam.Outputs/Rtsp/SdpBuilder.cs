using System.Globalization;
using System.Text;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Rtsp;

/// <summary>Opis sesji SDP (RFC 8866) dla odpowiedzi na DESCRIBE.</summary>
public static class SdpBuilder
{
    public const byte VideoPayloadType = 96;
    public const byte AudioPayloadType = 97;
    public const int VideoTrack = 0;
    public const int AudioTrack = 1;

    public static string TrackControl(int track) => $"trackID={track}";

    /// <summary>Buduje SDP: ścieżka wideo (trackID=0) i opcjonalnie audio (trackID=1).</summary>
    public static string Build(VideoStreamConfig video, AudioStreamConfig? audio, string serverAddress, long sessionId)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("v=0\r\n");
        sb.Append(inv, $"o=- {sessionId} 1 IN IP4 {serverAddress}\r\n");
        sb.Append("s=PhoneCam\r\n");
        sb.Append("i=Obraz z telefonu (PhoneCam)\r\n");
        sb.Append("c=IN IP4 0.0.0.0\r\n");
        sb.Append("t=0 0\r\n");
        sb.Append("a=tool:PhoneCam\r\n");
        sb.Append("a=type:broadcast\r\n");
        sb.Append("a=control:*\r\n");
        sb.Append("a=range:npt=0-\r\n");

        sb.Append(inv, $"m=video 0 RTP/AVP {VideoPayloadType}\r\n");
        if (video.Bitrate > 0) sb.Append(inv, $"b=AS:{Math.Max(1, video.Bitrate / 1000)}\r\n");
        if (video.Codec == VideoCodec.H264)
        {
            sb.Append(inv, $"a=rtpmap:{VideoPayloadType} H264/90000\r\n");
            sb.Append(inv, $"a=fmtp:{VideoPayloadType} {H264Fmtp(video.CodecConfig)}\r\n");
        }
        else
        {
            sb.Append(inv, $"a=rtpmap:{VideoPayloadType} H265/90000\r\n");
            sb.Append(inv, $"a=fmtp:{VideoPayloadType} {H265Fmtp(video.CodecConfig)}\r\n");
        }
        if (video.Width > 0 && video.Height > 0)
            sb.Append(inv, $"a=x-dimensions:{video.Width},{video.Height}\r\n");
        if (video.Fps > 0) sb.Append(inv, $"a=framerate:{video.Fps}\r\n");
        sb.Append(inv, $"a=control:{TrackControl(VideoTrack)}\r\n");

        if (audio != null)
        {
            sb.Append(inv, $"m=audio 0 RTP/AVP {AudioPayloadType}\r\n");
            if (audio.Bitrate > 0) sb.Append(inv, $"b=AS:{Math.Max(1, audio.Bitrate / 1000)}\r\n");
            sb.Append(inv, $"a=rtpmap:{AudioPayloadType} MPEG4-GENERIC/{audio.SampleRate}/{audio.Channels}\r\n");
            sb.Append(inv, $"a=fmtp:{AudioPayloadType} {AacFmtp(audio.AudioSpecificConfig)}\r\n");
            sb.Append(inv, $"a=control:{TrackControl(AudioTrack)}\r\n");
        }
        return sb.ToString();
    }

    /// <summary>fmtp H.264 (RFC 6184): packetization-mode=1, profile-level-id z SPS, sprop-parameter-sets.</summary>
    public static string H264Fmtp(byte[] csd)
    {
        var ps = NalTools.ParameterSets(VideoCodec.H264, csd);
        var sps = ps.FirstOrDefault(n => NalTools.H264Type(n[0]) == 7);
        var sb = new StringBuilder("packetization-mode=1");
        if (sps != null) sb.Append(";profile-level-id=").Append(NalTools.H264ProfileLevelId(sps));
        if (ps.Count > 0) sb.Append(";sprop-parameter-sets=").Append(string.Join(",", ps.Select(Convert.ToBase64String)));
        return sb.ToString();
    }

    /// <summary>fmtp H.265 (RFC 7798): profile/tier/level z SPS i sprop-vps/sps/pps.</summary>
    public static string H265Fmtp(byte[] csd)
    {
        var ps = NalTools.ParameterSets(VideoCodec.H265, csd);
        var parts = new List<string>();
        var sps = ps.FirstOrDefault(n => NalTools.H265Type(n[0]) == 33);
        if (sps != null && NalTools.H265ProfileTierLevel(sps) is { } ptl)
        {
            parts.Add($"profile-id={ptl.ProfileId}");
            parts.Add($"tier-flag={ptl.TierFlag}");
            parts.Add($"level-id={ptl.LevelId}");
        }
        void AddSet(string name, int type)
        {
            var list = ps.Where(n => NalTools.H265Type(n[0]) == type).Select(Convert.ToBase64String).ToList();
            if (list.Count > 0) parts.Add($"{name}={string.Join(",", list)}");
        }
        AddSet("sprop-vps", 32);
        AddSet("sprop-sps", 33);
        AddSet("sprop-pps", 34);
        return string.Join(";", parts);
    }

    /// <summary>fmtp AAC (RFC 3640, mpeg4-generic, AAC-hbr) z config = AudioSpecificConfig w hex.</summary>
    public static string AacFmtp(byte[] audioSpecificConfig) =>
        "streamtype=5;profile-level-id=1;mode=AAC-hbr;sizelength=13;indexlength=3;indexdeltalength=3;config="
        + Convert.ToHexString(audioSpecificConfig);
}
