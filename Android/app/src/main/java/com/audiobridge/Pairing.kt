package com.audiobridge

import android.content.Context
import android.content.SharedPreferences
import android.os.Build
import android.provider.Settings
import android.util.Base64
import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.io.EOFException
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom

// Pairing: why and how.
//
// On a shared network (an office) several people run AudioBridge at once. Without pairing, a
// phone would accept sound from any PC, and send its own sound to whichever PC it noticed first.
// So a phone and a PC are paired once, with a 6-digit code this phone shows and the user types
// on the PC. From then on:
//   - each side only connects to, and only accepts, a device it is paired with;
//   - every connection proves knowledge of the pairing key, so another device cannot pose as
//     the paired one, and the audio key cannot be derived without it.
// Wire formats are in protocol.md.

/** The other side knows this device but has no pairing with it (any more). */
class NotPairedException(message: String) : Exception(message)

/** Something answered, but it is not a PC this phone is paired with. */
class WrongDeviceException(message: String) : Exception(message)

/**
 * @param epoch counts direction choices made on either device of this pair (see [StateMessage]):
 *              the side with the higher number made the more recent choice.
 */
class PairedPc(val idHex: String, val name: String, val key: ByteArray, val epoch: Long = 0)

/**
 * "This is the direction I am in": the small UDP message that keeps a paired phone and PC on
 * the same direction, so it only has to be chosen on one of them.
 *
 *     "AB3S:<device id>:<epoch>:<mode>:<tcpPort>:<mac>"
 *
 * mode: 0 = stopped, 1 = PC sound → Phone, 2 = Phone sound → PC. tcpPort: where the sender
 * listens for the audio connection (0 if it doesn't). mac: HMAC with the pairing key, so only
 * the paired device can change this one's direction; everyone else's messages are ignored.
 */
object StateMessage {
    const val PREFIX = "AB3S:"
    const val STOPPED = 0
    const val PC_TO_PHONE = 1
    const val PHONE_TO_PC = 2

    class Parsed(val senderId: String, val epoch: Long, val mode: Int, val port: Int, private val body: String, private val mac: String) {
        /** True only if the sender holds the pairing key. */
        fun isAuthentic(pairKey: ByteArray): Boolean =
            MessageDigest.isEqual(mac(pairKey, body).toByteArray(Charsets.US_ASCII), mac.toByteArray(Charsets.US_ASCII))
    }

    fun build(senderIdHex: String, epoch: Long, mode: Int, port: Int, pairKey: ByteArray): String {
        val body = "$PREFIX$senderIdHex:$epoch:$mode:$port"
        return body + ":" + mac(pairKey, body)
    }

    fun parse(text: String): Parsed? {
        val p = text.split(":")
        if (p.size != 6 || p[1].length != 32 || p[5].length != 32) return null
        val epoch = p[2].toLongOrNull()?.takeIf { it >= 0 } ?: return null
        val mode = p[3].toIntOrNull()?.takeIf { it in 0..2 } ?: return null
        val port = p[4].toIntOrNull()?.takeIf { it in 0..65535 } ?: return null
        return Parsed(p[1].lowercase(), epoch, mode, port, text.substringBeforeLast(':'), p[5].lowercase())
    }

    private fun mac(key: ByteArray, body: String): String =
        PairingStore.toHex(AudioPacket.hmac(key, body.toByteArray(Charsets.UTF_8)).copyOf(16))
}

/** Who this phone is and which PCs it is paired with. Safe to use from any thread. */
class PairingStore(private val context: Context, private val prefs: SharedPreferences) {

    /** This phone's own random ID, created on first use. */
    val deviceId: ByteArray by lazy {
        val saved = prefs.getString(PREF_ID, null)?.let { runCatching { fromHex(it) }.getOrNull() }
        if (saved != null && saved.size == 16) saved
        else ByteArray(16).also {
            SecureRandom().nextBytes(it)
            prefs.edit().putString(PREF_ID, toHex(it)).apply()
        }
    }

