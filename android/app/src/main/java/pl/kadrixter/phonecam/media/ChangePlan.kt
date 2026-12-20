package pl.kadrixter.phonecam.media

import pl.kadrixter.phonecam.protocol.StreamParams

/** Co trzeba zrobić, żeby przejść z jednych parametrów efektywnych na drugie. */
data class ChangePlan(
    /** Pełna rekonfiguracja: nowa sesja kamery i enkoder, nowy VIDEO_CONFIG + klatka kluczowa. */
    val reconfigure: Boolean,
    /** Nowy powtarzany CaptureRequest (AF, ekspozycja, AWB, zoom, latarka, stabilizacja). */
    val request: Boolean,
    val bitrate: Boolean,
    val glTransform: Boolean,
    val preview: Boolean,
    val audio: Boolean,
    /** Włączenie/wyłączenie poziomowania horyzontu (czujnik + transformacja GL). */
    val leveling: Boolean = false,
) {
    companion object {
        /** Czysta funkcja – testowana jednostkowo. [hdr] = aktualny tryb HDR (obraz bez GL). */
        fun between(old: StreamParams, new: StreamParams, hdr: Boolean): ChangePlan {
            val rotChanged = old.rotation != new.rotation || old.mirror != new.mirror
            val parityChanged = ((old.rotation ?: 0) % 180) != ((new.rotation ?: 0) % 180)
            val reconfigure = StreamParams.needsReconfigure(old, new) ||
                old.keyframeInterval != new.keyframeInterval ||
                (rotChanged && (hdr || parityChanged)) ||
                (hdr && old.preview != new.preview)
            val request = !reconfigure && (
                old.afMode != new.afMode || old.focusDistance != new.focusDistance || old.ev != new.ev ||
                    old.manualExposure != new.manualExposure || old.iso != new.iso || old.exposureNs != new.exposureNs ||
                    old.awb != new.awb || old.zoom != new.zoom || old.torch != new.torch ||
                    old.stabilization != new.stabilization
                )
            return ChangePlan(
                reconfigure = reconfigure,
                request = request,
                bitrate = !reconfigure && old.bitrate != new.bitrate,
                glTransform = !reconfigure && rotChanged,
                preview = old.preview != new.preview,
                audio = old.audio != new.audio,
                leveling = !reconfigure && old.horizonLock != new.horizonLock,
            )
        }
    }
}
