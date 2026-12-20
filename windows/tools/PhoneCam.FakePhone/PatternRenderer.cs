using System.Runtime.InteropServices;

namespace PhoneCam.FakePhone;

/// <summary>Stan sceny dla jednej klatki obrazu testowego.</summary>
internal readonly record struct PatternFrame(
    long FrameIndex,
    double TimeSeconds,
    DateTime WallClock,
    bool IsKey,
    string CameraId,
    double Ev,
    bool Night,
    bool Torch,
    string Awb,
    double Zoom,
    bool Mirror,
    int LabelWidth,
    int LabelHeight,
    int LabelFps,
    double FocusX,
    double FocusY);

/// <summary>
/// Rysuje obraz testowy NV12 (8 bit, zakres limited): przesuwające się ukośne pasy, odbijający się
/// kwadrat, licznik klatek i zegar (cyfry 7-segmentowe), znacznik klatki kluczowej i pasek sekundy.
/// Kolor tła zależy od kamery i balansu bieli, jasność od EV/trybu nocnego/latarki, gęstość pasów od zoomu,
/// a całość jest odbijana przy <c>mirror</c> – widać od razu, że zmiana parametru doszła do "telefonu".
/// </summary>
internal sealed class PatternRenderer
{
    private readonly byte[] _stripes;
    private readonly byte[] _lut = new byte[256];

    public PatternRenderer(int width, int height)
    {
        Width = width;
        Height = height;
        Y = new byte[width * height];
        UV = new byte[width * (height / 2)];
        _stripes = new byte[width + height];
    }

    public int Width { get; }
    public int Height { get; }
    /// <summary>Płaszczyzna Y, Width x Height, wiersze bez wypełnienia.</summary>
    public byte[] Y { get; }
    /// <summary>Płaszczyzna UV przeplatana (NV12), Width bajtów x Height/2 wierszy.</summary>
    public byte[] UV { get; }

    private bool _mirror;

    public void Render(in PatternFrame f)
    {
        int w = Width, h = Height;
        _mirror = f.Mirror;
        BuildLut(f);

        // Tło: ukośne pasy przesuwające się w czasie (120 px/s), okres zależny od zoomu.
        int period = Math.Clamp((int)Math.Round(Math.Max(16, h / 7.5) * f.Zoom), 8, 4096);
        int offset = (int)(f.TimeSeconds * 120) % period;
        byte lo = _lut[52], hi = _lut[112];
        int n = _stripes.Length;
        for (int k = 0; k < n; k++)
        {
            int src = f.Mirror ? (n - 2 - k) : k;
            int m = ((src - offset) % period + period) % period;
            _stripes[k] = m < period / 2 ? hi : lo;
        }
        for (int y = 0; y < h; y++)
        {
            int start = f.Mirror ? h - 1 - y : y;
            _stripes.AsSpan(start, w).CopyTo(Y.AsSpan(y * w, w));
        }

        var (u, v) = BackgroundChroma(f.CameraId, f.Awb);
        ushort uvBg = (ushort)(u | (v << 8));
        for (int y = 0; y < h / 2; y++)
            MemoryMarshal.Cast<byte, ushort>(UV.AsSpan(y * w, w)).Fill(uvBg);

        // Odbijający się kwadrat (czerwony).
        int box = Math.Clamp((int)(h / 5 * Math.Min(f.Zoom, 3)), 8, h - 2);
        double t = f.TimeSeconds;
        int bx = (int)((w - box) * (0.5 + 0.5 * Math.Sin(t * 1.3)));
        int by = (int)((h - box) * (0.5 + 0.5 * Math.Sin(t * 0.9 + 1.0)));
        FillRect(bx, by, box, box, _lut[150], 90, 220);

        // Panel z licznikiem klatek, zegarem i parametrami.
        int big = Math.Max(14, h / 9), mid = Math.Max(10, h / 15), small = Math.Max(8, h / 22);
        int px = Math.Max(4, w / 24), py = Math.Max(4, h / 24);
        string line1 = (f.FrameIndex % 1_000_000).ToString("D6");
        string line2 = f.WallClock.ToString("HH:mm:ss.") + (f.WallClock.Millisecond / 10).ToString("D2");
        string line3 = $"{f.LabelWidth}-{f.LabelHeight}-{f.LabelFps}";
        int panelW = Math.Max(TextWidth(line1, big), Math.Max(TextWidth(line2, mid), TextWidth(line3, small))) + 2 * px / 2;
        int panelH = big + mid + small + 4 * (py / 2);
        FillRect(px - px / 2, py - py / 2, panelW, panelH, 16, 128, 128);
        int ty = py;
        DrawText(line1, px, ty, big, 235);
        ty += big + py / 2;
        DrawText(line2, px, ty, mid, 200);
        ty += mid + py / 2;
        DrawText(line3, px, ty, small, 170);

        // Znacznik klatki kluczowej (zielony w prawym górnym rogu).
        int mark = Math.Max(6, h / 16);
        FillRect(w - mark - px, py, mark, mark, f.IsKey ? (byte)200 : (byte)40, f.IsKey ? (byte)60 : (byte)128, f.IsKey ? (byte)50 : (byte)128);

        // Punkt ostrości z tap_focus (żółta ramka). Współrzędne dotyczą obrazu wysyłanego, czyli już odbitego.
        if (f.FocusX >= 0 && f.FocusY >= 0)
        {
            int fs = Math.Max(12, h / 7), th = Math.Max(2, h / 180);
            double fxImg = f.Mirror ? 1 - f.FocusX : f.FocusX;
            int fx0 = (int)(fxImg * w) - fs / 2, fy0 = (int)(f.FocusY * h) - fs / 2;
            FillRect(fx0, fy0, fs, th, 210, 16, 146);
            FillRect(fx0, fy0 + fs - th, fs, th, 210, 16, 146);
            FillRect(fx0, fy0, th, fs, 210, 16, 146);
            FillRect(fx0 + fs - th, fy0, th, fs, 210, 16, 146);
        }

        // Pasek postępu sekundy na dole (płynność / zacięcia).
        int barH = Math.Max(4, h / 60);
        double frac = f.WallClock.Millisecond / 1000.0;
        FillRect(0, h - barH, w, barH, 16, 128, 128);
        FillRect(0, h - barH, Math.Max(1, (int)(w * frac)), barH, 220, 128, 128);
    }

