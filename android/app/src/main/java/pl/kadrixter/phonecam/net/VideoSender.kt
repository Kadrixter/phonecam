package pl.kadrixter.phonecam.net

import pl.kadrixter.phonecam.protocol.VideoFrameCodec
import pl.kadrixter.phonecam.protocol.VideoFrameType
import pl.kadrixter.phonecam.util.AppLog
import java.io.BufferedOutputStream
import java.io.OutputStream
import java.net.Socket
import java.util.ArrayDeque
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.thread
import kotlin.concurrent.withLock

/** Pakiet do wysłania kanałem wideo (PROTOCOL.md 3.1). */
class Packet(val type: Int, val timestampUs: Long, val payload: ByteArray) {
    val isVideo get() = type == VideoFrameType.VIDEO_KEY || type == VideoFrameType.VIDEO_FRAME
    val isConfig get() = type == VideoFrameType.VIDEO_CONFIG || type == VideoFrameType.AUDIO_CONFIG
}

/**
 * Kolejka wysyłkowa z ograniczeniem (liczba pakietów, bajty, opóźnienie). Gdy PC nie nadąża,
 * gubimy klatki niekluczowe aż do następnej kluczowej i prosimy enkoder o keyframe.
 * Czysta logika (bez gniazd) – testowana jednostkowo.
 */
class SendQueue(
    private val maxPackets: Int = 120,
    private val maxBytes: Long = 8L * 1024 * 1024,
    private val maxLagUs: Long = 1_000_000,
    private val requestKeyframe: () -> Unit,
) {
    private val q = ArrayDeque<Packet>()
    private var bytes = 0L
    var waitingForKey = true
        private set
    var dropped = 0L
        private set

    private fun oldestVideoTs(): Long? = q.firstOrNull { it.isVideo }?.timestampUs

    private fun isFull(incoming: Packet): Boolean {
        if (q.size >= maxPackets || bytes + incoming.payload.size > maxBytes) return true
        if (incoming.isVideo) {
            val oldest = oldestVideoTs()
            if (oldest != null && incoming.timestampUs - oldest > maxLagUs) return true
        }
        return false
    }

    private fun removeMedia() {
        val it = q.iterator()
        while (it.hasNext()) {
            val p = it.next()
            if (!p.isConfig) {
                it.remove()
                bytes -= p.payload.size
                if (p.isVideo) dropped++
            }
        }
    }

    private fun push(p: Packet) {
        q.addLast(p)
        bytes += p.payload.size
    }

    /** Zwraca true, gdy pakiet trafił do kolejki. */
    fun offer(p: Packet): Boolean {
        when (p.type) {
            VideoFrameType.VIDEO_CONFIG -> {
                // Nowa konfiguracja: stare klatki są bezużyteczne, czekamy na klatkę kluczową.
                if (isFull(p)) removeMedia()
                waitingForKey = true
                push(p)
                return true
            }
            VideoFrameType.AUDIO_CONFIG, VideoFrameType.END_OF_STREAM -> {
                push(p)
                return true
            }
            VideoFrameType.VIDEO_KEY -> {
                if (isFull(p)) removeMedia()
                waitingForKey = false
                push(p)
                return true
            }
            VideoFrameType.VIDEO_FRAME -> {
                if (waitingForKey) {
                    dropped++
                    return false
                }
                if (isFull(p)) {
                    dropped++
                    waitingForKey = true
                    requestKeyframe()
                    return false
                }
                push(p)
                return true
            }
            else -> {
                if (isFull(p)) return false
                push(p)
                return true
            }
        }
    }

    fun poll(): Packet? {
        val p = q.pollFirst() ?: return null
        bytes -= p.payload.size
        return p
    }

    fun clear() {
        q.clear()
        bytes = 0
    }

    val size get() = q.size

    /** Po dołączeniu nowego odbiorcy – czekamy na klatkę kluczową. */
    fun resetWaitingForKey() {
        waitingForKey = true
    }
}

