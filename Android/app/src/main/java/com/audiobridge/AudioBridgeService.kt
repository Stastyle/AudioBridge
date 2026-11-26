package com.audiobridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.media.MediaRouter
import android.media.projection.MediaProjectionManager
import android.media.session.MediaSession
import android.media.session.PlaybackState
import android.net.wifi.WifiManager
import android.os.Binder
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.SocketAddress
import java.net.SocketTimeoutException

enum class BridgeMode { IDLE, RECEIVING, SENDING }

/** Everything the screen needs to know. Changes only on the main thread. */
data class BridgeState(
    val mode: BridgeMode = BridgeMode.IDLE,
    /** True once the other side is connected and audio is flowing. */
    val connected: Boolean = false,
    /** A note from the connection: what went wrong last, or empty. */
    val detail: String = "",
    /** Why the last attempt stopped by itself (shown while idle), or null. */
    val error: String? = null,
    /** Where "Phone sound → PC" connects to. Filled in by discovery, or typed by the user. */
    val pcHost: String = "",
    val pcName: String = "",
    /** Unused since the two devices follow each other; kept so older saved state still reads. */
    val pcVisible: Boolean = false,
    /**
     * The user chose "Phone sound → PC" on the PC. Only the screen can continue from here,
     * because Android asks for the user's consent before every capture.
     */
    val sendRequested: Boolean = false,
    /** Names of the PCs this phone is paired with. Empty: nothing can start until one is paired. */
    val pairedPcs: List<String> = emptyList(),
    /** Non-null while pairing mode is on: the code to type on the PC. */
    val pairingCode: String? = null,
)

/**
 * Owns the audio session so it survives the screen being closed: one direction at a time,
 * a foreground notification while active, and the discovery that lets the PC and the phone
 * find each other without anyone typing an address.
 */
class AudioBridgeService : Service() {

    inner class LocalBinder : Binder() {
        fun getService(): AudioBridgeService = this@AudioBridgeService
    }

    private val binder = LocalBinder()
    private val main = Handler(Looper.getMainLooper())
    private val io = CoroutineScope(Dispatchers.IO + SupervisorJob())
    private lateinit var prefs: SharedPreferences
    private lateinit var store: PairingStore
    private var pairingServer: PairingServer? = null

    private var receiver: Receiver? = null
    private var sender: Sender? = null
    private var mediaSession: MediaSession? = null
    private var focusRequest: AudioFocusRequest? = null
    private var uiBound = false
    @Volatile private var pcPort = PORT

    // Output device chosen by hand for "PC sound → Phone". Stored as stable identifiers because
    // AudioDeviceInfo objects go stale; they are re-resolved from the current device list.
    private var selectedDeviceAddress: String? = null
    private var selectedDeviceProductName: String? = null
    private var userHasManuallySelected = false

    @Volatile
    var state = BridgeState()
        private set

    private val stateListeners = mutableListOf<(BridgeState) -> Unit>()

    /** The listener is called on the main thread, immediately with the current state. */
    fun addStateListener(l: (BridgeState) -> Unit) {
        stateListeners += l
        l(state)
    }

    fun removeStateListener(l: (BridgeState) -> Unit) {
        stateListeners -= l
    }

    /** Every state change goes through here, on the main thread. */
    private fun update(change: (BridgeState) -> BridgeState) {
        if (Looper.myLooper() != Looper.getMainLooper()) {
            main.post { update(change) }
            return
        }
        val next = change(state)
        if (next == state) return
        state = next
        stateListeners.toList().forEach { it(next) }
        if (next.mode != BridgeMode.IDLE) updateNotification()
        refreshBackgroundWork()
    }

    override fun onCreate() {
        super.onCreate()
        prefs = getSharedPreferences("audiobridge", Context.MODE_PRIVATE)
        store = PairingStore(applicationContext, prefs)
        state = state.copy(
            pcHost = prefs.getString(PREF_PC_HOST, "") ?: "",
            pcName = prefs.getString(PREF_PC_NAME, "") ?: "",
            pairedPcs = store.pairedPcs().map { it.name },
        )
        createNotificationChannel()
        startAnnouncer()
    }

