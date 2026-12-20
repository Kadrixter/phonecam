using FFmpeg.AutoGen;

namespace PhoneCam.Media;

internal static unsafe class FFmpegUtil
{
    public static readonly int ErrorEagain = ffmpeg.AVERROR(ffmpeg.EAGAIN);

    public static string ErrorText(int err)
    {
        const int size = 256;
        var buf = stackalloc byte[size];
        if (ffmpeg.av_strerror(err, buf, size) < 0) return $"błąd FFmpeg {err}";
        return $"{new string((sbyte*)buf).Trim()} ({err})";
    }

    /// <summary>Kopiuje bajty do bufora zaalokowanego przez av_mallocz (z wymaganym zapasem AV_INPUT_BUFFER_PADDING_SIZE).</summary>
    public static byte* CopyToAvBuffer(ReadOnlySpan<byte> data, out int size)
    {
        size = data.Length;
        var p = (byte*)ffmpeg.av_mallocz((ulong)(data.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
        if (p == null) throw new OutOfMemoryException("av_mallocz");
        data.CopyTo(new Span<byte>(p, data.Length));
        return p;
    }

    public static string PixelFormatName(int fmt)
    {
        var name = ffmpeg.av_get_pix_fmt_name((AVPixelFormat)fmt);
        return name ?? fmt.ToString();
    }
}
