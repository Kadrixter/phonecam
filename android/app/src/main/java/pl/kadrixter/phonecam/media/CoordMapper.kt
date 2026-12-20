package pl.kadrixter.phonecam.media

import kotlin.math.abs
import kotlin.math.atan2
import kotlin.math.cos
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.roundToInt
import kotlin.math.sin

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

    /**
     * Jak [outputToSource], ale z poziomowaniem horyzontu:
     * obraz wynikowy = lustro( poziom( obrót_w_prawo(bufor, rotation) ) ), gdzie poziom() obraca
     * treść o [levelDeg] stopni przeciwnie do ruchu wskazówek zegara i przybliża ją o [levelScale],
     * żeby w rogach nie było pustych miejsc. [outW]x[outH] – wymiary obrazu wynikowego w pikselach
     * (obrót liczony w pikselach, nie we współrzędnych 0..1, żeby nie zniekształcać proporcji).
     */
    fun outputToSourceLeveled(
        u: Float, v: Float, rotation: Int, mirror: Boolean, levelDeg: Float, outW: Int, outH: Int,
    ): Pair<Float, Float> {
        if (levelDeg == 0f || outW <= 0 || outH <= 0) return outputToSource(u, v, rotation, mirror)
        val uu = if (mirror) 1f - u else u
        val x = (uu - 0.5f) * outW
        val y = (v - 0.5f) * outH // y w dół
        val k = levelScale(levelDeg, outW, outH)
        val a = Math.toRadians(levelDeg.toDouble())
        val c = cos(a).toFloat()
        val s = sin(a).toFloat()
        // Odwrotność obrotu treści w lewo o a (w układzie z osią y w dół) i przybliżenia k.
        val qx = (x * c - y * s) / k
        val qy = (x * s + y * c) / k
        return outputToSource(qx / outW + 0.5f, qy / outH + 0.5f, rotation, false)
    }

    /** Przybliżenie potrzebne, żeby obrócony o [deg] obraz [w]x[h] wypełnił całą klatkę [w]x[h]. */
    fun levelScale(deg: Float, w: Int, h: Int): Float {
        val a = Math.toRadians(deg.toDouble())
        val c = abs(cos(a)).toFloat()
        val s = abs(sin(a)).toFloat()
        return max((w * c + h * s) / w, (w * s + h * c) / h).coerceAtLeast(1f)
    }

    /**
     * Przechył telefonu wokół osi ekranu (stopnie, -180..180) z wektora grawitacji w układzie
     * urządzenia: 0 = pionowo (góra telefonu do góry), 90 = góra telefonu w lewo.
     * null, gdy telefon leży prawie płasko i kąt jest niewiarygodny.
     */
    fun deviceRoll(gx: Float, gy: Float): Float? {
        if (hypot(gx, gy) < FLAT_THRESHOLD) return null
        return Math.toDegrees(atan2(gx.toDouble(), gy.toDouble())).toFloat()
    }

    /**
     * Kąt (zgodnie z ruchem wskazówek, -180..180), pod jakim "góra świata" leży w obrazie po obrocie
     * [rotation] – o tyle trzeba obrócić treść w lewo, żeby horyzont był poziomo.
     * Kamera przednia widzi świat w lustrzanym kierunku względem ekranu, stąd odwrócony znak.
     */
    fun levelAngle(deviceRollDeg: Float, sensorOrientation: Int, front: Boolean, rotation: Int): Float {
        val cam = if (front) -deviceRollDeg else deviceRollDeg
        return normalize180(cam + rotation - sensorOrientation)
    }

    fun normalize180(deg: Float): Float {
        var d = deg % 360f
        if (d > 180f) d -= 360f
        if (d <= -180f) d += 360f
        return d
    }

    /** Poniżej tej składowej grawitacji w płaszczyźnie ekranu (m/s², ~15° od poziomu) telefon "leży". */
    const val FLAT_THRESHOLD = 2.5f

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
        levelDeg: Float = 0f, outW: Int = 0, outH: Int = 0,
    ): IntRect {
        val (sx0, sy0) = outputToSourceLeveled(x.coerceIn(0f, 1f), y.coerceIn(0f, 1f), rotation, mirror, levelDeg, outW, outH)
        val sx = sx0.coerceIn(0f, 1f)
        val sy = sy0.coerceIn(0f, 1f)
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
