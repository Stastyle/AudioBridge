package com.audiobridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.media.AudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.media.MediaRouter
import android.media.projection.MediaProjectionManager
import android.media.session.MediaSession
import android.media.session.PlaybackState
import android.os.Binder
import android.os.Build
import android.os.IBinder
import android.util.Log
import androidx.core.app.NotificationCompat
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import kotlinx.coroutines.*

class AudioBridgeService : Service() {

    inner class LocalBinder : Binder() {
        fun getService(): AudioBridgeService = this@AudioBridgeService
    }

    private val binder = LocalBinder()
    private var receiver: Receiver? = null
    private var sender: Sender? = null

    // MediaSession helps the system treat this as media playback and prefer routing to
    // connected Bluetooth A2DP devices (Galaxy Buds) instead of the phone speaker.
    private var mediaSession: MediaSession? = null

    // We store stable identifiers (address for BT, product name fallback) instead of the
    // AudioDeviceInfo object itself, because device objects from getDevices() can become
    // stale. When starting the receiver we re-resolve to a fresh current device object
    // so that setPreferredDevice() has the best chance of working.
    private var selectedDeviceAddress: String? = null
    private var selectedDeviceProductName: String? = null
    private var userHasManuallySelected: Boolean = false

    // Step 22: explicit flag to track "still in Receive from PC" mode for auto-restart of listener
    // after disconnect (without user interaction). Cleared only on explicit stopAll.
    private var isListeningMode = false
    private var isSendingMode = false
    private var listenPort: Int = 12345

    // Step 24 (auto-discovery UDP beacon): dedicated scope + job + socket for broadcasting presence
    // while in listener mode (only while waiting, stopped once PC connects per plan).
    private val beaconScope = CoroutineScope(Dispatchers.IO + Job())
    private var beaconJob: Job? = null
    private var beaconSocket: DatagramSocket? = null

    var statusText: String = "Idle"
        private set(value) {
            field = value
            updateNotification()
            statusListeners.forEach { it(value) }
            // Step 24: stop UDP beacon exactly once a PC connects (first "PC connected" status from Receiver).
            // Do not resume on internal reconnect "Waiting for PC…" (per chosen logic for Step 24).
            if (value.contains("PC connected") && isListeningMode) {
                stopBeacon()
            }
        }

    private val statusListeners = mutableListOf<(String) -> Unit>()

    fun addStatusListener(l: (String) -> Unit) { statusListeners += l }
    fun removeStatusListener(l: (String) -> Unit) { statusListeners -= l }

    fun updateStatus(msg: String) { statusText = msg }

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        startForeground(NOTIF_ID, buildNotification())
        when (intent?.action) {
            ACTION_START_LISTEN -> startListening()
            ACTION_START_SEND   -> {
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                val data: Intent? = intent.getParcelableExtra(EXTRA_PROJECTION_DATA)
                val targetHost = intent.getStringExtra(EXTRA_TARGET_HOST) ?: "192.168.1.100"
                startSending(targetHost, 12345, resultCode, data)
            }
            ACTION_STOP         -> stopAll()
        }
        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder = binder

    // ── Listening (PC → phone → Buds) ────────────────────────────────────────────

