package pl.kadrixter.phonecam.media

import kotlin.math.roundToInt

/** Prostokąt w pikselach (własny typ, żeby logika była testowalna na JVM). */
data class IntRect(val left: Int, val top: Int, val right: Int, val bottom: Int) {
    val width get() = right - left
    val height get() = bottom - top
}

/**
 * Przeliczenia współrzędnych: obraz wysyłany (po obrocie i lustrze) <-> bufor kamery
 * (orientacja sensora) <-> tablica aktywna sensora. Używane przez potok GL (tekstury)
 * i przez tap-to-focus (regiony AF/AE).
 */
object CoordMapper {
    /**
     * Punkt (u, v) obrazu wynikowego (0..1, v=0 u góry) -> punkt bufora kamery (0..1, y=0 u góry).
     * Obraz wynikowy = lustro( obrót_w_prawo(bufor, rotation) ).
     */
    fun outputToSource(u: Float, v: Float, rotation: Int, mirror: Boolean): Pair<Float, Float> {
        val uu = if (mirror) 1f - u else u
        return when (((rotation % 360) + 360) % 360) {
            90 -> v to (1f - uu)
            180 -> (1f - uu) to (1f - v)
            270 -> (1f - v) to uu
            else -> uu to v
        }
    }

    /** Wymiary zakodowanego obrazu: przy 90/270 zamiana szerokości z wysokością. */
    fun encodedSize(w: Int, h: Int, rotation: Int): Pair<Int, Int> =
        if (rotation == 90 || rotation == 270) h to w else w to h

    /** Obszar tablicy aktywnej odpowiadający zoomowi przez SCALER_CROP_REGION (wyśrodkowany). */
    fun cropForZoom(activeW: Int, activeH: Int, zoom: Float): IntRect {
        val z = zoom.coerceAtLeast(1f)
        val w = (activeW / z).roundToInt().coerceIn(1, activeW)
        val h = (activeH / z).roundToInt().coerceIn(1, activeH)
        val l = (activeW - w) / 2
        val t = (activeH - h) / 2
        return IntRect(l, t, l + w, t + h)
    }

    /**
     * Fragment [crop] faktycznie widoczny w strumieniu o proporcjach streamW:streamH
     * (kamera przycina wyśrodkowanie do proporcji strumienia).
     */
    fun visibleRegion(crop: IntRect, streamW: Int, streamH: Int): IntRect {
        val aspect = streamW.toFloat() / streamH
        val cropAspect = crop.width.toFloat() / crop.height
        return if (cropAspect > aspect) {
            val w = (crop.height * aspect).roundToInt()
            val l = crop.left + (crop.width - w) / 2
            IntRect(l, crop.top, l + w, crop.bottom)
        } else {
            val h = (crop.width / aspect).roundToInt()
            val t = crop.top + (crop.height - h) / 2
            IntRect(crop.left, t, crop.right, t + h)
        }
    }

    /**
     * Punkt kliknięty na PC (x, y w obrazie wysyłanym) -> prostokąt pomiarowy w tablicy aktywnej
     * (współrzędne 0..activeW/H). [crop] – aktualny obszar zoomu (przy CONTROL_ZOOM_RATIO pełna tablica).
     * [sizeFraction] – bok prostokąta jako ułamek widocznego obszaru.
     */
    fun tapToMeteringRect(
        x: Float, y: Float, rotation: Int, mirror: Boolean,
        crop: IntRect, streamW: Int, streamH: Int, activeW: Int, activeH: Int,
        sizeFraction: Float = 0.12f,
    ): IntRect {
        val (sx, sy) = outputToSource(x.coerceIn(0f, 1f), y.coerceIn(0f, 1f), rotation, mirror)
        val vis = visibleRegion(crop, streamW, streamH)
        val cx = vis.left + sx * vis.width
        val cy = vis.top + sy * vis.height
        val half = (minOf(vis.width, vis.height) * sizeFraction / 2f).coerceAtLeast(8f)
        val l = (cx - half).roundToInt().coerceIn(0, activeW - 1)
        val t = (cy - half).roundToInt().coerceIn(0, activeH - 1)
        val r = (cx + half).roundToInt().coerceIn(l + 1, activeW)
        val b = (cy + half).roundToInt().coerceIn(t + 1, activeH)
        return IntRect(l, t, r, b)
    }
}
