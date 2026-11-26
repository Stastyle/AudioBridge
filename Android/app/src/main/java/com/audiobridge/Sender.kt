package com.audiobridge

import android.annotation.SuppressLint
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.net.ConnectException
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Phone → PC. Captures what apps on this phone are playing (music, videos, games) through
 * MediaProjection and streams it, encrypted, to the PC over TCP.
 *
 * Capture starts once and keeps running; the connection to the PC is retried every couple of
 * seconds until [stop], so the PC can come and go without asking the user for consent again.
 *
 * The microphone is never recorded: only app playback with usage MEDIA / GAME / UNKNOWN is
 * matched. (Android still requires the RECORD_AUDIO permission for this kind of capture.)
 *
 * @param onState (connected, detail): connected=false means "still looking for the PC".
 * @param onFatal capture cannot run at all (permission missing, capture stopped by the user…).
 */
class Sender(
    host: String,
    port: Int,
    private val store: PairingStore,
    private val projection: MediaProjection,
    private val onState: (connected: Boolean, detail: String) -> Unit,
    private val onFatal: (message: String) -> Unit,
) {
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())

    @Volatile private var host: String = host
    @Volatile private var port: Int = port
    @Volatile private var stopped = false
    @Volatile private var socket: Socket? = null

    private val projectionCallback = object : MediaProjection.Callback() {
        override fun onStop() {
            // The user ended the capture from Android's own UI (status bar chip / notification).
            if (!stopped) onFatal("Android stopped the sound capture.")
        }
    }

    /** Changes where to connect; used when discovery finds the PC while we are still looking. */
    fun setTarget(newHost: String, newPort: Int) {
        host = newHost
        port = newPort
    }

    fun start() {
        projection.registerCallback(projectionCallback, Handler(Looper.getMainLooper()))
        scope.launch { captureLoop() }
    }

    private class Connection(val socket: Socket, val out: OutputStream, val aesKey: ByteArray, val baseNonce: ByteArray, val pcName: String)

    private fun captureLoop() {
        val recorder = try {
            createRecorder()
        } catch (e: Exception) {
            if (!stopped) onFatal("Couldn't capture this phone's sound (${e.message ?: e.javaClass.simpleName}).")
            return
        }

        var connection: Connection? = null
        var seq = 0L
        var nextAttemptAt = 0L
        val pcm = ByteArray(PACKET_BYTES)

        try {
            recorder.startRecording()
            onState(false, "")

            while (scope.isActive && !stopped) {
                // Always keep reading, connected or not, so the capture buffer never backs up.
                val n = recorder.read(pcm, 0, PACKET_BYTES)
                if (n < 0) {
                    if (!stopped) onFatal("Android stopped delivering sound (code $n).")
                    return
                }

                var conn = connection
                if (conn == null) {
                    val now = SystemClock.elapsedRealtime()
                    if (now < nextAttemptAt) continue
                    nextAttemptAt = now + RETRY_MS
                    conn = tryConnect() ?: continue
                    connection = conn
                    seq = 0L
                    onState(true, conn.pcName)
                    continue // the audio read before connecting is stale; send from the next packet on
                }

                if (n == 0) continue
                try {
                    sendPacket(conn, seq++, if (n == PACKET_BYTES) pcm else pcm.copyOf(n))
                } catch (e: Exception) {
                    closeQuietly(conn.socket)
                    connection = null
                    socket = null
                    nextAttemptAt = SystemClock.elapsedRealtime() + RETRY_MS
                    if (!stopped) onState(false, "The connection to the PC dropped. Reconnecting…")
                }
            }
        } catch (e: Exception) {
            if (!stopped) onFatal("Sending stopped unexpectedly (${e.message ?: e.javaClass.simpleName}).")
        } finally {
            connection?.let { closeQuietly(it.socket) }
            try { recorder.stop() } catch (_: Exception) {}
            try { recorder.release() } catch (_: Exception) {}
        }
    }

    @SuppressLint("MissingPermission") // MainActivity asks for RECORD_AUDIO before sending starts
    private fun createRecorder(): AudioRecord {
        val captureConfig = AudioPlaybackCaptureConfiguration.Builder(projection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
            .build()

        val format = AudioFormat.Builder()
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setSampleRate(SAMPLE_RATE)
            .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
            .build()

        val minBuffer = AudioRecord.getMinBufferSize(
            SAMPLE_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT
        )

        val recorder = AudioRecord.Builder()
            .setAudioFormat(format)
            .setBufferSizeInBytes(maxOf(minBuffer * 4, PACKET_BYTES * 8))
            .setAudioPlaybackCaptureConfig(captureConfig)
            .build()

        if (recorder.state != AudioRecord.STATE_INITIALIZED) {
            recorder.release()
            throw IllegalStateException("the recorder did not start")
        }
        return recorder
    }

    /** One connection attempt. Returns null (after reporting why) if the PC isn't reachable yet. */
    private fun tryConnect(): Connection? {
        val targetHost = host
        val targetPort = port
        if (targetHost.isBlank()) {
            onState(false, "")
            return null
        }

        val sock = Socket()
        socket = sock
        return try {
            sock.tcpNoDelay = true
            sock.connect(InetSocketAddress(targetHost, targetPort), CONNECT_TIMEOUT_MS)
            sock.soTimeout = 5000 // for the handshake reply
            // Throws unless the PC at that address is one this phone is paired with.
            val keys = Handshake.client(sock, store)
            Connection(sock, sock.getOutputStream(), keys.aesKey, keys.baseNonce, keys.pc.name)
        } catch (e: Exception) {
            closeQuietly(sock)
            socket = null
            if (!stopped) onState(false, describeFailure(e, targetHost))
            null
        }
    }

    private fun describeFailure(e: Exception, targetHost: String): String = when (e) {
        is WrongDeviceException -> "The PC at $targetHost is not paired with this phone."
        is NotPairedException -> "${e.message} Pair them again: tap “Pair with another PC” below."
        is ConnectException -> "Found $targetHost, but AudioBridge on the PC isn't waiting for phone sound yet."
        is java.net.SocketTimeoutException, is java.net.NoRouteToHostException, is java.net.UnknownHostException ->
            "No answer from $targetHost. Are the PC and this phone on the same Wi‑Fi?"
        is EOFException, is IllegalStateException ->
            "$targetHost answered, but it isn't a current AudioBridge. Update AudioBridge on the PC."
        else -> e.message ?: e.javaClass.simpleName
    }

    private fun sendPacket(conn: Connection, seq: Long, payload: ByteArray) {
        val packet = AudioPacket(
            direction = Direction.PhoneToPc,
            quality = QualityMode.Music,
            seq = seq,
            timestamp = System.currentTimeMillis() * 1_000_000L,
            sampleRate = SAMPLE_RATE,
            channels = 2,
            bitsPerSample = 16,
            payload = payload,
        )
        val header24 = AudioPacket.buildHeaderV2(packet)
        val (ct, tag) = AudioPacket.encryptPayload(conn.aesKey, conn.baseNonce, seq, payload, header24)

        // Wire: [4-byte LE length][24-byte header][ciphertext][16-byte GCM tag], written in one go.
        val packetLen = 24 + ct.size + 16
        val wire = ByteBuffer.allocate(4 + packetLen).order(ByteOrder.LITTLE_ENDIAN)
        wire.putInt(packetLen)
        wire.put(header24)
        wire.put(ct)
        wire.put(tag)
        conn.out.write(wire.array())
    }

    private fun closeQuietly(s: Socket?) {
        try { s?.close() } catch (_: Exception) {}
    }

    fun stop() {
        stopped = true
        closeQuietly(socket) // unblocks a connect or write in progress
        socket = null
        scope.cancel()
        try { projection.unregisterCallback(projectionCallback) } catch (_: Exception) {}
        try { projection.stop() } catch (_: Exception) {} // releases the capture grant
    }

    private companion object {
        const val SAMPLE_RATE = 48000
        const val PACKET_BYTES = 480 * 2 * 2 // 10 ms of 48 kHz stereo 16-bit
        const val CONNECT_TIMEOUT_MS = 3000
        const val RETRY_MS = 2000L
    }
}