    val deviceIdHex: String get() = toHex(deviceId)

    /** The name the user gave the phone ("Dana's Galaxy"), or the model if that isn't readable. */
    val deviceName: String
        get() {
            val given = runCatching { Settings.Global.getString(context.contentResolver, "device_name") }.getOrNull()
            return (given?.takeIf { it.isNotBlank() } ?: Build.MODEL ?: "Phone").replace('\n', ' ').take(40)
        }

    @Synchronized
    fun pairedPcs(): List<PairedPc> {
        val json = prefs.getString(PREF_PCS, null) ?: return emptyList()
        return runCatching {
            val arr = JSONArray(json)
            (0 until arr.length()).map {
                val o = arr.getJSONObject(it)
                PairedPc(o.getString("id"), o.getString("name"), Base64.decode(o.getString("key"), Base64.NO_WRAP), o.optLong("epoch", 0))
            }
        }.getOrDefault(emptyList())
    }

    fun find(idHex: String): PairedPc? = pairedPcs().firstOrNull { it.idHex == idHex }

    @Synchronized
    fun add(pc: PairedPc) {
        save(pairedPcs().filter { it.idHex != pc.idHex } + pc)
    }

    /** The PC made a more recent direction choice than this phone knew about. */
    @Synchronized
    fun setEpoch(idHex: String, epoch: Long) {
        save(pairedPcs().map { if (it.idHex == idHex) PairedPc(it.idHex, it.name, it.key, epoch) else it })
    }

    /** The user chose a direction (or Stop) on this phone: that is now the latest choice for every PC. */
    @Synchronized
    fun bumpEpochs() {
        save(pairedPcs().map { PairedPc(it.idHex, it.name, it.key, it.epoch + 1) })
    }

    @Synchronized
    fun clear() = save(emptyList())

    private fun save(pcs: List<PairedPc>) {
        val arr = JSONArray()
        pcs.forEach {
            arr.put(
                JSONObject()
                    .put("id", it.idHex)
                    .put("name", it.name)
                    .put("key", Base64.encodeToString(it.key, Base64.NO_WRAP))
                    .put("epoch", it.epoch)
            )
        }
        prefs.edit().putString(PREF_PCS, arr.toString()).apply()
    }

    companion object {
        private const val PREF_ID = "device_id"
        private const val PREF_PCS = "paired_pcs"

        fun toHex(bytes: ByteArray): String = bytes.joinToString("") { "%02x".format(it) }

        fun fromHex(hex: String): ByteArray {
            require(hex.length % 2 == 0)
            return ByteArray(hex.length / 2) { hex.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
        }
    }
}

/** The handshake that opens every audio connection (both directions). */
object Handshake {
    private const val TYPE = 0x0003
    private val SALT = "audiobridge-v3".toByteArray(Charsets.UTF_8)

    class Keys(val aesKey: ByteArray, val baseNonce: ByteArray, val pc: PairedPc)