    override fun onBind(intent: Intent?): IBinder {
        uiBound = true
        refreshBackgroundWork()
        return binder
    }

    override fun onRebind(intent: Intent?) {
        uiBound = true
        refreshBackgroundWork()
    }

    override fun onUnbind(intent: Intent?): Boolean {
        uiBound = false
        stopPairing() // the code is only valid while its screen is open
        refreshBackgroundWork()
        return true // so onRebind is called next time
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // EXTRA_FOLLOW: this start only follows a choice made on the PC. Without it, the user
        // chose here, and the PC is told to follow.
        val follows = intent?.getBooleanExtra(EXTRA_FOLLOW, false) == true
        when (intent?.action) {
            ACTION_START_LISTEN -> {
                clearSendRequest()
                if (goForeground(ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)) {
                    startListening()
                    if (follows) announceNow() else userChanged()
                }
            }
            ACTION_START_SEND -> {
                clearSendRequest()
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                @Suppress("DEPRECATION")
                val data: Intent? = intent.getParcelableExtra(EXTRA_PROJECTION_DATA)
                // Android 14+ insists on a "mediaProjection" foreground service before the capture grant is used.
                if (goForeground(ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)) {
                    startSending(resultCode, data)
                    if (follows) announceNow() else userChanged()
                }
            }
            ACTION_STOP -> stopAll()
            else -> if (state.mode == BridgeMode.IDLE) stopSelf()
        }
        return START_NOT_STICKY
    }

    private fun goForeground(type: Int): Boolean = try {
        ServiceCompat.startForeground(this, NOTIF_ID, buildNotification(), type)
        true
    } catch (e: Exception) {
        Log.e(TAG, "startForeground failed", e)
        fail("Android didn't allow AudioBridge to keep running in the background (${e.message}).")
        false
    }

    // ── PC sound → Phone ──────────────────────────────────────────────────────────

    private fun startListening() {
        stopWorkers()
        stopPairing()
        if (store.pairedPcs().isEmpty()) {
            fail("Pair this phone with your PC first.")
            return
        }

        lateinit var r: Receiver
        r = Receiver(
            store = store,
            onState = { connected, detail ->
                update { s -> if (receiver !== r) s else s.copy(connected = connected, detail = detail) }
            },
            onFatal = { message -> main.post { if (receiver === r) fail(message) } },
            preferredDevice = getCurrentOutputDevice(),
        )
        receiver = r
        update { it.copy(mode = BridgeMode.RECEIVING, connected = false, detail = "", error = null) }

        // Tell Android this is media playback, so it is routed to the connected Bluetooth
        // headphones rather than the phone speaker.
        val audioManager = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        audioManager.mode = AudioManager.MODE_NORMAL
        val attrs = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .build()
        val focus = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(attrs)
            .setAcceptsDelayedFocusGain(true)
            .setOnAudioFocusChangeListener { }
            .build()
        audioManager.requestAudioFocus(focus)
        focusRequest = focus

        mediaSession = MediaSession(this, "AudioBridge").apply {
            setCallback(object : MediaSession.Callback() {})
            setPlaybackState(
                PlaybackState.Builder()
                    .setState(PlaybackState.STATE_PLAYING, 0L, 1f)
                    .build()
            )
            isActive = true
        }

        r.start(PORT)
    }

    // ── Phone sound → PC ──────────────────────────────────────────────────────────

    private fun startSending(resultCode: Int, data: Intent?) {
        stopWorkers()
        stopPairing()
        if (store.pairedPcs().isEmpty()) {
            fail("Pair this phone with your PC first.")
            return
        }

        val projection = try {
            if (data == null) null
            else getSystemService(MediaProjectionManager::class.java).getMediaProjection(resultCode, data)
        } catch (e: Exception) {
            Log.e(TAG, "getMediaProjection failed", e)
            null
        }
        if (projection == null) {
            fail("Android didn't grant the sound capture. Tap “Phone sound → PC” again and allow it.")
            return
        }

        lateinit var s: Sender
        s = Sender(
            host = state.pcHost,
            port = pcPort,
            store = store,
            projection = projection,
            onState = { connected, detail ->
                update { st -> if (sender !== s) st else st.copy(connected = connected, detail = detail) }
            },
            onFatal = { message -> main.post { if (sender === s) fail(message) } },
        )
        sender = s
        update { it.copy(mode = BridgeMode.SENDING, connected = false, detail = "", error = null) }
        s.start()
    }

