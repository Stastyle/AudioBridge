package com.audiobridge

import android.media.AudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioTrack
import android.os.Build
import android.util.Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.EOFException
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * PC → phone. Listens for the PC, decrypts its audio stream and plays it on this phone
 * (which sends it on to the Bluetooth headphones). Keeps listening until [stop], so the PC
 * can come and go.
 *
 * Only a paired PC is accepted. Once it has proved who it is, its new connection replaces the
 * previous one, so a PC that vanished without saying goodbye can never block the next
 * connection, while a stranger's connection attempt changes nothing.
 *
 * @param onState  (connected, detail): connected=false means "waiting for the PC"; detail is a
 *                 human-readable note (the PC's name when connected, or what went wrong).
 * @param onFatal  listening could not start at all (e.g. the port is taken).
 */
class Receiver(
    private val store: PairingStore,
    private val onState: (connected: Boolean, detail: String) -> Unit,
    private val onFatal: (message: String) -> Unit,
    preferredDevice: AudioDeviceInfo? = null,
) {
    private val scope = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private val lock = Any()
    private var serverSocket: ServerSocket? = null
    private var current: Socket? = null

    @Volatile private var stopped = false
    @Volatile private var preferredDevice: AudioDeviceInfo? = preferredDevice
    @Volatile private var audioTrack: AudioTrack? = null

    // Decouples network reads from AudioTrack writes. It is not the jitter buffer (the
    // AudioTrack is): it only fills while the track is full, which means we are behind real
    // time, so it is kept short and the oldest packet is dropped when it overflows.
    private val packetQueue = Channel<AudioPacket>(capacity = 3)

    fun start(port: Int) {
        val server = try {
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(port))
            }
        } catch (e: Exception) {
            onFatal("Port $port on this phone is busy. Close other audio-streaming apps and try again.")
            return
        }
        serverSocket = server
        onState(false, "")
        scope.launch { playbackLoop() }
        scope.launch { acceptLoop(server) }
    }

    private fun acceptLoop(server: ServerSocket) {
        while (!stopped) {
            val sock = try {
                server.accept()
            } catch (e: Exception) {
                if (stopped) return
                try { Thread.sleep(200) } catch (_: InterruptedException) { return }
                continue
            }

            scope.launch { handleClient(sock) }
        }
    }

    private fun handleClient(sock: Socket) {
        var connected = false
        var problem = ""
        try {
            sock.tcpNoDelay = true
            sock.soTimeout = 5000 // a stray connection must not hang the handshake

            // Throws unless this is a paired PC. Until then nothing else is touched.
            val keys = Handshake.server(sock, store)
            sock.soTimeout = 0
            sock.keepAlive = true

            val previous = synchronized(lock) {
                val p = current
                current = sock
                p
            }
            try { previous?.close() } catch (_: Exception) {}

            connected = true
            onState(true, keys.pc.name)
            receiveLoop(sock.getInputStream(), keys)
        } catch (e: Exception) {
            problem = e.message ?: e.javaClass.simpleName
            Log.d(TAG, "Connection ended: $problem")
        } finally {
            val (wasCurrent, idle) = synchronized(lock) {
                val c = current === sock
                if (c) current = null
                c to (current == null)
            }
            try { sock.close() } catch (_: Exception) {}

            if (!stopped) {
                if (!connected) {
                    // Never got past the handshake: a stranger, or a PC that needs pairing.
                    if (idle) onState(false, "A device that isn't paired with this phone tried to connect and was refused.")
                } else if (wasCurrent) {
                    onState(false, "The PC disconnected. Waiting for it to come back…")
                }
            }
        }
    }

    /** Runs until the PC closes the connection (EOFException) or an error is thrown. */
    private fun receiveLoop(input: InputStream, keys: Handshake.Keys) {
        val lenBuf = ByteArray(4)
        // Network health, logged every ~5 s of sound: it is what the buffer sizes are tuned to.
        var lastArrivalNs = 0L
        var longestGapMs = 0L
        var packets = 0
        var dropped = 0
        while (!stopped) {
            readExact(input, lenBuf, 4)
            val nowNs = System.nanoTime()
            if (lastArrivalNs != 0L) {
                val gapMs = (nowNs - lastArrivalNs) / 1_000_000L
                // Longer than IDLE_GAP_MS is the PC being silent, not the network being slow.
                if (gapMs < IDLE_GAP_MS && gapMs > longestGapMs) longestGapMs = gapMs
            }
            lastArrivalNs = nowNs
            if (++packets >= 500) {
                Log.d(TAG, "Last $packets packets: longest gap $longestGapMs ms, dropped $dropped")
                packets = 0; dropped = 0; longestGapMs = 0
            }
            val packetLen = ByteBuffer.wrap(lenBuf).order(ByteOrder.LITTLE_ENDIAN).int
            if (packetLen < 24 || packetLen > 1024 * 1024) {
                throw IllegalStateException("Bad packet length $packetLen")
            }
            val packetBuf = ByteArray(packetLen)
            readExact(input, packetBuf, packetLen)

            // Packet = 24-byte header (authenticated, not encrypted) + ciphertext + 16-byte GCM tag.
            if (packetBuf[2] != AudioPacket.VERSION_V2) {
                throw IllegalStateException("Unsupported packet version ${packetBuf[2]}")
            }
            val seq = ByteBuffer.wrap(packetBuf, 4, 4).order(ByteOrder.LITTLE_ENDIAN).int.toLong() and 0xFFFFFFFFL
            val payloadLen = ByteBuffer.wrap(packetBuf, 20, 4).order(ByteOrder.LITTLE_ENDIAN).int
            if (payloadLen < 0 || packetLen != 24 + payloadLen + 16) {
                throw IllegalStateException("Packet size doesn't match its header")
            }
            val header24 = packetBuf.copyOfRange(0, 24)
            val ct = packetBuf.copyOfRange(24, 24 + payloadLen)
            val tag = packetBuf.copyOfRange(24 + payloadLen, packetLen)
            // Throws if the packet was tampered with or the keys don't match.
            val plaintext = AudioPacket.decryptPayload(keys.aesKey, keys.baseNonce, seq, ct, tag, header24)
            val packet = AudioPacket.decode(header24 + plaintext)

            if (packet == null || packet.direction != Direction.PcToPhone) continue

            if (!packetQueue.trySend(packet).isSuccess) {
                packetQueue.tryReceive() // drop the oldest to stay in sync with the live stream
                packetQueue.trySend(packet)
                dropped++
            }
        }
    }

    private suspend fun playbackLoop() {
        // Note on stereo separation over Bluetooth: if the headphones negotiate plain SBC in
        // "joint stereo" mode, hard-panned sound leaks a little into the other ear. That is the
        // codec, not this app; USAGE_MEDIA + CONTENT_TYPE_MUSIC below is what lets Android pick
        // a better codec (LDAC, aptX, LC3) when both sides support one.
        //
        // Delay: whatever sits in the AudioTrack is heard late, and a blocking write() keeps the
        // track as full as it is allowed to be. So the track is capped at MAX_BUFFERED_MS, and
        // each time sound (re)starts it is primed with CUSHION_MS of silence so that ordinary
        // Wi-Fi jitter doesn't run it dry.
        var lastWriteNs = 0L
        var packetsSinceCheck = 0
        try {
            for (packet in packetQueue) {
                val track = ensureTrack(packet.sampleRate, packet.channels)

                // The PC sends nothing while it is silent, so after a pause the track is empty.
                if (System.nanoTime() - lastWriteNs > IDLE_GAP_MS * 1_000_000L) {
                    val cushion = ByteArray(msToFrames(CUSHION_MS, packet.sampleRate) * packet.channels * 2)
                    track.write(cushion, 0, cushion.size)
                }
                track.write(packet.payload, 0, packet.payload.size)
                lastWriteNs = System.nanoTime()

                // Android rebuilds the track when the output changes (e.g. headphones connect),
                // which can bring the full-size buffer back. Re-apply the cap about once a second.
                if (++packetsSinceCheck >= 100) {
                    packetsSinceCheck = 0
                    limitBuffer(track, packet.sampleRate)
                }
            }
        } catch (e: Exception) {
            if (scope.isActive) Log.w(TAG, "Playback stopped", e)
        } finally {
            try { audioTrack?.stop() } catch (_: Exception) {}
            try { audioTrack?.release() } catch (_: Exception) {}
            audioTrack = null
        }
    }

    private fun ensureTrack(sampleRate: Int, channels: Int): AudioTrack {
        val existing = audioTrack
        if (existing != null && existing.sampleRate == sampleRate && existing.channelCount == channels) return existing
        try { existing?.stop() } catch (_: Exception) {}
        try { existing?.release() } catch (_: Exception) {}

        val channelMask = if (channels >= 2) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO
        val minBuf = AudioTrack.getMinBufferSize(sampleRate, channelMask, AudioFormat.ENCODING_PCM_16BIT)
        // Capacity only has to be big enough to hold the cap applied in limitBuffer().
        val capacityBytes = maxOf(minBuf, msToFrames(MAX_BUFFERED_MS * 2, sampleRate) * channels * 2)

        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    // Plain media, on purpose. FLAG_AUDIBILITY_ENFORCED would make this a
                    // system stream (the camera-shutter kind) that outranks media: while it
                    // plays, the phone moves its own apps' sound to the speaker and mutes it.
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelMask)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .build()
            )
            .setBufferSizeInBytes(capacityBytes)
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .build()
        limitBuffer(track, sampleRate)

        val dev = preferredDevice
        if (dev != null) {
            val ok = track.setPreferredDevice(dev)
            Log.d(TAG, "setPreferredDevice(${dev.productName}, type=${dev.type}) = $ok")
        }

        track.play()
        audioTrack = track
        return track
    }

    private fun msToFrames(ms: Int, sampleRate: Int) = sampleRate * ms / 1000

    /**
     * Caps how much audio the track may hold (= how late it is heard) and lets it start playing
     * as soon as the cushion is in, instead of waiting for the whole buffer to fill.
     */
    private fun limitBuffer(track: AudioTrack, sampleRate: Int) {
        try {
            val wanted = msToFrames(MAX_BUFFERED_MS, sampleRate)
            if (track.bufferSizeInFrames > wanted) {
                val actual = track.setBufferSizeInFrames(wanted) // Android may round this up
                Log.d(TAG, "Playback buffer limited to $actual frames (asked for $wanted)")
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                val start = minOf(msToFrames(CUSHION_MS, sampleRate), track.bufferSizeInFrames)
                if (track.startThresholdInFrames != start) track.setStartThresholdInFrames(start)
            }
        } catch (e: Exception) {
            Log.w(TAG, "Could not limit the playback buffer", e)
        }
    }

    private fun readExact(input: InputStream, buf: ByteArray, count: Int) {
        var offset = 0
        while (offset < count) {
            val n = input.read(buf, offset, count - offset)
            if (n < 0) throw EOFException("Connection closed")
            offset += n
        }
    }

    /** Switches the output device of the running stream (null = let Android decide). */
    fun updatePreferredDevice(device: AudioDeviceInfo?) {
        preferredDevice = device
        try {
            audioTrack?.setPreferredDevice(device)
        } catch (e: Exception) {
            Log.w(TAG, "Could not switch output device", e)
        }
    }

    fun stop() {
        stopped = true
        try { serverSocket?.close() } catch (_: Exception) {} // unblocks accept()
        serverSocket = null
        val sock = synchronized(lock) {
            val c = current
            current = null
            c
        }
        try { sock?.close() } catch (_: Exception) {}
        packetQueue.close() // lets playbackLoop finish and release the AudioTrack
        scope.cancel()
    }

    private companion object {
        const val TAG = "AudioBridgeReceiver"

        /** Most audio the AudioTrack may hold. This is the bulk of the delay this app adds. */
        const val MAX_BUFFERED_MS = 80

        /** Silence written ahead of the sound whenever it (re)starts: the jitter cushion. */
        const val CUSHION_MS = 40

        /** No packets for this long means the PC went silent and the track has run dry. */
        const val IDLE_GAP_MS = 150
    }
}