    /** This phone connects to a PC. Throws unless the PC is one this phone is paired with. */
    fun client(sock: Socket, store: PairingStore): Keys {
        val out = sock.getOutputStream()
        val input = sock.getInputStream()
        val kp = AudioPacket.generateX25519KeyPair()

        val hello = ByteBuffer.allocate(50).order(ByteOrder.LITTLE_ENDIAN)
        hello.putShort(TYPE.toShort()).put(kp.pubRaw32).put(store.deviceId)
        out.write(hello.array())

        val reply = readExact(input, 51)
        val type = ByteBuffer.wrap(reply, 0, 2).order(ByteOrder.LITTLE_ENDIAN).short.toInt() and 0xFFFF
        if (type != TYPE) throw IllegalStateException("The other side runs a different version of AudioBridge.")

        val peerPub = reply.copyOfRange(2, 34)
        val peerId = reply.copyOfRange(34, 50)
        val pc = store.find(PairingStore.toHex(peerId))
            ?: throw WrongDeviceException("That PC is not paired with this phone.")
        if (reply[50].toInt() != 0) throw NotPairedException("${pc.name} no longer has a pairing with this phone.")

        val okm = derive(kp.privRaw32, peerPub, pc.key, clientId = store.deviceId, serverId = peerId)
        val kC = okm.copyOfRange(44, 76)
        val kS = okm.copyOfRange(76, 108)

        out.write(AudioPacket.hmac(kC, kp.pubRaw32 + peerPub))
        val proof = try {
            readExact(input, 32)
        } catch (e: EOFException) {
            throw NotPairedException("The pairing with ${pc.name} doesn't match.")
        }
        if (!MessageDigest.isEqual(proof, AudioPacket.hmac(kS, kp.pubRaw32 + peerPub))) {
            throw NotPairedException("The pairing with ${pc.name} doesn't match.")
        }
        return Keys(okm.copyOfRange(0, 32), okm.copyOfRange(32, 44), pc)
    }

    /** A PC connects to this phone. Throws unless it is a PC this phone is paired with. */
    fun server(sock: Socket, store: PairingStore): Keys {
        val out = sock.getOutputStream()
        val input = sock.getInputStream()

        val hello = readExact(input, 50)
        val type = ByteBuffer.wrap(hello, 0, 2).order(ByteOrder.LITTLE_ENDIAN).short.toInt() and 0xFFFF
        if (type != TYPE) throw IllegalStateException("The other side runs a different version of AudioBridge.")

        val peerPub = hello.copyOfRange(2, 34)
        val peerId = hello.copyOfRange(34, 50)
        val pc = store.find(PairingStore.toHex(peerId))

        val kp = AudioPacket.generateX25519KeyPair()
        val reply = ByteBuffer.allocate(51).order(ByteOrder.LITTLE_ENDIAN)
        reply.putShort(TYPE.toShort()).put(kp.pubRaw32).put(store.deviceId).put(if (pc != null) 0 else 1)
        out.write(reply.array())

        if (pc == null) throw NotPairedException("It is not a PC this phone is paired with.")

        val okm = derive(kp.privRaw32, peerPub, pc.key, clientId = peerId, serverId = store.deviceId)
        val kC = okm.copyOfRange(44, 76)
        val kS = okm.copyOfRange(76, 108)

        val proof = readExact(input, 32)
        if (!MessageDigest.isEqual(proof, AudioPacket.hmac(kC, peerPub + kp.pubRaw32))) {
            throw NotPairedException("Its pairing with this phone doesn't match.")
        }
        out.write(AudioPacket.hmac(kS, peerPub + kp.pubRaw32))
        return Keys(okm.copyOfRange(0, 32), okm.copyOfRange(32, 44), pc)
    }

    // 108 bytes: AES key (32) | base nonce (12) | client proof key (32) | server proof key (32)
    private fun derive(myPriv: ByteArray, peerPub: ByteArray, pairKey: ByteArray, clientId: ByteArray, serverId: ByteArray): ByteArray {
        val shared = AudioPacket.deriveX25519Shared(myPriv, peerPub)
        return AudioPacket.hkdfSha256(shared + pairKey, SALT, clientId + serverId, 108)
    }