    // ── stopping ──────────────────────────────────────────────────────────────────

    /** The user pressed Stop here (button or notification): stop, and tell the PC to stop too. */
    fun stopAll() {
        stopQuietly()
        userChanged()
    }

    /** Stops whatever is running and returns to idle, without telling the PC anything new. */
    private fun stopQuietly() {
        clearSendRequest()
        stopWorkers()
        update { it.copy(mode = BridgeMode.IDLE, connected = false, detail = "", error = null) }
        leaveForeground()
    }

    /** Something ended the session by itself: go idle and keep the reason on screen. */
    private fun fail(message: String) {
        clearSendRequest()
        stopWorkers()
        update { it.copy(mode = BridgeMode.IDLE, connected = false, detail = "", error = message) }
        leaveForeground()
        // Counts as a Stop for the PC too; otherwise it would keep asking this phone to try again.
        userChanged()
    }

    /** Lets the screen show a problem that happened before the service was even started. */
    fun reportProblem(message: String) {
        update { it.copy(error = message) }
    }

    private fun stopWorkers() {
        receiver?.stop()
        receiver = null
        sender?.stop()
        sender = null

        mediaSession?.release()
        mediaSession = null
        focusRequest?.let {
            (getSystemService(Context.AUDIO_SERVICE) as AudioManager).abandonAudioFocusRequest(it)
        }
        focusRequest = null
    }

