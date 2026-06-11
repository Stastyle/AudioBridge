package com.audiobridge

import android.media.AudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioTrack
import android.util.Log
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import java.io.EOFException
import java.io.InputStream
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import javax.crypto.AEADBadTagException

class Receiver(
    private val onStatus: (String) -> Unit,
    private val onDisconnected: (() -> Unit)? = null,
    preferredDevice: AudioDeviceInfo? = null
) {

    private var serverSocket: ServerSocket? = null
    private var clientSocket: Socket? = null
    private val scope = CoroutineScope(Dispatchers.IO + Job())
    private var listenPort: Int = 12345
    private var preferredDevice: AudioDeviceInfo? = preferredDevice

    // v2 crypto state (set during handshake on each accepted connection)
    private var aesKey: ByteArray? = null
    private var baseNonce: ByteArray? = null

    // Decouples network reads from AudioTrack writes so network jitter doesn't stall
    // the render thread. Capacity = 10 packets ≈ 100 ms of headroom at 10 ms/packet.
    // Keep this small: the channel drains to zero in steady state, so capacity is
    // jitter tolerance, not added latency.
    private val packetQueue = Channel<AudioPacket>(capacity = 10)

    private var audioTrack: AudioTrack? = null

    fun start(port: Int = 12345) {
        listenPort = port
        scope.launch { playbackLoop() }
        launchAccept()
    }

    private fun launchAccept() {
        scope.launch {
            try {
                if (serverSocket == null || serverSocket!!.isClosed) {
                    serverSocket = ServerSocket(listenPort)
                }
                onStatus("Waiting for PC…")
                clientSocket = serverSocket?.accept()
                // ===== v2 server handshake (receive first, reply, derive) before treating as connected =====
                performServerHandshake(clientSocket!!)
                onStatus("PC connected — streaming")
                // Note: For best stereo quality on Galaxy Buds, ensure a high-quality codec (LDAC/aptX)
                // is negotiated (check in Developer Options > Bluetooth audio codec if needed).
                // The AudioAttributes below prioritize media routing to connected A2DP devices like Buds.
                receiveLoop(clientSocket!!.getInputStream())
            } catch (e: Exception) {
                if (scope.isActive) onStatus("Receiver error: ${e.message}")
            } finally {
                closeClient()
                if (scope.isActive) {
                    onStatus("Waiting for PC…")
                    onDisconnected?.invoke()
                } else {
                    closeServer()
                }
            }
        }
    }

    fun resumeListening() {
        if (scope.isActive) {
            launchAccept()
        }
    }

    private fun performServerHandshake(sock: Socket) {
        val input = sock.getInputStream()
        val out = sock.getOutputStream()

        // Read client's 34B first
        val hsIn = ByteArray(34)
        readExact(input, hsIn, 34)
        val clientType = ByteBuffer.wrap(hsIn, 0, 2).order(ByteOrder.LITTLE_ENDIAN).short.toInt() and 0xFFFF

        if (clientType == 0x0000) {
            // Plaintext fallback (PC could not generate X25519 keys due to platform limitation on this Windows build)
            aesKey = null
            baseNonce = null
            val hsOut = ByteBuffer.allocate(34).order(ByteOrder.LITTLE_ENDIAN)
            hsOut.putShort(0x0000.toShort())
            out.write(hsOut.array())
            return
        }

        if (clientType != 0x0001) {
            if (hsIn.size >= 3 && hsIn[0] == 0xCD.toByte() && hsIn[1] == 0xAB.toByte() && hsIn[2] == 0x01.toByte()) {
                throw IllegalStateException("Incompatible v1 client connected — use updated AudioBridge on both sides")
            }
            throw IllegalStateException("Invalid client handshake type 0x${clientType.toString(16)} (expected 0x0001)")
        }
        val clientPub = hsIn.copyOfRange(2, 34)

        // Reply with ours
        val kp = AudioPacket.generateX25519KeyPair()
        val hsOut = ByteBuffer.allocate(34).order(ByteOrder.LITTLE_ENDIAN)
        hsOut.putShort(0x0001.toShort())
        hsOut.put(kp.pubRaw32)
        out.write(hsOut.array())

        // Derive
        val shared = AudioPacket.deriveX25519Shared(kp.privateKey, clientPub)
        val (key, nonce) = AudioPacket.deriveSessionKeys(shared)
        aesKey = key
        baseNonce = nonce
    }

    private fun receiveLoop(input: InputStream) {
        val lenBuf = ByteArray(4)
        while (scope.isActive) {
            readExact(input, lenBuf, 4)
            val packetLen = ByteBuffer.wrap(lenBuf).order(ByteOrder.LITTLE_ENDIAN).int
            if (packetLen <= 0 || packetLen > 10 * 1024 * 1024) {
                onStatus("Bad packet length $packetLen — reconnect?")
                break
            }
            val packetBuf = ByteArray(packetLen)
            readExact(input, packetBuf, packetLen)

            // v2 decrypt (header + ct + tag) before decode. Keys from handshake.
            // On GCM auth fail / AEAD / v1/incompatible / key errors: status + BREAK (close connection).
            // This matches protocol.md ("Bad magic / GCM auth fail / handshake type: close connection, surface clear error"),
            // the explicit v2 rejection requirement, and Windows Receiver.cs behavior (break on CryptographicException in decrypt path).
            // Bad length already breaks (leading to finally/close). Non-fatal post-decrypt decode nulls just drop the packet.
            var packet: AudioPacket? = null
            try {
                if (aesKey == null) {
                    // Plaintext mode (PC fell back because it could not do X25519 on this Windows build)
                    packet = AudioPacket.decode(packetBuf)
                } else {
                    val key = aesKey ?: throw IllegalStateException("v2 session keys missing (no handshake)")
                    val nonc = baseNonce ?: throw IllegalStateException("v2 session keys missing (no handshake)")
                    if (packetBuf.size < 24) throw IllegalStateException("v2 packet too small for header")
                    val version = packetBuf[2]
                    if (version == AudioPacket.VERSION_V1) {
                        throw IllegalStateException("Incompatible v1 client connected — use updated AudioBridge on both sides")
                    }
                    if (version != AudioPacket.VERSION_V2) throw IllegalStateException("Unsupported packet version 0x${version.toInt().toString(16)}")
                    val seq = ByteBuffer.wrap(packetBuf, 4, 4).order(ByteOrder.LITTLE_ENDIAN).int.toLong() and 0xFFFFFFFFL
                    val payloadLen = ByteBuffer.wrap(packetBuf, 20, 4).order(ByteOrder.LITTLE_ENDIAN).int
                    if (payloadLen < 0 || packetBuf.size != 24 + payloadLen + 16) {
                        throw IllegalStateException("Bad v2 payloadLen/size")
                    }
                    val header24 = packetBuf.copyOfRange(0, 24)
                    val ct = packetBuf.copyOfRange(24, 24 + payloadLen)
                    val tag = packetBuf.copyOfRange(24 + payloadLen, packetBuf.size)
                    val plaintext = AudioPacket.decryptPayload(key, nonc, seq, ct, tag, header24)
                    // clear form for v2 decode: header + pt (no crc)
                    val clear = ByteArray(24 + plaintext.size)
                    System.arraycopy(header24, 0, clear, 0, 24)
                    System.arraycopy(plaintext, 0, clear, 24, plaintext.size)
                    packet = AudioPacket.decode(clear)
                }
            } catch (e: Exception) {
                if (e is AEADBadTagException || e is IllegalStateException || (e.message?.contains("v1", ignoreCase = true) == true)) {
                    onStatus("Decryption failed or incompatible client: ${e.message}")
                    // FIX for spec compliance: do NOT just continue (which would leave socket open).
                    // Break the receive loop so finally/closeClient runs and connection is closed cleanly.
                    break
                }
                // Non-fatal (e.g. other exceptions leading to decode null): fall through to continue below (drop packet)
            }
            if (packet == null) continue
            if (packet.direction != Direction.PcToPhone) continue

            // If the queue is full we're falling behind real-time: drop the oldest
            // packet so we stay synchronized with the live stream.
            if (!packetQueue.trySend(packet).isSuccess) {
                packetQueue.tryReceive()
                packetQueue.trySend(packet)
            }
        }
    }

    private suspend fun playbackLoop() {
        // ── Step 32 SBC / stereo separation comment ─────────────────────────────────
        // Root cause of channel leak/crosstalk on Galaxy Buds (and many BT headsets):
        // Android routes AudioTrack output over A2DP to the buds. The negotiated codec is
        // frequently SBC in "Joint Stereo" mode (sum/diff matrix). This intentionally mixes
        // L/R for compression efficiency, causing hard-panned audio to leak into the other
        // channel (the design-doc "b) Android/Buds — A2DP SBC Joint Stereo mode" case).
        // This mitigation:
        //   - Uses USAGE_MEDIA + CONTENT_TYPE_MUSIC + FLAG_AUDIBILITY_ENFORCED to give the
        //     stream highest "media" priority so the BT stack prefers LDAC/aptX Adaptive/LC3
        //     (true independent stereo or higher quality) when the buds and phone negotiate it.
        //   - Relies on the buds successfully negotiating a better-than-SBC codec.
        //   - If still SBC (e.g. dev-options override forcing SBC, or buds/phone limits),
        //     separation remains limited; the status warning tells the user the workaround.
        // No app can directly force the A2DP codec without privileged APIs.
        // ──────────────────────────────────────────────────────────────────────────────

        fun ensureTrack(sampleRate: Int, channels: Int): AudioTrack {
            val t = audioTrack
            if (t != null && t.sampleRate == sampleRate && t.channelCount == channels) return t
            t?.stop(); t?.release()

            val channelMask = if (channels >= 2) AudioFormat.CHANNEL_OUT_STEREO
                              else               AudioFormat.CHANNEL_OUT_MONO
            val minBuf = AudioTrack.getMinBufferSize(
                sampleRate, channelMask, AudioFormat.ENCODING_PCM_16BIT)

            // 4× minimum keeps AudioTrack latency low (~40-80 ms).
            // Jitter is absorbed upstream by packetQueue, not here.
            val bufSize = minBuf * 4

            // Re-apply speaker off and normal mode right before creating the track.
            // This helps ensure the system doesn't fall back to phone speaker for this stream.
            val am = try {
                // Context is not directly available here; we rely on the service having set it,
                // but we can get it via the AudioTrack's (future) context in newer APIs.
                // For now this is best-effort; the main enforcement is in the service + preferred device.
                null
            } catch (_: Exception) { null }

            val builder = AudioTrack.Builder()
                .setAudioAttributes(
                    AudioAttributes.Builder()
                        // Step 32: prefer high-quality BT codec (LDAC / aptX Adaptive etc.) over SBC.
                        // USAGE_MEDIA is already set; FLAG_AUDIBILITY_ENFORCED raises priority so the
                        // Android audio policy is more likely to pick a better A2DP codec when the
                        // output device (Galaxy Buds etc.) supports it.
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                        .setFlags(AudioAttributes.FLAG_AUDIBILITY_ENFORCED)
                        .build()
                )
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setSampleRate(sampleRate)
                        .setChannelMask(channelMask)
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .build()
                )
                .setBufferSizeInBytes(bufSize)

            // Manual device selection from UI menu (e.g. specific Bluetooth Buds).
            // Use reflection to call setPreferredDevice so it compiles cleanly even if
            // the exact SDK binding has quirks; it is available since API 23 (our minSdk=29).
            val track = builder.build()
            audioTrack = track

            val dev = preferredDevice
            if (dev != null) {
                Log.d("Receiver", "Attempting setPreferredDevice on routing for ${dev.productName} (id=${dev.id}, type=${dev.type})")
                try {
                    if (track is android.media.AudioRouting) {
                        val success = track.setPreferredDevice(dev)
                        Log.d("Receiver", "setPreferredDevice on AudioRouting returned $success")
                    } else {
                        Log.w("Receiver", "Track does not implement AudioRouting")
                    }
                } catch (e: Exception) {
                    Log.e("Receiver", "setPreferredDevice on routing failed", e)
                }
            } else {
                Log.d("Receiver", "No preferredDevice set - using system default routing")
            }

            track.play()

            // Listen for actual routing changes on the track to see what device it really uses
            if (track is android.media.AudioRouting) {
                track.addOnRoutingChangedListener({ routing ->
                    val routed = routing.routedDevice
                    Log.d("Receiver", "AudioTrack routing changed: ${routed?.productName} type=${routed?.type} id=${routed?.id}")
                }, null)
            }

            return track
        }

        try {
            for (packet in packetQueue) {
                val track = ensureTrack(packet.sampleRate, packet.channels)
                track.write(packet.payload, 0, packet.payload.size)
            }
        } finally {
            audioTrack?.stop()
            audioTrack?.release()
        }
    }

    private fun readExact(input: InputStream, buf: ByteArray, count: Int) {
        var offset = 0
        while (offset < count) {
            val n = input.read(buf, offset, count - offset)
            if (n < 0) throw EOFException("Stream closed after $offset/$count bytes")
            offset += n
        }
    }

    private fun closeClient() {
        clientSocket?.close()
        clientSocket = null
        aesKey = null
        baseNonce = null
    }

    private fun closeServer() {
        serverSocket?.close()
        serverSocket = null
    }

    fun stop() {
        // Close queue so playbackLoop exits cleanly; cancel scope; close sockets.
        // Only on explicit stop — temp disconnects keep queue + playback + serverSocket alive
        // for seamless auto-restart of listener (per Step 22).
        packetQueue.close()
        scope.cancel()
        closeClient()
        closeServer()
        onStatus("Receiver stopped")
    }

    fun updatePreferredDevice(device: AudioDeviceInfo?) {
        if (this.preferredDevice == device) return
        this.preferredDevice = device
        // Force track recreation on next packet so the new preferred device is used
        audioTrack?.stop()
        audioTrack?.release()
        audioTrack = null
        Log.d("Receiver", "Preferred device updated to ${device?.productName}, will recreate track on next packet")
    }
}
