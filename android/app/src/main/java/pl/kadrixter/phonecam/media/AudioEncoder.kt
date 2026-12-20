package pl.kadrixter.phonecam.media

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaRecorder
import androidx.core.content.ContextCompat
import pl.kadrixter.phonecam.net.Packet
import pl.kadrixter.phonecam.protocol.AudioConfigInfo
import pl.kadrixter.phonecam.protocol.ProtocolJson
import pl.kadrixter.phonecam.protocol.VideoFrameCodec
import pl.kadrixter.phonecam.protocol.VideoFrameType
import pl.kadrixter.phonecam.util.AppLog
import kotlin.concurrent.thread

/**
 * Mikrofon: AudioRecord 48 kHz mono -> AAC-LC (MediaCodec) -> AUDIO_CONFIG/AUDIO_FRAME
 * (PROTOCOL.md 3.4). Timestamp = czas pobrania próbek w zegarze [PhoneClock].
 */
class AudioEncoder(private val context: Context, private val sink: (Packet) -> Unit, private val onError: (String) -> Unit) {
    private val tag = "Audio"
    @Volatile private var running = false
    private var worker: Thread? = null

    fun hasPermission(): Boolean =
        ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED

    fun start() {
        if (running) return
        if (!hasPermission()) {
            onError("Brak zgody na mikrofon")
            return
        }
        running = true
        worker = thread(name = "audio-encoder", isDaemon = true) {
            try {
                loop()
            } catch (e: Exception) {
                AppLog.e(tag, "Błąd kodowania dźwięku", e)
                if (running) onError("Błąd mikrofonu: ${e.message}")
            } finally {
                running = false
            }
        }
    }

    fun stop() {
        running = false
        worker?.join(1500)
        worker = null
    }

    @SuppressLint("MissingPermission")
    private fun createRecord(): AudioRecord {
        val minBuf = AudioRecord.getMinBufferSize(SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        val size = maxOf(minBuf * 2, FRAME_BYTES * 4)
        for (source in listOf(MediaRecorder.AudioSource.CAMCORDER, MediaRecorder.AudioSource.MIC)) {
            val r = AudioRecord(source, SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, size)
            if (r.state == AudioRecord.STATE_INITIALIZED) return r
            r.release()
        }
        throw IllegalStateException("Nie można otworzyć mikrofonu")
    }

    private fun loop() {
        val record = createRecord()
        val codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC)
        try {
            val fmt = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_AAC, SAMPLE_RATE, 1).apply {
                setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC)
                setInteger(MediaFormat.KEY_BIT_RATE, BITRATE)
                setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, FRAME_BYTES * 2)
            }
            codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            codec.start()
            record.startRecording()
            AppLog.i(tag, "Mikrofon włączony (AAC-LC ${BITRATE / 1000} kb/s, $SAMPLE_RATE Hz mono)")
            val info = MediaCodec.BufferInfo()
            var configSent = false
            var lastPts = 0L
            val pcm = ByteArray(FRAME_BYTES)
            while (running) {
                val inIdx = codec.dequeueInputBuffer(10_000)
                if (inIdx >= 0) {
                    val n = record.read(pcm, 0, pcm.size)
                    if (n < 0) throw IllegalStateException("AudioRecord.read zwrócił $n")
                    // Timestamp pierwszej próbki = teraz - długość odczytanego fragmentu.
                    var pts = PhoneClock.nowUs() - n.toLong() / 2 * 1_000_000L / SAMPLE_RATE
                    if (pts <= lastPts) pts = lastPts + 1
                    lastPts = pts
                    val buf = codec.getInputBuffer(inIdx)!!
                    buf.clear()
                    buf.put(pcm, 0, n)
                    codec.queueInputBuffer(inIdx, 0, n, pts, 0)
                }
                while (true) {
                    val outIdx = codec.dequeueOutputBuffer(info, 0)
                    if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        if (!configSent) {
                            codec.outputFormat.getByteBuffer("csd-0")?.let { b ->
                                val asc = ByteArray(b.remaining()).also { b.duplicate().get(it) }
                                sendConfig(asc)
                                configSent = true
                            }
                        }
                        continue
                    }
                    if (outIdx < 0) break
                    val out = codec.getOutputBuffer(outIdx)
                    if (out != null && info.size > 0) {
                        out.position(info.offset)
                        out.limit(info.offset + info.size)
                        val data = ByteArray(info.size).also { out.get(it) }
                        if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                            if (!configSent) {
                                sendConfig(data)
                                configSent = true
                            }
                        } else if (configSent) {
                            sink(Packet(VideoFrameType.AUDIO_FRAME, info.presentationTimeUs, data))
                        }
                    }
                    codec.releaseOutputBuffer(outIdx, false)
                }
            }
        } finally {
            try { record.stop() } catch (_: Exception) {}
            record.release()
            try { codec.stop() } catch (_: Exception) {}
            codec.release()
            AppLog.i(tag, "Mikrofon wyłączony")
        }
    }

    private fun sendConfig(asc: ByteArray) {
        val json = ProtocolJson.encodeToString(AudioConfigInfo.serializer(), AudioConfigInfo("aac", SAMPLE_RATE, 1, BITRATE))
        sink(Packet(VideoFrameType.AUDIO_CONFIG, PhoneClock.nowUs(), VideoFrameCodec.configPayload(json, asc)))
    }

    companion object {
        const val SAMPLE_RATE = 48_000
        const val BITRATE = 128_000
        /** 1024 próbki = jedna ramka AAC. */
        const val FRAME_BYTES = 2048
    }
}