    private fun leaveForeground() {
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    // ── pairing ───────────────────────────────────────────────────────────────────

    /** Shows a pairing code (in [BridgeState.pairingCode]) and waits for the PC to use it. */
    fun startPairing() {
        if (pairingServer != null || state.mode != BridgeMode.IDLE) return

        lateinit var server: PairingServer
        server = PairingServer(
            store = store,
            onCode = { code -> update { s -> if (pairingServer !== server) s else s.copy(pairingCode = code) } },
            onPaired = { pc ->
                main.post {
                    if (pairingServer !== server) return@post
                    stopPairing()
                    update { it.copy(pairedPcs = store.pairedPcs().map { p -> p.name }, error = null) }
                }
            },
        )
        pairingServer = server
        if (!server.start()) {
            pairingServer = null
            update { it.copy(error = "Couldn't start pairing: port ${PairingServer.PORT} on this phone is busy.") }
            return
        }
        update { it.copy(error = null) }
    }

    fun stopPairing() {
        pairingServer?.stop()
        pairingServer = null
        update { it.copy(pairingCode = null) }
    }

    /** Forgets every paired PC. Nothing can connect until a PC is paired again. */
    fun forgetPairedPcs() {
        stopQuietly()
        store.clear()
        prefs.edit().remove(PREF_PC_HOST).remove(PREF_PC_NAME).apply()
        update { it.copy(pairedPcs = emptyList(), pcHost = "", pcName = "", pcVisible = false) }
    }

    // ── staying in step with the PC ───────────────────────────────────────────────
    //
    // Small UDP messages on port 12344, broadcast to the local network (formats in protocol.md):
    //   - state message (see StateMessage): "this is the direction I am in", signed with the
    //     pairing key. Sent every 2 s while a direction is chosen but not connected yet, and a
    //     few times right after any change. Whoever made the more recent choice is followed, so
    //     a direction only has to be picked on one of the two devices.
    //   - pairing beacon "AB3R:<pairingPort>:<device id>:<phone name>" while a code is shown.
    // Everyone on the network hears everything, so only messages from a paired PC, carrying
    // that PC's pairing key, are ever acted on.

    private var announceJob: Job? = null
    @Volatile private var announceContinuous = false
    private val announceBurst = java.util.concurrent.atomic.AtomicInteger(0)
    private var finderJob: Job? = null
    private var finderSocket: DatagramSocket? = null
    private var lastReplyAt = 0L

    /** True while the PC asked for this phone's sound and Android's consent is still outstanding. */
    private var sendPending = false

    private fun modeCode(mode: BridgeMode) = when (mode) {
        BridgeMode.RECEIVING -> StateMessage.PC_TO_PHONE
        BridgeMode.SENDING -> StateMessage.PHONE_TO_PC
        BridgeMode.IDLE -> StateMessage.STOPPED
    }

    /** The user chose a direction (or Stop) on this phone: it is now the latest choice. */
    private fun userChanged() {
        store.bumpEpochs()
        Log.d(TAG, "Chosen here: ${state.mode}. Telling the PC.")
        announceNow()
    }

    /** Say the current state a few times right away, so the PC hears a change immediately. */
    private fun announceNow() {
        announceBurst.set(5)
    }

    /** Starts/stops announcing and listening to match the current state. Main thread. */
    private fun refreshBackgroundWork() {
        val s = state
        announceContinuous = s.pairingCode != null || (s.mode != BridgeMode.IDLE && !s.connected)

        // While connected there is nothing to hear: a PC that changes its mind drops the
        // connection first. While idle, listen only when the app is on screen.
        val listen = (s.mode == BridgeMode.IDLE && uiBound) || (s.mode != BridgeMode.IDLE && !s.connected)
        if (listen) startPcFinder() else stopPcFinder()
    }

    /** What to send right now: one signed state message per paired PC, or the pairing beacon. */
    private fun currentAnnouncements(): List<String> {
        val s = state
        if (s.pairingCode != null) {
            return listOf("$PAIRING_PREFIX${PairingServer.PORT}:${store.deviceIdHex}:${store.deviceName}")
        }
        val mode = modeCode(s.mode)
        val port = if (s.mode == BridgeMode.RECEIVING) PORT else 0
        return store.pairedPcs().map { StateMessage.build(store.deviceIdHex, it.epoch, mode, port, it.key) }
    }

    private fun startAnnouncer() {
        if (announceJob?.isActive == true) return
        announceJob = io.launch {
            var socket: DatagramSocket? = null
            try {
                socket = DatagramSocket().apply { broadcast = true }
                val everyone = InetAddress.getByName("255.255.255.255")
                var ticksSinceSend = 0
                while (isActive) {
                    delay(500)
                    ticksSinceSend++
                    val burst = announceBurst.get() > 0
                    if (burst) announceBurst.decrementAndGet()
                    if (!burst && !(announceContinuous && ticksSinceSend >= 4)) continue
                    ticksSinceSend = 0

                    // Also straight to the PC's last known address, for networks that block broadcasts.
                    val direct = state.pcHost.takeIf { it.matches(Regex("""\d{1,3}(\.\d{1,3}){3}""")) }
                        ?.let { runCatching { InetAddress.getByName(it) }.getOrNull() }
                    for (text in currentAnnouncements()) {
                        val payload = text.toByteArray(Charsets.UTF_8)
                        try {
                            socket.send(DatagramPacket(payload, payload.size, everyone, BEACON_PORT))
                            if (direct != null) socket.send(DatagramPacket(payload, payload.size, direct, BEACON_PORT))
                        } catch (_: Exception) {
                            // No network right now; keep trying.
                        }
                    }
                }
            } catch (_: Exception) {
            } finally {
                try { socket?.close() } catch (_: Exception) {}
            }
        }
    }

    private fun startPcFinder() {
        if (finderJob?.isActive == true) return
        finderJob = io.launch {
            // Without this lock many phones silently drop incoming broadcast packets.
            val wifi = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            val multicastLock = try {
                wifi?.createMulticastLock("audiobridge-discovery")?.apply { setReferenceCounted(false); acquire() }
            } catch (_: Exception) {
                null
            }

            var socket: DatagramSocket? = null
            try {
                socket = DatagramSocket(null as SocketAddress?).apply {
                    reuseAddress = true
                    soTimeout = 2000
                    bind(InetSocketAddress(BEACON_PORT))
                }
                finderSocket = socket

                val buf = ByteArray(512)
                while (isActive) {
                    val packet = DatagramPacket(buf, buf.size)
                    try {
                        socket.receive(packet)
                    } catch (_: SocketTimeoutException) {
                        continue
                    }
                    val text = String(packet.data, 0, packet.length, Charsets.UTF_8).trim()
                    val host = packet.address?.hostAddress ?: continue
                    if (!text.startsWith(StateMessage.PREFIX)) continue

                    // Other people's devices talk on the same network. Only a paired PC counts,
                    // and only if the message really carries its pairing key.
                    val msg = StateMessage.parse(text) ?: continue
                    val pc = store.find(msg.senderId) ?: continue
                    if (!msg.isAuthentic(pc.key)) continue
                    main.post { onPcState(pc.idHex, host, msg) }
                }
            } catch (_: Exception) {
                // Socket closed by stopPcFinder(), or the port is unavailable: discovery just stays off.
            } finally {
                try { socket?.close() } catch (_: Exception) {}
                try { multicastLock?.release() } catch (_: Exception) {}
            }
        }
    }

    private fun stopPcFinder() {
        finderJob?.cancel()
        finderJob = null
        try { finderSocket?.close() } catch (_: Exception) {} // unblocks receive()
        finderSocket = null
    }

    /** A paired PC said which direction it is in. Main thread. */
    private fun onPcState(pcId: String, host: String, msg: StateMessage.Parsed) {
        val pc = store.find(pcId) ?: return
        val mine = modeCode(state.mode)
        val differs = msg.mode != mine

        // The more recent choice wins. With equal counts (one side restarted, or this phone is
        // still waiting for Android's consent), a running direction beats "stopped", and
        // otherwise the lower device ID decides.
        val pcWins = msg.epoch > pc.epoch ||
            (msg.epoch == pc.epoch && differs &&
                (mine == StateMessage.STOPPED ||
                    (msg.mode != StateMessage.STOPPED && msg.senderId < store.deviceIdHex)))

        if (pcWins) {
            if (msg.epoch != pc.epoch) store.setEpoch(pcId, msg.epoch)
            // While Android's consent for "Phone sound → PC" is outstanding the PC keeps
            // repeating its request; it has been acted on already.
            val alreadyAsked = msg.mode == StateMessage.PHONE_TO_PC && sendPending
            if (differs && !alreadyAsked) follow(msg.mode, host, msg.port, pc.name)
        } else if (msg.epoch < pc.epoch || differs) {
            // The PC is behind (it missed our last change). Tell it again, at most once a second.
            val now = SystemClock.elapsedRealtime()
            if (now - lastReplyAt >= 1000) {
                lastReplyAt = now
                announceBurst.compareAndSet(0, 1)
            }
            return
        }

        // Same direction on both sides. For "Phone sound → PC" the message also says where the
        // PC is listening right now.
        if (msg.mode == StateMessage.PHONE_TO_PC && msg.port > 0) onPcFound(host, msg.port, pc.name)
    }

    /** Switches this phone to the direction the user chose on the PC. */
    private fun follow(mode: Int, host: String, port: Int, pcName: String) {
        Log.d(TAG, "Following $pcName: mode $mode (this phone was ${state.mode}).")
        when (mode) {
            StateMessage.PC_TO_PHONE -> {
                clearSendRequest()
                if (state.mode == BridgeMode.SENDING) {
                    // Already a foreground service: switch in place.
                    stopWorkers()
                    if (goForeground(ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)) startListening()
                    announceNow()
                } else {
                    try {
                        startForegroundService(
                            Intent(this, AudioBridgeService::class.java)
                                .setAction(ACTION_START_LISTEN)
                                .putExtra(EXTRA_FOLLOW, true)
                        )
                    } catch (e: Exception) {
                        Log.w(TAG, "Couldn't follow the PC from the background", e)
                    }
                }
            }

            StateMessage.PHONE_TO_PC -> {
                if (port > 0) onPcFound(host, port, pcName)
                if (state.mode == BridgeMode.RECEIVING) {
                    stopWorkers()
                    update { it.copy(mode = BridgeMode.IDLE, connected = false, detail = "", error = null) }
                }
                // Android wants the user's consent for every capture, so the screen has to ask.
                if (!sendPending) {
                    sendPending = true
                    update { it.copy(sendRequested = true, error = null) }
                    if (uiBound) {
                        leaveForegroundIfIdle()
                    } else {
                        showOpenToSendNotification(pcName)
                    }
                }
            }

            else -> {
                if (state.mode != BridgeMode.IDLE || sendPending) stopQuietly()
            }
        }
    }

    /** The screen is about to ask for Android's consent (it saw [BridgeState.sendRequested]). */
    fun takeSendRequest() {
        update { it.copy(sendRequested = false) }
    }

    /** The user did not let the phone's sound be captured. Tells the PC to stop waiting. */
    fun declineSend() {
        val wasPending = sendPending
        clearSendRequest()
        if (wasPending) userChanged()
    }

    private fun clearSendRequest() {
        sendPending = false
        update { it.copy(sendRequested = false) }
        try {
            getSystemService(NotificationManager::class.java).cancel(NOTIF_OPEN_ID)
        } catch (_: Exception) {
        }
    }

    private fun leaveForegroundIfIdle() {
        if (state.mode == BridgeMode.IDLE) {
            ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        }
    }

    /** The PC asked for this phone's sound while the app is not on screen: only the user can allow it. */
    private fun showOpenToSendNotification(pcName: String) {
        val open = PendingIntent.getActivity(
            this, 2,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_NEW_TASK),
            PendingIntent.FLAG_IMMUTABLE
        )
        val notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("$pcName is waiting for this phone's sound")
            .setContentText("Tap to open AudioBridge and allow it.")
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setAutoCancel(true)
            .setContentIntent(open)
            .build()
        // The session that was running is over; this replaces its notification.
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        try {
            getSystemService(NotificationManager::class.java).notify(NOTIF_OPEN_ID, notification)
        } catch (_: Exception) {
            // Notifications are not allowed; the request is shown when the app is opened.
        }
        stopSelf()
    }