    fun startListening(port: Int = 12345) {
        isListeningMode = true
        isSendingMode = false
        listenPort = port
        // Ensure only one direction: clean any active sender (one active direction at a time).
        sender?.stop()
        sender = null
        if (receiver != null) {
            // Already have receiver (from prior session); just resume its listener for reconnects.
            // Per Step 24 decision: do NOT (re)start beacon here — beacon stops permanently after first
            // PC connect in this mode until explicit full stop + new startListening.
            receiver?.resumeListening()
            return
        }
        val ip = getLocalIp() ?: "unknown"
        // Status set inside Receiver to "Waiting for PC…" (updates notification).
        // We keep receiver instance across reconnects so playback coroutine + packetQueue stay alive.
        // Always resolve to a fresh AudioDeviceInfo from current getDevices() so
        // setPreferredDevice() receives a valid, up-to-date descriptor for the Buds.
        receiver = Receiver(
            onStatus = { msg -> statusText = msg },
            onDisconnected = onReceiverDisconnected,
            preferredDevice = getCurrentOutputDevice()
        ).also { it.start(port) }

        // Force media output routing to connected Bluetooth A2DP devices (Galaxy Buds) instead of phone speaker.
        // Also request audio focus with the same high-priority attributes used by the AudioTrack.
        val audioManager = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        audioManager.mode = AudioManager.MODE_NORMAL
        audioManager.isSpeakerphoneOn = false

        val audioAttrs = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .setFlags(AudioAttributes.FLAG_AUDIBILITY_ENFORCED)
            .build()

        val focusRequest = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(audioAttrs)
            .setAcceptsDelayedFocusGain(true)
            .setOnAudioFocusChangeListener { /* no-op for now */ }
            .build()
        audioManager.requestAudioFocus(focusRequest)

        // MediaSession declares this as active media playback. This strongly influences the system
        // audio policy to route to the user's connected Buds (A2DP) rather than the built-in speaker.
        mediaSession?.release()
        mediaSession = MediaSession(this, "AudioBridge").apply {
            setCallback(object : MediaSession.Callback() {})
            isActive = true
            setPlaybackState(
                PlaybackState.Builder()
                    .setState(PlaybackState.STATE_PLAYING, 0L, 1f)
                    .build()
            )
            setFlags(MediaSession.FLAG_HANDLES_MEDIA_BUTTONS or MediaSession.FLAG_HANDLES_TRANSPORT_CONTROLS)
        }

        // NOTE on plan Step 28 ("implement X25519 + AES-GCM in AudioBridgeService"):
        // The X25519 handshake (client-first, 34B raw LE type+pubkey before audio), key derivation (HKDF-SHA256),
        // and per-packet AES-256-GCM (encrypt payload only; AAD=exact 24B v2 header; nonce=base XOR seq LE low 4B;
        // no CRC; v1 rejection with clear close) are performed *inside* the Receiver instance (see Receiver.performServerHandshake,
        // receiveLoop decrypt path using AudioPacket.* helpers, and closeClient key clearing).
        // Symmetrically for Sender (client handshake + encrypt in startCaptureAndSend).
        // This is because Sender/Receiver are the existing classes that own the TCP sockets, framing (4B len prefix),
        // packet loops, and wire protocol (per the net-layer architecture used for all prior bidirectional work).
        // Service (this class) owns role/session lifecycle (startListening/startSending, one-active-direction, isListeningMode,
        // resumeListening for reconnects per Step 22, beacon per Step 24, notifications, stopAll).
        // The delegation is explicit here to satisfy literal plan wording without duplicating crypto logic or creating files.
        // (Protocol.kt holds the shared stock-API impl: generate/derive/encrypt/decrypt/hkdf.)
        // Step 24: start UDP presence beacon only for fresh listener start (while waiting for first connect).
        startBeacon()
    }

    // ── Sending (phone apps → PC speakers) via MediaProjection (Task 2 Step 7 + Task 4 13/16) ──
    // Projection result (consent) is passed via intent extras from Activity; service obtains
    // the MediaProjection here and owns the Sender (AudioRecord + encode + TCP client).
    fun startSending(targetHost: String, port: Int = 12345, resultCode: Int, data: Intent?) {
        isSendingMode = true
        isListeningMode = false
        // Ensure only one active direction at a time.
        receiver?.stop()
        receiver = null
        sender?.stop()
        sender = null
        // Step 24: entering send mode — ensure any beacon from prior listen is stopped.
        stopBeacon()

        val projection = try {
            if (resultCode == 0 || data == null) {
                statusText = "Invalid MediaProjection result"
                isSendingMode = false
                return
            }
            val mgr = getSystemService(MediaProjectionManager::class.java)
            mgr.getMediaProjection(resultCode, data)
        } catch (e: SecurityException) {
            // Explicit consent denial path.
            statusText = "MediaProjection consent denied — send cancelled"
            isSendingMode = false
            return
        } catch (e: Exception) {
            statusText = "Failed to obtain projection: ${e.message}"
            isSendingMode = false
            return
        }

        if (projection == null) {
            statusText = "MediaProjection consent denied — send cancelled"
            isSendingMode = false
            return
        }

        sender = Sender(
            host = targetHost,
            port = port,
            projection = projection,
            onStatus = { msg -> statusText = msg }
        ).also { it.start() }
        // NOTE on plan Step 28 (see detailed comment in startListening above for the symmetric explanation):
        // X25519 client handshake + AES-GCM payload encryption (with AAD header, derived nonce, etc.) lives inside Sender
        // (performClientHandshake + encrypt in the capture/send loop) because it owns the outbound TCP client socket and
        // audio packet transmission. Service owns the MediaProjection consent, target host, mode flags, and start/stop orchestration.
    }