    fun readExact(input: InputStream, count: Int): ByteArray {
        val buf = ByteArray(count)
        var offset = 0
        while (offset < count) {
            val n = input.read(buf, offset, count - offset)
            if (n < 0) throw EOFException("Connection closed during the handshake")
            offset += n
        }
        return buf
    }
}

/**
 * Pairing mode: shows a 6-digit code and waits for a PC that knows it. Only a PC whose user
 * typed this exact code gets paired; any other attempt is dropped.
 *
 * @param onCode   the code to show (called again if it is replaced after wrong attempts)
 * @param onPaired a PC was paired and stored
 */
class PairingServer(
    private val store: PairingStore,
    private val onCode: (String) -> Unit,
    private val onPaired: (PairedPc) -> Unit,
) {
    @Volatile private var stopped = false
    private var server: ServerSocket? = null
    private val random = SecureRandom()

    /** False if the pairing port could not be opened. */
    fun start(): Boolean {
        val s = try {
            ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(PORT))
            }
        } catch (e: Exception) {
            return false
        }
        server = s
        Thread({ acceptLoop(s) }, "PairingServer").start()
        return true
    }

    private fun newCode(): String = "%06d".format(random.nextInt(1_000_000))

    private fun acceptLoop(s: ServerSocket) {
        var code = newCode()
        var wrongAttempts = 0
        onCode(code)

        while (!stopped) {
            val sock = try {
                s.accept()
            } catch (e: Exception) {
                if (stopped) return
                continue
            }
            try {
                sock.soTimeout = 5000
                val pc = handle(sock, code)
                if (pc != null) {
                    store.add(pc)
                    onPaired(pc)
                    return
                }
                // A wrong code. A few are fine (typos, a colleague's PC trying its own code
                // against every phone); many in a row look like guessing, so change the code.
                if (++wrongAttempts >= MAX_WRONG_ATTEMPTS) {
                    wrongAttempts = 0
                    code = newCode()
                    onCode(code)
                }
            } catch (e: Exception) {
                Log.d(TAG, "Pairing attempt failed: ${e.message}")
            } finally {
                try { sock.close() } catch (_: Exception) {}
            }
        }
    }

    /** Returns the PC if it proved it knows [code], else null. */
    private fun handle(sock: Socket, code: String): PairedPc? {
        val input = sock.getInputStream()
        val out = sock.getOutputStream()

        val head = Handshake.readExact(input, 4 + 32 + 16 + 1)
        if (!head.copyOfRange(0, 4).contentEquals(MAGIC)) throw IllegalStateException("not a pairing request")
        val pcPub = head.copyOfRange(4, 36)
        val pcId = head.copyOfRange(36, 52)
        val pcName = String(Handshake.readExact(input, head[52].toInt() and 0xFF), Charsets.UTF_8).take(40)

        val kp = AudioPacket.generateX25519KeyPair()
        val myName = store.deviceName.toByteArray(Charsets.UTF_8).let { if (it.size > 120) it.copyOf(120) else it }
        out.write(MAGIC + kp.pubRaw32 + store.deviceId + byteArrayOf(myName.size.toByte()) + myName)

        val shared = AudioPacket.deriveX25519Shared(kp.privRaw32, pcPub)
        val okm = AudioPacket.hkdfSha256(shared + code.toByteArray(Charsets.US_ASCII), SALT, pcId + store.deviceId, 96)
        val kPc = okm.copyOfRange(0, 32)
        val kPhone = okm.copyOfRange(32, 64)

        val proof = Handshake.readExact(input, 32)
        if (!MessageDigest.isEqual(proof, AudioPacket.hmac(kPc, pcPub + kp.pubRaw32))) return null

        out.write(AudioPacket.hmac(kPhone, pcPub + kp.pubRaw32))
        out.flush()
        return PairedPc(PairingStore.toHex(pcId), pcName.ifBlank { "PC" }, okm.copyOfRange(64, 96))
    }

    fun stop() {
        stopped = true
        try { server?.close() } catch (_: Exception) {} // unblocks accept()
        server = null
    }

    companion object {
        const val PORT = 12346
        private const val TAG = "AudioBridgePairing"
        private const val MAX_WRONG_ATTEMPTS = 5
        private val MAGIC = "ABP1".toByteArray(Charsets.US_ASCII)
        private val SALT = "audiobridge-pair-v1".toByteArray(Charsets.UTF_8)
    }
}