    private fun onPcFound(host: String, port: Int, name: String) {
        pcPort = port
        update { s ->
            if (s.pcHost != host || s.pcName != name) {
                prefs.edit().putString(PREF_PC_HOST, host).putString(PREF_PC_NAME, name).apply()
            }
            // A beacon means a PC is waiting at that address right now, so it wins over whatever
            // address was remembered (PCs get a new address from the router every so often).
            if (s.mode == BridgeMode.SENDING && !s.connected) sender?.setTarget(host, port)
            s.copy(pcHost = host, pcName = name)
        }
    }

    /** The user typed a PC address by hand. */
    fun setPcHost(host: String) {
        val trimmed = host.trim()
        if (trimmed == state.pcHost) return
        pcPort = PORT
        prefs.edit().putString(PREF_PC_HOST, trimmed).putString(PREF_PC_NAME, "").apply()
        if (state.mode == BridgeMode.SENDING && !state.connected) sender?.setTarget(trimmed, PORT)
        update { it.copy(pcHost = trimmed, pcName = "", pcVisible = false) }
    }

    // ── helpers for the screen ────────────────────────────────────────────────────

    /** This phone's address on Wi-Fi (or USB/hotspot tethering), for typing into the PC by hand. */
    fun getLocalIp(): String? {
        val candidates = try {
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()
                .filter { it.isUp && !it.isLoopback }
                .flatMap { nic -> nic.inetAddresses.toList().filterIsInstance<Inet4Address>().map { nic.name to it } }
        } catch (_: Exception) {
            emptyList()
        }
        fun rank(name: String) = when {
            name.startsWith("wlan") -> 0
            name.startsWith("ap") || name.startsWith("swlan") -> 1
            name.startsWith("rndis") || name.startsWith("usb") -> 2
            name.startsWith("rmnet") || name.startsWith("ccmni") -> 9 // mobile data: not reachable from the PC
            else -> 5
        }
        return candidates.minByOrNull { rank(it.first) }?.second?.hostAddress
    }