    private void BuildLut(in PatternFrame f)
    {
        double gain = f.Night ? 0.45 : 1.0;
        double add = f.Ev * 18 + (f.Torch ? 30 : 0);
        for (int i = 0; i < 256; i++)
            _lut[i] = (byte)Math.Clamp((int)Math.Round(16 + (i - 16) * gain + add), 16, 235);
    }

    private static (byte u, byte v) BackgroundChroma(string cameraId, string awb)
    {
        var (u, v) = cameraId switch
        {
            "0" => (150, 112),   // niebieskawe
            "0:2" => (105, 105), // zielonkawe
            "1" => (100, 150),   // pomarańczowe
            _ => (128, 128),
        };
        var (du, dv) = awb switch
        {
            "incandescent" => (22, -18),
            "fluorescent" => (8, -4),
            "warm_fluorescent" => (12, -10),
            "daylight" => (-4, 4),
            "cloudy" => (-10, 10),
            "twilight" => (14, -6),
            "shade" => (-14, 14),
            _ => (0, 0),
        };
        return ((byte)Math.Clamp(u + du, 16, 240), (byte)Math.Clamp(v + dv, 16, 240));
    }

    /// <summary>Prostokąt w luma i chroma (z odbiciem w poziomie przy mirror i przycięciem do klatki).</summary>
    private void FillRect(int x, int y, int rw, int rh, byte yv, byte u, byte v)
    {
        if (_mirror) x = Width - x - rw;
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
        int x1 = Math.Min(Width, x + rw), y1 = Math.Min(Height, y + rh);
        if (x1 <= x0 || y1 <= y0) return;
        for (int yy = y0; yy < y1; yy++) Y.AsSpan(yy * Width + x0, x1 - x0).Fill(yv);
        int cx0 = x0 & ~1, cx1 = (x1 + 1) & ~1;
        if (cx1 > Width) cx1 = Width & ~1;
        ushort uv = (ushort)(u | (v << 8));
        for (int cy = y0 / 2; cy < (y1 + 1) / 2 && cy < Height / 2; cy++)
            MemoryMarshal.Cast<byte, ushort>(UV.AsSpan(cy * Width + cx0, cx1 - cx0)).Fill(uv);
    }

    private void FillLuma(int x, int y, int rw, int rh, byte yv)
    {
        if (_mirror) x = Width - x - rw;
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
        int x1 = Math.Min(Width, x + rw), y1 = Math.Min(Height, y + rh);
        if (x1 <= x0 || y1 <= y0) return;
        for (int yy = y0; yy < y1; yy++) Y.AsSpan(yy * Width + x0, x1 - x0).Fill(yv);
    }

    // ---------------- Cyfry 7-segmentowe ----------------

    // Bity segmentów: a=1, b=2, c=4, d=8, e=16, f=32, g=64.
    private static readonly int[] Glyphs = { 63, 6, 91, 79, 102, 109, 125, 7, 127, 111 };

    private static int Thickness(int dh) => Math.Max(2, dh / 8);

    private static int CharAdvance(char c, int dh)
    {
        int t = Thickness(dh);
        return c is ':' or '.' ? 3 * t : dh / 2 + 2 * t;
    }

    private static int TextWidth(string s, int dh)
    {
        int sum = 0;
        foreach (var c in s) sum += CharAdvance(c, dh);
        return sum;
    }

    private void DrawText(string s, int x, int y, int dh, byte yv)
    {
        foreach (var c in s)
        {
            DrawChar(c, x, y, dh, yv);
            x += CharAdvance(c, dh);
        }
    }

    private void DrawChar(char c, int x, int y, int dh, byte yv)
    {
        int t = Thickness(dh);
        int dw = dh / 2;
        if (c == ':')
        {
            FillLuma(x + t / 2, y + dh / 3 - t / 2, t, t, yv);
            FillLuma(x + t / 2, y + 2 * dh / 3 - t / 2, t, t, yv);
            return;
        }
        if (c == '.')
        {
            FillLuma(x + t / 2, y + dh - t, t, t, yv);
            return;
        }
        int bits = c == '-' ? 64 : c is >= '0' and <= '9' ? Glyphs[c - '0'] : 0;
        int half = dh / 2;
        if ((bits & 1) != 0) FillLuma(x + t, y, dw - 2 * t, t, yv);                       // a
        if ((bits & 2) != 0) FillLuma(x + dw - t, y + t, t, half - t, yv);                 // b
        if ((bits & 4) != 0) FillLuma(x + dw - t, y + half, t, half - t, yv);              // c
        if ((bits & 8) != 0) FillLuma(x + t, y + dh - t, dw - 2 * t, t, yv);               // d
        if ((bits & 16) != 0) FillLuma(x, y + half, t, half - t, yv);                      // e
        if ((bits & 32) != 0) FillLuma(x, y + t, t, half - t, yv);                         // f
        if ((bits & 64) != 0) FillLuma(x + t, y + half - t / 2, dw - 2 * t, t, yv);        // g
    }
}
