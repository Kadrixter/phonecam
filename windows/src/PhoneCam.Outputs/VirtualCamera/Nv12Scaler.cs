using PhoneCam.Protocol;

namespace PhoneCam.Outputs.VirtualCamera;

/// <summary>
/// Szybkie skalowanie NV12 na CPU (dwuliniowe, stałoprzecinkowe) z zachowaniem proporcji:
/// obraz jest wpisywany w docelową ramkę, a wolne pasy wypełniane czernią (Y=16, UV=128).
/// Tablice współczynników są liczone raz na kombinację rozmiarów. Duże ramki są dzielone na
/// pasy przetwarzane równolegle, żeby nie blokować wątku dekodera dłużej niż kilka ms.
/// Instancja nie jest bezpieczna wątkowo (jeden wątek piszący).
/// </summary>
public sealed class Nv12Scaler
{
    private const byte BlackLuma = 16;
    private const byte NeutralChroma = 128;
    private const int ParallelThresholdPixels = 640 * 360;

    private int _srcW, _srcH, _dstW, _dstH;
    private LetterboxRect _rect;
    private AxisTable _lumaX = AxisTable.Empty, _lumaY = AxisTable.Empty, _chromaX = AxisTable.Empty, _chromaY = AxisTable.Empty;

    /// <summary>Prostokąt obrazu w ramce docelowej (współrzędne parzyste).</summary>
    public readonly record struct LetterboxRect(int X, int Y, int Width, int Height);

    /// <summary>Wylicza prostokąt obrazu src w ramce dst z zachowaniem proporcji (wszystko parzyste).</summary>
    public static LetterboxRect ComputeLetterbox(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(srcWidth), "Wymiary muszą być dodatnie.");

        long crossSrc = (long)srcWidth * dstHeight;
        long crossDst = (long)srcHeight * dstWidth;
        if (crossSrc == crossDst)
            return new LetterboxRect(0, 0, dstWidth, dstHeight);