    fun getAvailableOutputDevices(): List<AudioDeviceInfo> {
        val am = getSystemService(Context.AUDIO_SERVICE) as AudioManager
        return am.getDevices(AudioManager.GET_DEVICES_OUTPUTS).toList()
            .filter {
                it.type in listOf(
                    AudioDeviceInfo.TYPE_BUILTIN_SPEAKER,
                    AudioDeviceInfo.TYPE_BLUETOOTH_A2DP,
                    AudioDeviceInfo.TYPE_WIRED_HEADSET,
                    AudioDeviceInfo.TYPE_WIRED_HEADPHONES,
                    AudioDeviceInfo.TYPE_USB_DEVICE,
                    AudioDeviceInfo.TYPE_USB_HEADSET,
                )
            }
    }

    /** True when the user picked an output device by hand (instead of "Automatic"). */
    fun isOutputDeviceManual(): Boolean = userHasManuallySelected

    fun getCurrentOutputDevice(): AudioDeviceInfo? {
        val devices = getAvailableOutputDevices()
        if (userHasManuallySelected) {
            val addr = selectedDeviceAddress
            if (addr != null) {
                devices.firstOrNull { it.address == addr }?.let { return it }
            }
            val name = selectedDeviceProductName
            if (name != null) {
                devices.firstOrNull { it.productName?.toString() == name }?.let { return it }
            }
        }
        return getSystemDefaultMediaDevice()
    }

