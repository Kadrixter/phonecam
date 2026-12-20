using System.Runtime.CompilerServices;

namespace PhoneCam.Media.Cpu;

/// <summary>Opis płaszczyzn obrazu półpłaskiego (NV12 8 bit albo P010 16 bit na próbkę).</summary>
public readonly unsafe struct PlanarImage
{
    public readonly byte* Y;
    public readonly int StrideY;   // w bajtach
    public readonly byte* UV;
    public readonly int StrideUV;  // w bajtach
    public readonly int Width;
    public readonly int Height;
    public readonly bool Is16Bit;  // P010: wartość w 10 starszych bitach słowa 16-bit

    public PlanarImage(byte* y, int strideY, byte* uv, int strideUV, int width, int height, bool is16Bit)
    {
        Y = y; StrideY = strideY; UV = uv; StrideUV = strideUV; Width = width; Height = height; Is16Bit = is16Bit;
    }
}

/// <summary>
/// Operacje CPU na NV12: konwersja kolorów (LUT) i transformacja rotation/mirror.
/// Konwencja transformacji (wspólna z rendererem GPU i mapowaniem kliknięć):
/// obraz wyświetlany = lustro_poziome( obrót_zgodnie_z_zegarem(obraz_zakodowany, rotation) ).
/// </summary>
public static unsafe class Nv12Ops
{
    /// <summary>Wymiary obrazu po transformacji.</summary>
    public static (int Width, int Height) TransformedSize(int width, int height, int rotation)
        => rotation is 90 or 270 ? (height, width) : (width, height);