        if (crossSrc > crossDst)
        {
            // Źródło szersze: pełna szerokość, pasy u góry i u dołu.
            int h = Math.Max(2, (int)((long)dstWidth * srcHeight / srcWidth) & ~1);
            h = Math.Min(h, dstHeight);
            int y = ((dstHeight - h) / 2) & ~1;
            return new LetterboxRect(0, y, dstWidth, h);
        }
        else
        {
            // Źródło węższe: pełna wysokość, pasy po bokach.
            int w = Math.Max(2, (int)((long)dstHeight * srcWidth / srcHeight) & ~1);
            w = Math.Min(w, dstWidth);
            int x = ((dstWidth - w) / 2) & ~1;
            return new LetterboxRect(x, 0, w, dstHeight);
        }
    }

    /// <summary>
    /// Skaluje klatkę do ciasnego bufora NV12 o rozmiarze dstWidth x dstHeight
    /// (Y: dstWidth*dstHeight bajtów, zaraz za nim UV: dstWidth*dstHeight/2).
    /// </summary>
    public unsafe void Scale(DecodedFrame frame, byte* destination, int dstWidth, int dstHeight)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (dstWidth <= 0 || dstHeight <= 0 || (dstWidth & 1) != 0 || (dstHeight & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(dstWidth), "Rozmiar docelowy musi być dodatni i parzysty.");
        ValidateSource(frame);

        Prepare(frame.Width, frame.Height, dstWidth, dstHeight);

        fixed (byte* src = frame.Buffer)
        {
            byte* srcY = src;
            byte* srcUV = src + frame.OffsetUV;
            byte* dstY = destination;
            byte* dstUV = destination + (long)dstWidth * dstHeight;

            FillBars(dstY, dstUV);

            bool identity = _rect.Width == frame.Width && _rect.Height == frame.Height;
            if (identity)
                CopyPlanes(srcY, frame.StrideY, srcUV, frame.StrideUV, dstY, dstUV);
            else
                ScalePlanes(srcY, frame.StrideY, srcUV, frame.StrideUV, dstY, dstUV);
        }
    }

    private static void ValidateSource(DecodedFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentException("Klatka ma nieprawidłowy rozmiar.", nameof(frame));
        int chromaRows = (frame.Height + 1) / 2;
        int chromaBytes = ((frame.Width + 1) / 2) * 2;
        if (frame.StrideY < frame.Width || frame.StrideUV < chromaBytes)
            throw new ArgumentException("Stride klatki jest mniejszy niż jej szerokość.", nameof(frame));
        long lumaEnd = (long)frame.StrideY * (frame.Height - 1) + frame.Width;
        long chromaEnd = frame.OffsetUV + (long)frame.StrideUV * (chromaRows - 1) + chromaBytes;
        if (frame.OffsetUV < 0 || lumaEnd > frame.Buffer.Length || chromaEnd > frame.Buffer.Length)
            throw new ArgumentException("Bufor klatki jest za mały dla podanych wymiarów.", nameof(frame));
    }

    private void Prepare(int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == _srcW && srcH == _srcH && dstW == _dstW && dstH == _dstH)
            return;

        _rect = ComputeLetterbox(srcW, srcH, dstW, dstH);
        _lumaX = AxisTable.Create(srcW, _rect.Width);
        _lumaY = AxisTable.Create(srcH, _rect.Height);
        _chromaX = AxisTable.Create((srcW + 1) / 2, _rect.Width / 2);
        _chromaY = AxisTable.Create((srcH + 1) / 2, _rect.Height / 2);
        (_srcW, _srcH, _dstW, _dstH) = (srcW, srcH, dstW, dstH);
    }

    private unsafe void FillBars(byte* dstY, byte* dstUV)
    {
        var r = _rect;
        if (r.X == 0 && r.Y == 0 && r.Width == _dstW && r.Height == _dstH)
            return;

        // Pasy górny i dolny (całe wiersze).
        for (int y = 0; y < _dstH; y++)
        {
            byte* row = dstY + (long)y * _dstW;
            if (y < r.Y || y >= r.Y + r.Height)
            {
                new Span<byte>(row, _dstW).Fill(BlackLuma);
            }
            else
            {
                if (r.X > 0) new Span<byte>(row, r.X).Fill(BlackLuma);
                int right = _dstW - (r.X + r.Width);
                if (right > 0) new Span<byte>(row + r.X + r.Width, right).Fill(BlackLuma);
            }
        }

        int chromaTop = r.Y / 2, chromaBottom = (r.Y + r.Height) / 2;
        for (int y = 0; y < _dstH / 2; y++)
        {
            byte* row = dstUV + (long)y * _dstW;
            if (y < chromaTop || y >= chromaBottom)
            {
                new Span<byte>(row, _dstW).Fill(NeutralChroma);
            }
            else
            {
                if (r.X > 0) new Span<byte>(row, r.X).Fill(NeutralChroma);
                int right = _dstW - (r.X + r.Width);
                if (right > 0) new Span<byte>(row + r.X + r.Width, right).Fill(NeutralChroma);
            }
        }
    }

    private unsafe void CopyPlanes(byte* srcY, int strideY, byte* srcUV, int strideUV, byte* dstY, byte* dstUV)
    {
        var r = _rect;
        for (int y = 0; y < r.Height; y++)
        {
            Buffer.MemoryCopy(srcY + (long)y * strideY, dstY + (long)(r.Y + y) * _dstW + r.X, r.Width, r.Width);
        }
        int chromaRows = r.Height / 2;
        for (int y = 0; y < chromaRows; y++)
        {
            Buffer.MemoryCopy(srcUV + (long)y * strideUV, dstUV + (long)(r.Y / 2 + y) * _dstW + r.X, r.Width, r.Width);
        }
    }

    private unsafe void ScalePlanes(byte* srcY, int strideY, byte* srcUV, int strideUV, byte* dstY, byte* dstUV)
    {
        var r = _rect;
        nint pSrcY = (nint)srcY, pSrcUV = (nint)srcUV, pDstY = (nint)dstY, pDstUV = (nint)dstUV;
        int dstW = _dstW;
        AxisTable lumaX = _lumaX, lumaY = _lumaY, chromaX = _chromaX, chromaY = _chromaY;

        // Pasma po parzystej liczbie wierszy Y, żeby wiersz chromy należał do jednego pasma.
        int bands = (long)r.Width * r.Height >= ParallelThresholdPixels ? Math.Clamp(Environment.ProcessorCount, 1, 8) : 1;
        int rowsPerBand = ((r.Height / bands) + 1) & ~1;

        void Band(int band)
        {
            int y0 = band * rowsPerBand;
            int y1 = Math.Min(r.Height, y0 + rowsPerBand);
            if (y0 >= y1) return;
            byte* sy = (byte*)pSrcY, suv = (byte*)pSrcUV;
            byte* dy = (byte*)pDstY + (long)r.Y * dstW + r.X;
            byte* duv = (byte*)pDstUV + (long)(r.Y / 2) * dstW + r.X;
            for (int y = y0; y < y1; y++)
                ScaleLumaRow(sy, strideY, lumaX, lumaY, y, dy + (long)y * dstW);
            for (int y = y0 / 2; y < y1 / 2; y++)
                ScaleChromaRow(suv, strideUV, chromaX, chromaY, y, duv + (long)y * dstW);
        }

        if (bands == 1)
            Band(0);
        else
            Parallel.For(0, bands, Band);
    }

    private static unsafe void ScaleLumaRow(byte* src, int stride, AxisTable xs, AxisTable ys, int y, byte* dst)
    {
        byte* top = src + (long)ys.Index0[y] * stride;
        byte* bottom = src + (long)ys.Index1[y] * stride;
        int fy = ys.Fraction[y], ify = 256 - fy;
        int[] i0 = xs.Index0, i1 = xs.Index1, f = xs.Fraction;
        for (int x = 0; x < i0.Length; x++)
        {
            int fx = f[x], ifx = 256 - fx;
            int a = top[i0[x]] * ifx + top[i1[x]] * fx;
            int b = bottom[i0[x]] * ifx + bottom[i1[x]] * fx;
            dst[x] = (byte)((a * ify + b * fy + 32768) >> 16);
        }
    }

    private static unsafe void ScaleChromaRow(byte* src, int stride, AxisTable xs, AxisTable ys, int y, byte* dst)
    {
        byte* top = src + (long)ys.Index0[y] * stride;
        byte* bottom = src + (long)ys.Index1[y] * stride;
        int fy = ys.Fraction[y], ify = 256 - fy;
        int[] i0 = xs.Index0, i1 = xs.Index1, f = xs.Fraction;
        for (int x = 0; x < i0.Length; x++)
        {
            int fx = f[x], ifx = 256 - fx;
            int l = i0[x] * 2, rr = i1[x] * 2;
            int ua = top[l] * ifx + top[rr] * fx;
            int ub = bottom[l] * ifx + bottom[rr] * fx;
            int va = top[l + 1] * ifx + top[rr + 1] * fx;
            int vb = bottom[l + 1] * ifx + bottom[rr + 1] * fx;
            dst[2 * x] = (byte)((ua * ify + ub * fy + 32768) >> 16);
            dst[2 * x + 1] = (byte)((va * ify + vb * fy + 32768) >> 16);
        }
    }

    /// <summary>Dla każdej pozycji docelowej: dwa sąsiednie indeksy źródła i waga (0..255) drugiego.</summary>
    private sealed class AxisTable
    {
        public static readonly AxisTable Empty = new(Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());

        public int[] Index0 { get; }
        public int[] Index1 { get; }
        public int[] Fraction { get; }

        private AxisTable(int[] index0, int[] index1, int[] fraction)
        {
            Index0 = index0;
            Index1 = index1;
            Fraction = fraction;
        }

        public static AxisTable Create(int sourceLength, int destinationLength)
        {
            var index0 = new int[destinationLength];
            var index1 = new int[destinationLength];
            var fraction = new int[destinationLength];
            long maxPos = (long)(sourceLength - 1) << 16;
            for (int i = 0; i < destinationLength; i++)
            {
                // Środek piksela docelowego zrzutowany na źródło: (i + 0.5) * src / dst - 0.5, w formacie 16.16.
                long pos = ((2L * i + 1) * sourceLength << 16) / (2L * destinationLength) - 32768;
                pos = Math.Clamp(pos, 0, maxPos);
                int i0 = (int)(pos >> 16);
                index0[i] = i0;
                index1[i] = Math.Min(i0 + 1, sourceLength - 1);
                fraction[i] = (int)((pos >> 8) & 0xFF);
            }
            return new AxisTable(index0, index1, fraction);
        }
    }
}