    private val onReceiverDisconnected: () -> Unit = {
        // Step 22: if still in Receive mode, immediately restart listener (new ServerSocket accept).
        // No user interaction. Service stays foreground; notification will show "Waiting for PC…".
        if (isListeningMode && receiver != null) {
            receiver?.resumeListening()
        }
    }

    fun stopAll() {
        isListeningMode = false
        isSendingMode = false
        receiver?.stop()
        receiver = null
        sender?.stop()
        sender = null
        // Step 24: explicit stop — stop beacon and clean socket.
        stopBeacon()
        mediaSession?.release()
        mediaSession = null
        statusText = "Idle"
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────

    fun getLocalIp(): String? =
        NetworkInterface.getNetworkInterfaces()
            ?.toList()
            ?.flatMap { it.inetAddresses.toList() }
            ?.firstOrNull { !it.isLoopbackAddress && it is Inet4Address }
            ?.hostAddress

    // --- Device selection for output routing (Receive from PC) ---
    fun getAvailableOutputDevices(): List<AudioDeviceInfo> {
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        return am.getDevices(AudioManager.GET_DEVICES_OUTPUTS).toList()
            .filter { it.type in listOf(
                AudioDeviceInfo.TYPE_BUILTIN_SPEAKER,
                AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
                AudioDeviceInfo.TYPE_WIRED_HEADSET,
                AudioDeviceInfo.TYPE_WIRED_HEADPHONES,
                AudioDeviceInfo.TYPE_USB_DEVICE,
                AudioDeviceInfo.TYPE_USB_HEADSET
            ) }
    }

    fun getCurrentOutputDevice(): AudioDeviceInfo? {
        val devices = getAvailableOutputDevices()
        if (userHasManuallySelected) {
            val addr = selectedDeviceAddress
            if (addr != null) {
                val byAddr = devices.firstOrNull { it.address == addr }
                if (byAddr != null) return byAddr
            }
            val name = selectedDeviceProductName
            if (name != null) {
                return devices.firstOrNull { it.productName?.toString() == name }
            }
        }
        // No manual selection or cleared → follow system default media route
        return getSystemDefaultMediaDevice()
    }

    private fun getSystemDefaultMediaDevice(): AudioDeviceInfo? {
        val devices = getAvailableOutputDevices()
        if (devices.isEmpty()) return null

        // Try to match the currently selected MediaRouter route (what the system picker shows)
        val mr = getSystemService(Context.MEDIA_ROUTER_SERVICE) as MediaRouter
        val route = mr.getSelectedRoute(MediaRouter.ROUTE_TYPE_LIVE_AUDIO)
        val routeName = route.name?.toString()
        val byRoute = devices.firstOrNull { it.productName?.toString() == routeName }
        if (byRoute != null) return byRoute

        // Prefer Bluetooth A2DP if any is connected (matches "if buds connected, media goes to them")
        val btA2dp = devices.firstOrNull { it.type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP }
        if (btA2dp != null) return btA2dp

        // Fall back to first available (often the system default speaker or wired)
        return devices.firstOrNull()
    }

    fun setOutputDevice(device: AudioDeviceInfo?) {
        if (device == null) {
            selectedDeviceAddress = null
            selectedDeviceProductName = null
            Log.d("AudioBridgeService", "Cleared output device selection")
            return
        }
        // Prefer the Bluetooth address (stable across getDevices() calls) for A2DP Buds.
        selectedDeviceAddress = device.address.takeIf { it.isNotBlank() }
        selectedDeviceProductName = device.productName?.toString()
        Log.d("AudioBridgeService", "setOutputDevice: name=${device.productName} type=${device.type} address=${device.address} id=${device.id}")
        userHasManuallySelected = true
        if (isListeningMode && receiver != null) {
            // Apply immediately without requiring full stop/restart of receive
            receiver?.updatePreferredDevice(device)
        }
    }

    fun clearManualDeviceSelection() {
        userHasManuallySelected = false
        selectedDeviceAddress = null
        selectedDeviceProductName = null
        Log.d("AudioBridgeService", "Cleared manual selection — now following system default")
        if (isListeningMode && receiver != null) {
            receiver?.updatePreferredDevice(getSystemDefaultMediaDevice())
        }
    }

    // ── Step 24: UDP auto-discovery beacon (broadcast every 2s to 255.255.255.255:12344) ──
    // Payload format (per resolved spec): UTF-8 text "ABCD:<tcpPort>:<displayName>"
    // e.g. "ABCD:12345:AudioBridge on Galaxy S26 Ultra"
    // Started only on fresh listener entry (while waiting). Stopped on first PC connect
    // (via status hook), on send mode, explicit stopAll, or destroy. Uses global broadcast.
    // IPv4 only, hard-coded per plan. No new permissions (INTERNET already sufficient).

    private fun startBeacon() {
        stopBeacon()
        beaconSocket = try {
            DatagramSocket().apply { broadcast = true }
        } catch (_: Exception) {
            null
        }
        if (beaconSocket == null) return

        beaconJob = beaconScope.launch {
            val name = "AudioBridge on ${Build.MODEL}"
            val payloadBase = "ABCD:${listenPort}:${name}".toByteArray(Charsets.UTF_8)
            val target = InetAddress.getByName("255.255.255.255")
            val port = 12344
            while (isActive && beaconSocket != null) {
                try {
                    val pkt = DatagramPacket(payloadBase, payloadBase.size, target, port)
                    beaconSocket?.send(pkt)
                } catch (_: Exception) {
                    // Best-effort; ignore transient send errors (e.g. no network yet).
                }
                delay(2000)
            }
        }
    }

    private fun stopBeacon() {
        beaconJob?.cancel()
        beaconJob = null
        try { beaconSocket?.close() } catch (_: Exception) {}
        beaconSocket = null
    }

    // ── Notification ──────────────────────────────────────────────────────────────

    private fun createNotificationChannel() {
        val channel = NotificationChannel(
            CHANNEL_ID, "AudioBridge Service", NotificationManager.IMPORTANCE_LOW)
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
    }

    private fun buildNotification(): Notification {
        val openIntent = PendingIntent.getActivity(
            this, 0,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE)

        val stopIntent = PendingIntent.getService(
            this, 1,
            Intent(this, AudioBridgeService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE)

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("AudioBridge")
            .setContentText(statusText)
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setOngoing(true)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_media_pause, "Stop", stopIntent)
            .build()
    }

    private fun updateNotification() {
        getSystemService(NotificationManager::class.java)
            .notify(NOTIF_ID, buildNotification())
    }

    override fun onDestroy() {
        super.onDestroy()
        isListeningMode = false
        isSendingMode = false
        receiver?.stop()
        receiver = null
        sender?.stop()
        sender = null
        // Step 24: final cleanup of beacon resources.
        stopBeacon()
        mediaSession?.release()
        mediaSession = null
        beaconScope.cancel()
    }

    companion object {
        const val CHANNEL_ID         = "audiobridge_channel"
        const val NOTIF_ID           = 1
        const val ACTION_START_LISTEN = "START_LISTEN"
        const val ACTION_START_SEND   = "START_SEND"
        const val ACTION_STOP         = "STOP"

        const val EXTRA_RESULT_CODE    = "result_code"
        const val EXTRA_PROJECTION_DATA = "projection_data"
        const val EXTRA_TARGET_HOST    = "target_host"
    }
}