    /// <summary>
    /// Konwersja kolorów źródła (NV12 lub P010) do NV12 BT.709 limited w buforze docelowym (bez transformacji).
    /// Szerokość i wysokość muszą być parzyste.
    /// </summary>
    public static void ConvertColor(in PlanarImage src, ToneMapLut lut, byte* dstY, int dstStrideY, byte* dstUV, int dstStrideUV)
    {
        int w = src.Width, h = src.Height;
        fixed (byte* lumaLut = lut.Luma)
        fixed (int* gainLut = lut.ChromaGain)
        {
            // Luma
            for (int y = 0; y < h; y++)
            {
                byte* d = dstY + (long)y * dstStrideY;
                if (src.Is16Bit)
                {
                    ushort* s = (ushort*)(src.Y + (long)y * src.StrideY);
                    for (int x = 0; x < w; x++) d[x] = lumaLut[s[x] >> 6];
                }
                else
                {
                    byte* s = src.Y + (long)y * src.StrideY;
                    for (int x = 0; x < w; x++) d[x] = lumaLut[s[x]];
                }
            }

            // Chroma: macierz 2x2 * wzmocnienie zależne od średniej lumy bloku 2x2.
            int center = lut.ChromaCenter;
            long m00 = lut.M00, m01 = lut.M01, m10 = lut.M10, m11 = lut.M11;
            const int shift = ToneMapLut.GainShift + ToneMapLut.MatrixShift;
            const long round = 1L << (shift - 1);
            int cw = w / 2, ch = h / 2;
            for (int cy = 0; cy < ch; cy++)
            {
                byte* d = dstUV + (long)cy * dstStrideUV;
                if (src.Is16Bit)
                {
                    ushort* uv = (ushort*)(src.UV + (long)cy * src.StrideUV);
                    ushort* y0 = (ushort*)(src.Y + (long)(2 * cy) * src.StrideY);
                    ushort* y1 = (ushort*)(src.Y + (long)(2 * cy + 1) * src.StrideY);
                    for (int cx = 0; cx < cw; cx++)
                    {
                        int ya = ((y0[2 * cx] >> 6) + (y0[2 * cx + 1] >> 6) + (y1[2 * cx] >> 6) + (y1[2 * cx + 1] >> 6) + 2) >> 2;
                        long g = gainLut[ya];
                        long cb = (uv[2 * cx] >> 6) - center;
                        long cr = (uv[2 * cx + 1] >> 6) - center;
                        d[2 * cx] = ClampChroma(128 + (int)(((m00 * cb + m01 * cr) * g + round) >> shift));
                        d[2 * cx + 1] = ClampChroma(128 + (int)(((m10 * cb + m11 * cr) * g + round) >> shift));
                    }
                }
                else
                {
                    byte* uv = src.UV + (long)cy * src.StrideUV;
                    byte* y0 = src.Y + (long)(2 * cy) * src.StrideY;
                    byte* y1 = src.Y + (long)(2 * cy + 1) * src.StrideY;
                    for (int cx = 0; cx < cw; cx++)
                    {
                        int ya = (y0[2 * cx] + y0[2 * cx + 1] + y1[2 * cx] + y1[2 * cx + 1] + 2) >> 2;
                        long g = gainLut[ya];
                        long cb = uv[2 * cx] - center;
                        long cr = uv[2 * cx + 1] - center;
                        d[2 * cx] = ClampChroma(128 + (int)(((m00 * cb + m01 * cr) * g + round) >> shift));
                        d[2 * cx + 1] = ClampChroma(128 + (int)(((m10 * cb + m11 * cr) * g + round) >> shift));
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampChroma(int v) => (byte)(v < 16 ? 16 : v > 240 ? 240 : v);

    /// <summary>
    /// Transformacja NV12 8 bit (rotation 0/90/180/270 zgodnie z zegarem, potem lustro poziome)
    /// ze źródła do bufora docelowego o wymiarach <see cref="TransformedSize"/>.
    /// </summary>
    public static void Transform(byte* srcY, int srcStrideY, byte* srcUV, int srcStrideUV, int width, int height,
        int rotation, bool mirror, byte* dstY, int dstStrideY, byte* dstUV, int dstStrideUV)
    {
        TransformPlane(srcY, srcStrideY, width, height, rotation, mirror, dstY, dstStrideY);
        TransformPlane((ushort*)srcUV, srcStrideUV / 2, width / 2, height / 2, rotation, mirror, (ushort*)dstUV, dstStrideUV / 2);
    }

    /// <summary>
    /// Transformacja jednej płaszczyzny (elementy T: bajt lumy albo para UV jako ushort).
    /// Stride w elementach. Adres źródła piksela wyjściowego (X, Y) = baza + X*krokX + Y*krokY.
    /// </summary>
    public static void TransformPlane<T>(T* src, int srcStride, int width, int height, int rotation, bool mirror,
        T* dst, int dstStride) where T : unmanaged
    {
        var (ow, oh) = TransformedSize(width, height, rotation);
        long s = srcStride;
        long baseOff, stepX, stepY;
        switch (rotation)
        {
            case 90:
                if (!mirror) { baseOff = (height - 1) * s; stepX = -s; stepY = 1; }
                else { baseOff = 0; stepX = s; stepY = 1; }
                break;
            case 180:
                if (!mirror) { baseOff = (height - 1) * s + width - 1; stepX = -1; stepY = -s; }
                else { baseOff = (height - 1) * s; stepX = 1; stepY = -s; }
                break;
            case 270:
                if (!mirror) { baseOff = width - 1; stepX = s; stepY = -1; }
                else { baseOff = (height - 1) * s + width - 1; stepX = -s; stepY = -1; }
                break;
            default:
                if (!mirror)
                {
                    // Bez transformacji: kopiowanie wierszy.
                    long rowBytes = (long)width * sizeof(T);
                    for (int y = 0; y < height; y++)
                        Buffer.MemoryCopy(src + y * s, dst + (long)y * dstStride, rowBytes, rowBytes);
                    return;
                }
                baseOff = width - 1; stepX = -1; stepY = s;
                break;
        }

        if (stepX == 1 || stepX == -1)
        {
            // Odczyt wzdłuż wiersza źródła – wystarczy pętla po wierszach.
            for (int y = 0; y < oh; y++)
            {
                T* d = dst + (long)y * dstStride;
                T* p = src + baseOff + y * stepY;
                if (stepX == 1) { long n = (long)ow * sizeof(T); Buffer.MemoryCopy(p, d, n, n); }
                else for (int x = 0; x < ow; x++) d[x] = p[-x];
            }
            return;
        }

        // Obrót 90/270: odczyt w kolumnach – kafelki, żeby nie gubić cache.
        const int tile = 64;
        for (int ty = 0; ty < oh; ty += tile)
        {
            int yEnd = Math.Min(ty + tile, oh);
            for (int tx = 0; tx < ow; tx += tile)
            {
                int xEnd = Math.Min(tx + tile, ow);
                for (int y = ty; y < yEnd; y++)
                {
                    T* d = dst + (long)y * dstStride;
                    T* p = src + baseOff + y * stepY + tx * stepX;
                    for (int x = tx; x < xEnd; x++)
                    {
                        d[x] = *p;
                        p += stepX;
                    }
                }
            }
        }
    }
}
