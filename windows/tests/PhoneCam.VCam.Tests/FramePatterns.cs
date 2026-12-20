using PhoneCam.Protocol;

namespace PhoneCam.VCam.Tests;

/// <summary>Generatory testowych klatek NV12.</summary>
internal static class FramePatterns
{
    /// <summary>
    /// Klatka z deterministycznym, "ostrym" wzorem (każdy piksel inny) i opcjonalnym
    /// zapasem w stride – do testów dokładnego przenoszenia danych.
    /// </summary>
    public static DecodedFrame Checker(int width, int height, int stridePadding = 0, int seed = 0)
    {
        int strideY = width + stridePadding;
        int strideUV = width + stridePadding;
        int offsetUV = strideY * height;
        var buffer = new byte[offsetUV + strideUV * (height / 2)];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                buffer[y * strideY + x] = (byte)(16 + ((x * 7 + y * 13 + seed) % 220));
        for (int y = 0; y < height / 2; y++)
            for (int x = 0; x < width; x += 2)
            {
                buffer[offsetUV + y * strideUV + x] = (byte)(40 + ((x + y * 3 + seed) % 170));
                buffer[offsetUV + y * strideUV + x + 1] = (byte)(200 - ((x * 2 + y + seed) % 150));
            }
        return new DecodedFrame
        {
            Width = width,
            Height = height,
            StrideY = strideY,
            StrideUV = strideUV,
            OffsetUV = offsetUV,
            Buffer = buffer,
            TimestampUs = 123_456,
            PcTimeUs = 0,
        };
    }

    /// <summary>Gładki gradient poziomy w Y (16..235), stała chroma – do testów skalowania.</summary>
    public static DecodedFrame Gradient(int width, int height)
    {
        int offsetUV = width * height;
        var buffer = new byte[offsetUV + width * height / 2];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                buffer[y * width + x] = (byte)(16 + x * 219 / (width - 1));
        for (int i = offsetUV; i < buffer.Length; i += 2)
        {
            buffer[i] = 100;
            buffer[i + 1] = 160;
        }
        return new DecodedFrame
        {
            Width = width,
            Height = height,
            StrideY = width,
            StrideUV = width,
            OffsetUV = offsetUV,
            Buffer = buffer,
        };
    }

    /// <summary>Ciasna kopia klatki (bez zapasu stride) – układ taki jak w pamięci współdzielonej.</summary>
    public static byte[] Tight(DecodedFrame frame)
    {
        var result = new byte[frame.Width * frame.Height * 3 / 2];
        for (int y = 0; y < frame.Height; y++)
            Array.Copy(frame.Buffer, y * frame.StrideY, result, y * frame.Width, frame.Width);
        int luma = frame.Width * frame.Height;
        for (int y = 0; y < frame.Height / 2; y++)
            Array.Copy(frame.Buffer, frame.OffsetUV + y * frame.StrideUV, result, luma + y * frame.Width, frame.Width);
        return result;
    }
}