    private fun getSystemDefaultMediaDevice(): AudioDeviceInfo? {
        val devices = getAvailableOutputDevices()
        if (devices.isEmpty()) return null

        // What the system's own output picker currently shows.
        val mr = getSystemService(Context.MEDIA_ROUTER_SERVICE) as MediaRouter
        val routeName = mr.getSelectedRoute(MediaRouter.ROUTE_TYPE_LIVE_AUDIO)?.name?.toString()
        devices.firstOrNull { it.productName?.toString() == routeName }?.let { return it }

        // Otherwise prefer connected Bluetooth headphones, then whatever comes first.
        return devices.firstOrNull { it.type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP } ?: devices.firstOrNull()
    }

    fun setOutputDevice(device: AudioDeviceInfo) {
        selectedDeviceAddress = device.address.takeIf { it.isNotBlank() }
        selectedDeviceProductName = device.productName?.toString()
        userHasManuallySelected = true
        receiver?.updatePreferredDevice(device)
    }

    fun clearManualDeviceSelection() {
        userHasManuallySelected = false
        selectedDeviceAddress = null
        selectedDeviceProductName = null
        receiver?.updatePreferredDevice(getSystemDefaultMediaDevice())
    }

    // ── notification ──────────────────────────────────────────────────────────────

    private fun createNotificationChannel() {
        val channel = NotificationChannel(CHANNEL_ID, "AudioBridge", NotificationManager.IMPORTANCE_LOW)
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
    }

    private fun notificationText(): String {
        val s = state
        return when (s.mode) {
            BridgeMode.RECEIVING -> if (s.connected) "PC sound is playing on this phone" else "Waiting for the PC…"
            BridgeMode.SENDING -> if (s.connected) "This phone's sound is playing on the PC" else "Looking for the PC…"
            BridgeMode.IDLE -> "Starting…"
        }
    }

    private fun buildNotification(): Notification {
        val openIntent = PendingIntent.getActivity(
            this, 0,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE
        )
        val stopIntent = PendingIntent.getService(
            this, 1,
            Intent(this, AudioBridgeService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("AudioBridge")
            .setContentText(notificationText())
            .setSmallIcon(android.R.drawable.ic_media_play)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openIntent)
            .addAction(android.R.drawable.ic_media_pause, "Stop", stopIntent)
            .build()
    }

    private fun updateNotification() {
        try {
            getSystemService(NotificationManager::class.java).notify(NOTIF_ID, buildNotification())
        } catch (_: Exception) {
            // Notifications are not allowed; the session itself is unaffected.
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        stopWorkers()
        pairingServer?.stop()
        pairingServer = null
        announceJob?.cancel()
        stopPcFinder()
        io.cancel()
    }

    companion object {
        private const val TAG = "AudioBridgeService"

        const val PORT = 12345
        const val BEACON_PORT = 12344
        const val PAIRING_PREFIX = "AB3R:"

        const val CHANNEL_ID = "audiobridge_channel"
        const val NOTIF_ID = 1
        private const val NOTIF_OPEN_ID = 2
        const val ACTION_START_LISTEN = "START_LISTEN"
        const val ACTION_START_SEND = "START_SEND"
        const val ACTION_STOP = "STOP"

        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_PROJECTION_DATA = "projection_data"
        const val EXTRA_FOLLOW = "follow"

        private const val PREF_PC_HOST = "pc_host"
        private const val PREF_PC_NAME = "pc_name"
    }
}
