package com.audiobridge

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.zip.CRC32

enum class Direction { PcToPhone, PhoneToPc }
enum class QualityMode { Music, Voice }
enum class Codec { Pcm }

data class AudioPacket(
    val direction: Direction,
    val quality: QualityMode,
    val codec: Codec = Codec.Pcm,
    val seq: Long,
    val timestamp: Long,
    val sampleRate: Int = 48000,
    val channels: Int = 2,
    val bitsPerSample: Int = 16,
    val payload: ByteArray
) {
    companion object {
        private const val MAGIC: Short = 0xABCD.toShort()
        const val VERSION_V1: Byte = 1
        const val VERSION_V2: Byte = 2

        fun encode(pkt: AudioPacket): ByteArray {
            // v2 default (encryption): version 2, no CRC (GCM provides integrity per protocol.md)
            return encode(pkt, version = VERSION_V2)
        }

        fun encode(pkt: AudioPacket, version: Byte): ByteArray {
            val headerSize = 24
            val hasCrc = (version == VERSION_V1)
            val totalSize = headerSize + pkt.payload.size + if (hasCrc) 4 else 0
            val buf = ByteBuffer.allocate(totalSize).order(ByteOrder.LITTLE_ENDIAN)

            buf.putShort(MAGIC)
            buf.put(version)

            var flags = when (pkt.direction) {
                Direction.PcToPhone -> 0
                Direction.PhoneToPc -> 1
            }
            flags = flags or (when (pkt.quality) {
                QualityMode.Music -> 0
                QualityMode.Voice -> 2
            })
            flags = flags or (when (pkt.codec) {
                Codec.Pcm -> 0
            } shl 3)
            buf.put(flags.toByte())

            buf.putInt(pkt.seq.toInt())
            buf.putLong(pkt.timestamp)
            buf.putShort(pkt.sampleRate.toShort())
            buf.put(pkt.channels.toByte())
            buf.put(pkt.bitsPerSample.toByte())
            buf.putInt(pkt.payload.size)
            buf.put(pkt.payload)

            if (hasCrc) {
                val crc = CRC32()
                crc.update(buf.array(), 0, headerSize + pkt.payload.size)
                buf.putInt(crc.value.toInt())
            }
            // v2: no CRC appended here; caller builds header + ct + tag

            return buf.array()
        }

        /** Returns the 24-byte header for use as GCM AAD in v2. */
        fun buildHeaderV2(pkt: AudioPacket): ByteArray {
            val full = encode(pkt, VERSION_V2)
            return full.copyOfRange(0, 24)
        }

        fun decode(data: ByteArray): AudioPacket? {
            if (data.size < 24) return null
            val buf = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN)

            val magic = buf.short
            if (magic != MAGIC) return null

            val version = buf.get()
            if (version != VERSION_V1 && version != VERSION_V2) return null

            val flags = buf.get().toInt() and 0xFF
            val direction = if ((flags and 1) == 0) Direction.PcToPhone else Direction.PhoneToPc
            val quality = if ((flags and 2) == 0) QualityMode.Music else QualityMode.Voice
            // Parse codec flag bits exactly as in Windows Protocol.cs for header symmetry (even though only Pcm is used today).
            // (flags >> 3) & 0x01 ; 0 = Pcm (Opus reserved)
            val codec = if (((flags shr 3) and 0x01) == 0) Codec.Pcm else Codec.Pcm

            val seq = buf.int.toLong() and 0xFFFFFFFFL
            val ts = buf.long
            val rate = buf.short.toInt() and 0xFFFF
            val ch = buf.get().toInt() and 0xFF
            val bits = buf.get().toInt() and 0xFF
            val payloadLen = buf.int

            val payload: ByteArray
            if (version == VERSION_V1) {
                if (data.size < 24 + payloadLen + 4) return null
                payload = ByteArray(payloadLen)
                buf.get(payload)
                val receivedCrc = buf.int.toLong() and 0xFFFFFFFFL
                val crc = CRC32()
                crc.update(data, 0, 24 + payloadLen)
                if (crc.value != receivedCrc) return null
            } else {
                // v2 cleartext form passed by caller after decrypt: exactly header(24) + plaintext payload
                if (data.size < 24 + payloadLen) return null
                payload = ByteArray(payloadLen)
                buf.get(payload)
                // no CRC; integrity from GCM + AAD
            }

            return AudioPacket(direction, quality, codec, seq, ts, rate, ch, bits, payload)
        }

        // ===== v2 crypto helpers (X25519 + HKDF-SHA256 + AES-256-GCM), see protocol.md =====
        // X25519 is done in plain Java (X25519.java) instead of the platform KeyAgreement,
        // which failed on real phones. Identical math to the Windows side.

        class X25519KeyPair(val privRaw32: ByteArray, val pubRaw32: ByteArray)

        fun generateX25519KeyPair(): X25519KeyPair {
            val priv = X25519.generatePrivateKey()
            return X25519KeyPair(priv, X25519.publicKey(priv))
        }

        fun deriveX25519Shared(myPrivRaw32: ByteArray, peerPubRaw32: ByteArray): ByteArray {
            require(peerPubRaw32.size == 32) { "peer pub must be 32B" }
            return X25519.sharedSecret(myPrivRaw32, peerPubRaw32)
        }

        /** RFC 5869 HKDF-SHA256, salt="audiobridge-v2", info=empty, L=44 -> (key32, nonce12) */
        fun hkdfSha256(ikm: ByteArray, salt: ByteArray = "audiobridge-v2".toByteArray(Charsets.UTF_8), info: ByteArray = ByteArray(0), length: Int = 44): ByteArray {
            val mac = javax.crypto.Mac.getInstance("HmacSHA256")
            // Extract
            val saltForMac = if (salt.isEmpty()) javax.crypto.spec.SecretKeySpec(ByteArray(32), "HmacSHA256") else javax.crypto.spec.SecretKeySpec(salt, "HmacSHA256")
            mac.init(saltForMac)
            val prk = mac.doFinal(ikm)
            // Expand
            mac.init(javax.crypto.spec.SecretKeySpec(prk, "HmacSHA256"))
            val okm = ByteArray(length)
            var t = ByteArray(0)
            var offset = 0
            var counter: Byte = 1
            while (offset < length) {
                val input = t + info + byteArrayOf(counter)
                t = mac.doFinal(input)
                val toCopy = kotlin.math.min(t.size, length - offset)
                t.copyInto(okm, destinationOffset = offset, startIndex = 0, endIndex = toCopy)
                offset += toCopy
                counter = (counter + 1).toByte()
            }
            return okm
        }

        fun hmac(key: ByteArray, data: ByteArray): ByteArray {
            val mac = javax.crypto.Mac.getInstance("HmacSHA256")
            mac.init(javax.crypto.spec.SecretKeySpec(key, "HmacSHA256"))
            return mac.doFinal(data)
        }

        fun deriveSessionKeys(sharedSecret: ByteArray): Pair<ByteArray, ByteArray> {
            require(sharedSecret.size == 32) { "shared must be 32B" }
            val okm = hkdfSha256(sharedSecret)
            val key = okm.copyOfRange(0, 32)
            val nonce = okm.copyOfRange(32, 44)
            return key to nonce
        }

        fun deriveNonce(baseNonce12: ByteArray, seq: Long): ByteArray {
            require(baseNonce12.size == 12)
            val nonce = baseNonce12.copyOf()
            val s = seq.toInt() // 32-bit effective
            nonce[0] = (nonce[0].toInt() xor (s and 0xFF)).toByte()
            nonce[1] = (nonce[1].toInt() xor ((s ushr 8) and 0xFF)).toByte()
            nonce[2] = (nonce[2].toInt() xor ((s ushr 16) and 0xFF)).toByte()
            nonce[3] = (nonce[3].toInt() xor ((s ushr 24) and 0xFF)).toByte()
            return nonce
        }

        fun encryptPayload(aesKey: ByteArray, baseNonce: ByteArray, seq: Long, plaintext: ByteArray, aadHeader24: ByteArray): Pair<ByteArray, ByteArray> {
            val nonce = deriveNonce(baseNonce, seq)
            val cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding")
            val keySpec = javax.crypto.spec.SecretKeySpec(aesKey, "AES")
            val gcm = javax.crypto.spec.GCMParameterSpec(128, nonce)
            cipher.init(javax.crypto.Cipher.ENCRYPT_MODE, keySpec, gcm)
            cipher.updateAAD(aadHeader24)
            val ctAndTag = cipher.doFinal(plaintext)
            val ct = ctAndTag.copyOfRange(0, ctAndTag.size - 16)
            val tag = ctAndTag.copyOfRange(ctAndTag.size - 16, ctAndTag.size)
            return ct to tag
        }

        fun decryptPayload(aesKey: ByteArray, baseNonce: ByteArray, seq: Long, ciphertext: ByteArray, tag: ByteArray, aadHeader24: ByteArray): ByteArray {
            val nonce = deriveNonce(baseNonce, seq)
            val cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding")
            val keySpec = javax.crypto.spec.SecretKeySpec(aesKey, "AES")
            val gcm = javax.crypto.spec.GCMParameterSpec(128, nonce)
            cipher.init(javax.crypto.Cipher.DECRYPT_MODE, keySpec, gcm)
            cipher.updateAAD(aadHeader24)
            return cipher.doFinal(ciphertext + tag)
        }
    }
}