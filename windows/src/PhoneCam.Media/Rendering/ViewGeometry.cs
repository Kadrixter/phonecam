namespace PhoneCam.Media.Rendering;

/// <summary>Prostokąt w pikselach (lewy, górny, prawy, dolny – prawy/dolny wyłącznie).</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Geometria podglądu: letterbox z zachowaniem proporcji i mapowanie kliknięć na współrzędne
/// obrazu wysłanego przez telefon (przed transformacją rotation/mirror robioną na PC).
/// </summary>
public static class ViewGeometry
{
    /// <summary>Prostokąt docelowy obrazu o wymiarach (po transformacji) contentW x contentH wpisanego w widok.</summary>
    public static PixelRect FitRect(int viewW, int viewH, int contentW, int contentH)
    {
        if (viewW <= 0 || viewH <= 0 || contentW <= 0 || contentH <= 0) return new PixelRect(0, 0, 0, 0);
        double scale = Math.Min((double)viewW / contentW, (double)viewH / contentH);
        int w = Math.Max(1, (int)Math.Round(contentW * scale));
        int h = Math.Max(1, (int)Math.Round(contentH * scale));
        w = Math.Min(w, viewW);
        h = Math.Min(h, viewH);
        int x = (viewW - w) / 2;
        int y = (viewH - h) / 2;
        return new PixelRect(x, y, x + w, y + h);
    }

    /// <summary>
    /// Mapuje punkt widoku (piksele) na znormalizowane 0..1 współrzędne obrazu zakodowanego przez telefon.
    /// Zwraca false, gdy punkt jest poza obrazem (w pasach letterboxu).
    /// Wyświetlany obraz = lustro_poziome(obrót_cw(zakodowany, rotation)).
    /// </summary>
    public static bool TryMapViewToSource(double px, double py, int viewW, int viewH, int encodedW, int encodedH,
        int rotation, bool mirror, out double sx, out double sy)
    {
        sx = sy = 0;
        var (dw, dh) = rotation is 90 or 270 ? (encodedH, encodedW) : (encodedW, encodedH);
        var r = FitRect(viewW, viewH, dw, dh);
        if (r.Width <= 0 || r.Height <= 0) return false;
        double u = (px - r.Left) / r.Width;
        double v = (py - r.Top) / r.Height;
        if (u < 0 || u > 1 || v < 0 || v > 1) return false;
        (sx, sy) = DisplayToSource(u, v, rotation, mirror);
        return true;
    }

    /// <summary>Odwrotność transformacji wyświetlania: (u, v) obrazu na ekranie -> (x, y) obrazu zakodowanego.</summary>
    public static (double X, double Y) DisplayToSource(double u, double v, int rotation, bool mirror)
    {
        if (mirror) u = 1 - u;
        return rotation switch
        {
            90 => (v, 1 - u),
            180 => (1 - u, 1 - v),
            270 => (1 - v, u),
            _ => (u, v),
        };
    }

    /// <summary>Transformacja wyświetlania: (x, y) obrazu zakodowanego -> (u, v) na ekranie.</summary>
    public static (double U, double V) SourceToDisplay(double x, double y, int rotation, bool mirror)
    {
        var (u, v) = rotation switch
        {
            90 => (1 - y, x),
            180 => (1 - x, 1 - y),
            270 => (y, 1 - x),
            _ => (x, y),
        };
        if (mirror) u = 1 - u;
        return (u, v);
    }

    /// <summary>Normalizuje kąt z VIDEO_CONFIG do 0/90/180/270.</summary>
    public static int NormalizeRotation(int rotation)
    {
        int r = ((rotation % 360) + 360) % 360;
        return (r + 45) / 90 * 90 % 360;
    }
}