/**
 * Nadawca kanału wideo: własny wątek piszący do gniazda, HEARTBEAT co 1 s bez klatek,
 * END_OF_STREAM przy zamykaniu (PROTOCOL.md 2.12, 3.1).
 */
class VideoSender(
    private val socket: Socket,
    private val nowUs: () -> Long,
    requestKeyframe: () -> Unit,
    private val onClosed: (VideoSender) -> Unit,
) {
    private val lock = ReentrantLock()
    private val notEmpty = lock.newCondition()
    private var lastKeyRequest = 0L
    private val queue = SendQueue(requestKeyframe = {
        val now = System.currentTimeMillis()
        if (now - lastKeyRequest > 500) {
            lastKeyRequest = now
            requestKeyframe()
        }
    })
    @Volatile private var closed = false
    @Volatile private var closingAfterEos = false
    @Volatile var sentFrames = 0L
        private set
    val droppedFrames: Long get() = lock.withLock { queue.dropped }
    val remote: String = socket.remoteSocketAddress?.toString() ?: "?"

    /** Startuje wątek. [initial] – ostatnie konfiguracje (VIDEO_CONFIG/AUDIO_CONFIG) do wysłania na początek. */
    fun start(initial: List<Packet>) {
        lock.withLock {
            initial.forEach { queue.offer(it) }
            queue.resetWaitingForKey()
        }
        thread(name = "video-sender", isDaemon = true) { runLoop() }
    }

    fun offer(p: Packet) {
        if (closed || closingAfterEos) return
        lock.withLock {
            if (queue.offer(p)) notEmpty.signal()
        }
    }

    /** Wysyła END_OF_STREAM i zamyka gniazdo (najpóźniej po 1 s). */
    fun finish() {
        if (closed || closingAfterEos) return
        lock.withLock {
            queue.clear()
            queue.offer(Packet(VideoFrameType.END_OF_STREAM, nowUs(), ByteArray(0)))
            closingAfterEos = true
            notEmpty.signal()
        }
        thread(name = "video-sender-close", isDaemon = true) {
            Thread.sleep(1000)
            close()
        }
    }

    fun close() {
        if (closed) return
        closed = true
        try {
            socket.close()
        } catch (_: Exception) {
        }
        lock.withLock { notEmpty.signalAll() }
    }

    val isClosed get() = closed

    private fun runLoop() {
        try {
            socket.tcpNoDelay = true
            socket.sendBufferSize = 512 * 1024
        } catch (_: Exception) {
        }
        try {
            val out: OutputStream = BufferedOutputStream(socket.getOutputStream(), 64 * 1024)
            var lastWrite = System.currentTimeMillis()
            while (!closed) {
                var p: Packet? = lock.withLock { queue.poll() }
                if (p == null) {
                    // Flush poza blokadą – wolne gniazdo nie może blokować enkodera.
                    out.flush()
                    p = lock.withLock {
                        if (queue.size == 0 && !closed) notEmpty.await(1000, java.util.concurrent.TimeUnit.MILLISECONDS)
                        queue.poll()
                    }
                }
                if (p == null) {
                    if (System.currentTimeMillis() - lastWrite >= 1000) {
                        out.write(VideoFrameCodec.header(VideoFrameType.HEARTBEAT, nowUs(), 0))
                        out.flush()
                        lastWrite = System.currentTimeMillis()
                    }
                    continue
                }
                out.write(VideoFrameCodec.header(p.type, p.timestampUs, p.payload.size))
                out.write(p.payload)
                lastWrite = System.currentTimeMillis()
                if (p.isVideo) sentFrames++
                if (p.type == VideoFrameType.END_OF_STREAM) {
                    out.flush()
                    break
                }
            }
        } catch (e: Exception) {
            if (!closed) AppLog.i("Video", "Kanał wideo zamknięty: ${e.message}")
        } finally {
            close()
            onClosed(this)
        }
    }
}
