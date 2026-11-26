package com.audiobridge

import android.Manifest
import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.media.AudioDeviceInfo
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Headphones
import androidx.compose.material.icons.filled.Speaker
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.launch

// Same wording as the Windows app, so each side's instructions can name the other side's button.
private const val TO_PHONE_TITLE = "PC sound → Phone"
private const val FROM_PHONE_TITLE = "Phone sound → PC"
private const val PRIVACY_URL = "https://github.com/Stastyle/AudioBridge/blob/main/PRIVACY.md"

/**
 * The only screen: two big choices, one Stop button, and a status line that always says what
 * is happening and what to do next. All real state lives in [AudioBridgeService], so the
 * screen shows the truth even after it was closed and reopened while sound kept playing.
 */
class MainActivity : ComponentActivity() {

    private var service by mutableStateOf<AudioBridgeService?>(null)
    private var bridgeState by mutableStateOf(BridgeState())
    private var showSendExplainer by mutableStateOf(false)
    private var showForgetConfirm by mutableStateOf(false)
    private var routeVersion by mutableIntStateOf(0) // bumped to re-read the output device list

    // "Check for updates"
    private var updateBusy by mutableStateOf(false)
    private var updateStatus by mutableStateOf<String?>(null)
    private var updateOffer by mutableStateOf<Updater.Release?>(null)

    /** True while the capture being set up only follows a choice made on the PC. */
    private var sendFollowsPc = false

    private val stateListener: (BridgeState) -> Unit = { s ->
        bridgeState = s
        if (s.sendRequested) {
            // "Phone sound → PC" was chosen on the PC. Android wants the consent given here.
            service?.takeSendRequest()
            startSend(followsPc = true)
        }
    }

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            val s = (binder as AudioBridgeService.LocalBinder).getService()
            service = s
            s.addStateListener(stateListener)
        }

        override fun onServiceDisconnected(name: ComponentName) {
            service?.removeStateListener(stateListener)
            service = null
        }
    }

    private val notificationPermission =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { /* optional; nothing to do */ }

    private val audioPermission =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            if (granted) askCaptureConsent()
            else {
                service?.declineSend()
                service?.reportProblem(
                    "Android only lets an app capture the phone's sound with the “Record audio” permission. " +
                        "AudioBridge never uses the microphone. Allow it and tap “$FROM_PHONE_TITLE” again."
                )
            }
        }

    private val captureConsent =
        registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
            val data = result.data
            if (result.resultCode == Activity.RESULT_OK && data != null) {
                startForegroundService(
                    Intent(this, AudioBridgeService::class.java)
                        .setAction(AudioBridgeService.ACTION_START_SEND)
                        .putExtra(AudioBridgeService.EXTRA_RESULT_CODE, result.resultCode)
                        .putExtra(AudioBridgeService.EXTRA_PROJECTION_DATA, data)
                        .putExtra(AudioBridgeService.EXTRA_FOLLOW, sendFollowsPc)
                )
            } else {
                service?.declineSend()
                service?.reportProblem("Nothing was started, because the Android prompt wasn't accepted. Tap “$FROM_PHONE_TITLE” to try again.")
            }
        }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            AudioBridgeTheme {
                Surface(modifier = Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
                    val svc = service
                    // Reading routeVersion here makes this block re-run after an output device was picked.
                    val showOutputs = routeVersion >= 0 && bridgeState.mode == BridgeMode.RECEIVING
                    val devices = if (showOutputs) svc?.getAvailableOutputDevices().orEmpty() else emptyList()
                    val currentDevice = if (showOutputs) svc?.getCurrentOutputDevice() else null

                    AudioBridgeScreen(
                        state = bridgeState,
                        localIp = svc?.getLocalIp(),
                        onToPhone = { startReceive() },
                        onFromPhone = { startSend() },
                        onStop = { svc?.stopAll() },
                        onPcHostChange = { svc?.setPcHost(it) },
                        onStartPairing = { svc?.startPairing() },
                        onCancelPairing = { svc?.stopPairing() },
                        onForgetPcs = { showForgetConfirm = true },
                        outputDevices = devices.map { deviceLabel(it) },
                        currentOutputIndex = devices.indexOfFirst { it.id == currentDevice?.id },
                        outputIsAutomatic = svc?.isOutputDeviceManual() != true,
                        onOutputAutomatic = { svc?.clearManualDeviceSelection(); routeVersion++ },
                        onOutputSelected = { index -> devices.getOrNull(index)?.let { svc?.setOutputDevice(it) }; routeVersion++ },
                        updateBusy = updateBusy,
                        updateStatus = updateStatus,
                        onCheckUpdates = { checkForUpdates() },
                    )

                    updateOffer?.let { offer ->
                        AlertDialog(
                            onDismissRequest = { updateOffer = null },
                            title = { Text("Update available") },
                            text = {
                                Text(
                                    "AudioBridge ${offer.version} is available (you have ${Updater.currentVersion(this@MainActivity)}).\n\n" +
                                        "It is downloaded from GitHub, then Android asks you to confirm the install."
                                )
                            },
                            confirmButton = {
                                TextButton(onClick = { updateOffer = null; installUpdate(offer) }) { Text("Update") }
                            },
                            dismissButton = {
                                TextButton(onClick = { updateOffer = null }) { Text("Not now") }
                            },
                        )
                    }

                    if (showForgetConfirm) {
                        AlertDialog(
                            onDismissRequest = { showForgetConfirm = false },
                            title = { Text("Forget paired PCs?") },
                            text = {
                                Text(
                                    "This phone will stop working with ${bridgeState.pairedPcs.joinToString(", ")} " +
                                        "until they are paired again."
                                )
                            },
                            confirmButton = {
                                TextButton(onClick = {
                                    showForgetConfirm = false
                                    svc?.forgetPairedPcs()
                                }) { Text("Forget") }
                            },
                            dismissButton = {
                                TextButton(onClick = { showForgetConfirm = false }) { Text("Cancel") }
                            },
                        )
                    }

                    if (showSendExplainer) {
                        AlertDialog(
                            onDismissRequest = { showSendExplainer = false; svc?.declineSend() },
                            title = { Text("One Android prompt first") },
                            text = {
                                Text(
                                    "Android will now ask whether AudioBridge may “record or cast” your screen. " +
                                        "That is the only way Android lets an app pick up the phone's sound.\n\n" +
                                        "AudioBridge takes the sound only. Nothing on your screen and nothing " +
                                        "from the microphone is recorded or sent."
                                )
                            },
                            confirmButton = {
                                TextButton(onClick = {
                                    showSendExplainer = false
                                    getPreferences(Context.MODE_PRIVATE).edit().putBoolean(PREF_SEND_EXPLAINED, true).apply()
                                    continueSend()
                                }) { Text("Continue") }
                            },
                            dismissButton = {
                                TextButton(onClick = { showSendExplainer = false; svc?.declineSend() }) { Text("Cancel") }
                            },
                        )
                    }
                }
            }
        }
    }

    override fun onStart() {
        super.onStart()
        // Bind only: the service becomes a (foreground) started service when a direction is chosen.
        bindService(Intent(this, AudioBridgeService::class.java), connection, Context.BIND_AUTO_CREATE)
    }

    override fun onStop() {
        super.onStop()
        service?.removeStateListener(stateListener)
        unbindService(connection)
        service = null
    }

    // ── PC sound → Phone ──────────────────────────────────────────────────────────

    private fun startReceive() {
        if (bridgeState.mode == BridgeMode.RECEIVING) return
        askNotificationPermissionOnce()
        startForegroundService(
            Intent(this, AudioBridgeService::class.java).setAction(AudioBridgeService.ACTION_START_LISTEN)
        )
    }

    // ── Phone sound → PC ──────────────────────────────────────────────────────────

    private fun startSend(followsPc: Boolean = false) {
        if (bridgeState.mode == BridgeMode.SENDING) return
        sendFollowsPc = followsPc
        if (!getPreferences(Context.MODE_PRIVATE).getBoolean(PREF_SEND_EXPLAINED, false)) {
            showSendExplainer = true
            return
        }
        continueSend()
    }

    private fun continueSend() {
        askNotificationPermissionOnce()
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            audioPermission.launch(Manifest.permission.RECORD_AUDIO)
            return
        }
        askCaptureConsent()
    }

    private fun askCaptureConsent() {
        val manager = getSystemService(MediaProjectionManager::class.java)
        val intent = if (Build.VERSION.SDK_INT >= 34) {
            // Whole device, so Android doesn't offer "a single app" (which would capture only that app's sound).
            manager.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
        } else {
            manager.createScreenCaptureIntent()
        }
        captureConsent.launch(intent)
    }

    private fun askNotificationPermissionOnce() {
        if (Build.VERSION.SDK_INT < 33) return
        if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) return
        val prefs = getPreferences(Context.MODE_PRIVATE)
        if (prefs.getBoolean(PREF_NOTIFICATIONS_ASKED, false)) return
        prefs.edit().putBoolean(PREF_NOTIFICATIONS_ASKED, true).apply()
        notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
    }

    // ── Updates ───────────────────────────────────────────────────────────────────

    private fun checkForUpdates() {
        if (updateBusy) return
        updateBusy = true
        updateStatus = "Checking for updates…"
        lifecycleScope.launch {
            try {
                val latest = Updater.fetchLatest()
                val current = Updater.currentVersion(this@MainActivity)
                when {
                    !Updater.isNewer(latest.version, current) ->
                        updateStatus = "You have the latest version ($current)."
                    Updater.installedFromPlay(this@MainActivity) -> {
                        updateStatus = "Version ${latest.version} is available on Google Play."
                        runCatching { startActivity(Updater.playListingIntent(this@MainActivity)) }
                    }
                    latest.apkUrl == null -> {
                        updateStatus = "Version ${latest.version} is out, but has no Android download yet."
                    }
                    else -> {
                        updateStatus = null
                        updateOffer = latest
                    }
                }
            } catch (e: Exception) {
                updateStatus = "Couldn't check for updates. Is the phone online?"
            } finally {
                updateBusy = false
            }
        }
    }

    private fun installUpdate(release: Updater.Release) {
        if (updateBusy) return
        updateBusy = true
        updateStatus = "Downloading ${release.version}…"
        lifecycleScope.launch {
            try {
                val intent = Updater.download(this@MainActivity, release)
                updateStatus = null
                startActivity(intent)
            } catch (e: Exception) {
                updateStatus = "The update couldn't be downloaded (${e.message}). " +
                    "You can get it from ${Updater.RELEASES_PAGE}"
            } finally {
                updateBusy = false
            }
        }
    }

    private fun deviceLabel(d: AudioDeviceInfo): String {
        val kind = when (d.type) {
            AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> "phone speaker"
            AudioDeviceInfo.TYPE_BLUETOOTH_A2DP -> "Bluetooth"
            AudioDeviceInfo.TYPE_WIRED_HEADSET, AudioDeviceInfo.TYPE_WIRED_HEADPHONES -> "wired"
            AudioDeviceInfo.TYPE_USB_DEVICE, AudioDeviceInfo.TYPE_USB_HEADSET -> "USB"
            else -> "other"
        }
        return "${d.productName} ($kind)"
    }

    private companion object {
        const val PREF_SEND_EXPLAINED = "send_explained"
        const val PREF_NOTIFICATIONS_ASKED = "notifications_asked"
    }
}

@Composable
private fun AudioBridgeTheme(content: @Composable () -> Unit) {
    val dark = isSystemInDarkTheme()
    val context = LocalContext.current
    val scheme = when {
        Build.VERSION.SDK_INT >= 31 -> if (dark) dynamicDarkColorScheme(context) else dynamicLightColorScheme(context)
        dark -> darkColorScheme()
        else -> lightColorScheme()
    }
    MaterialTheme(colorScheme = scheme, content = content)
}

private val IdleColor = Color(0xFF78808A)
private val WaitingColor = Color(0xFFD68F00)
private val ConnectedColor = Color(0xFF1F883D)
private val ErrorColor = Color(0xFFCF222E)

@Composable
private fun AudioBridgeScreen(
    state: BridgeState,
    localIp: String?,
    onToPhone: () -> Unit,
    onFromPhone: () -> Unit,
    onStop: () -> Unit,
    onPcHostChange: (String) -> Unit,
    onStartPairing: () -> Unit,
    onCancelPairing: () -> Unit,
    onForgetPcs: () -> Unit,
    outputDevices: List<String>,
    currentOutputIndex: Int,
    outputIsAutomatic: Boolean,
    onOutputAutomatic: () -> Unit,
    onOutputSelected: (Int) -> Unit,
    updateBusy: Boolean,
    updateStatus: String?,
    onCheckUpdates: () -> Unit,
) {
    val pcLabel = state.pcName.ifBlank { "the PC" }

    val dotColor: Color
    val headline: String
    val detail: String
    when {
        state.mode == BridgeMode.RECEIVING && state.connected -> {
            dotColor = ConnectedColor
            headline = "PC sound is playing on this phone"
            detail = "Use the phone's volume keys, or the volume slider in AudioBridge on the PC."
        }
        state.mode == BridgeMode.RECEIVING -> {
            dotColor = WaitingColor
            headline = "Waiting for $pcLabel…"
            detail = (if (state.detail.isNotBlank()) state.detail + "\n" else "") +
                "Open AudioBridge on the PC. It switches to this by itself."
        }
        state.mode == BridgeMode.SENDING && state.connected -> {
            dotColor = ConnectedColor
            headline = "This phone's sound is playing on $pcLabel"
            detail = "Adjust the volume on the PC. Phone calls, and apps that forbid capture, are not sent."
        }
        state.mode == BridgeMode.SENDING -> {
            dotColor = WaitingColor
            headline = "Looking for $pcLabel…"
            detail = (if (state.detail.isNotBlank()) state.detail + "\n" else "") +
                "Open AudioBridge on the PC. It switches to this by itself."
        }
        state.pairingCode != null -> {
            dotColor = WaitingColor
            headline = "Type this code on the PC"
            detail = "In AudioBridge on the PC, type the code below and click Pair. " +
                "Keep this screen open. Both must be on the same Wi‑Fi."
        }
        state.error != null -> {
            dotColor = ErrorColor
            headline = "That didn't work"
            detail = state.error
        }
        state.pairedPcs.isEmpty() -> {
            dotColor = IdleColor
            headline = "Pair with your PC"
            detail = "This is done once. After it, this phone only ever works with your PC, " +
                "even when other people nearby use AudioBridge too."
        }
        else -> {
            dotColor = IdleColor
            headline = "Ready"
            detail = "Choose what you want to hear, here or on the PC. " +
                "The other one follows by itself when AudioBridge is open on it."
        }
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .safeDrawingPadding()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp, vertical = 24.dp),
    ) {
        Text("AudioBridge", style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Spacer(Modifier.height(8.dp))

        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.size(14.dp).background(dotColor, CircleShape))
            Spacer(Modifier.width(12.dp))
            Text(headline, style = MaterialTheme.typography.headlineSmall)
        }
        Spacer(Modifier.height(8.dp))
        Text(detail, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)

        Spacer(Modifier.height(24.dp))

        // Until a PC is paired there is nothing to start, so pairing takes the place of the choices.
        if (state.pairingCode != null) {
            Text(
                text = state.pairingCode.chunked(3).joinToString(" "),
                style = MaterialTheme.typography.displayLarge,
                textAlign = TextAlign.Center,
                modifier = Modifier.fillMaxWidth(),
            )
            Spacer(Modifier.height(24.dp))
            OutlinedButton(onClick = onCancelPairing, modifier = Modifier.fillMaxWidth()) { Text("Cancel") }
            Spacer(Modifier.height(16.dp))
            Text(
                "If the PC says no phone is showing a code, type this address on the PC " +
                    "(under Connection details) and click Pair again: ${localIp ?: "not connected to Wi‑Fi"}",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            return@Column
        }
        if (state.pairedPcs.isEmpty()) {
            Button(onClick = onStartPairing, modifier = Modifier.fillMaxWidth()) { Text("Pair with a PC") }
            Spacer(Modifier.height(16.dp))
            FooterLinks(updateBusy, updateStatus, onCheckUpdates)
            return@Column
        }

        ModeCard(
            icon = Icons.Filled.Headphones,
            title = TO_PHONE_TITLE,
            subtitle = "Hear the PC in the headphones connected to this phone",
            selected = state.mode == BridgeMode.RECEIVING,
            onClick = onToPhone,
        )
        Spacer(Modifier.height(12.dp))
        ModeCard(
            icon = Icons.Filled.Speaker,
            title = FROM_PHONE_TITLE,
            subtitle = "Hear this phone's music and videos on the PC's speakers",
            selected = state.mode == BridgeMode.SENDING,
            onClick = onFromPhone,
        )
        Spacer(Modifier.height(12.dp))
        Button(
            onClick = onStop,
            enabled = state.mode != BridgeMode.IDLE,
            modifier = Modifier.fillMaxWidth(),
        ) { Text("Stop") }

        Spacer(Modifier.height(24.dp))
        HorizontalDivider()
        Spacer(Modifier.height(16.dp))

        if (state.mode == BridgeMode.RECEIVING) {
            // Where the PC's sound comes out on this phone.
            Text("Play through", style = MaterialTheme.typography.titleSmall)
            Spacer(Modifier.height(8.dp))
            ChoiceRow(
                label = "Automatic (whatever the phone is using)",
                selected = outputIsAutomatic,
                onClick = onOutputAutomatic,
            )
            outputDevices.forEachIndexed { index, name ->
                ChoiceRow(
                    label = name,
                    selected = !outputIsAutomatic && index == currentOutputIndex,
                    onClick = { onOutputSelected(index) },
                )
            }
            Spacer(Modifier.height(16.dp))
            Text(
                "If the PC doesn't find this phone by itself, type this address in AudioBridge on the PC " +
                    "(under Connection details): ${localIp ?: "not connected to Wi‑Fi"}",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        } else {
            // Where "Phone sound → PC" connects to. Normally filled in by discovery.
            var pcAddress by remember(state.pcHost) { mutableStateOf(state.pcHost) }
            OutlinedTextField(
                value = pcAddress,
                onValueChange = {
                    pcAddress = it
                    onPcHostChange(it)
                },
                label = { Text("PC address") },
                placeholder = { Text("found automatically") },
                supportingText = {
                    Text(
                        if (state.pcName.isNotBlank()) "Found by itself: ${state.pcName}. You only need to type an address if the PC isn't found."
                        else "You only need to type this if the PC isn't found by itself. AudioBridge on the PC shows its address under Connection details."
                    )
                },
                singleLine = true,
                modifier = Modifier.fillMaxWidth(),
            )
        }

        if (state.mode == BridgeMode.IDLE) {
            Spacer(Modifier.height(16.dp))
            Text(
                "Paired with: ${state.pairedPcs.joinToString(", ")}",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
            Row {
                TextButton(onClick = onStartPairing) { Text("Pair with another PC") }
                Spacer(Modifier.width(8.dp))
                TextButton(onClick = onForgetPcs) { Text("Forget paired PCs") }
            }
            FooterLinks(updateBusy, updateStatus, onCheckUpdates)
        }
    }
}

@Composable
private fun FooterLinks(updateBusy: Boolean, updateStatus: String?, onCheckUpdates: () -> Unit) {
    val uriHandler = LocalUriHandler.current
    Row {
        TextButton(onClick = onCheckUpdates, enabled = !updateBusy) { Text("Check for updates") }
        Spacer(Modifier.width(8.dp))
        TextButton(onClick = { runCatching { uriHandler.openUri(PRIVACY_URL) } }) { Text("Privacy policy") }
    }
    if (updateStatus != null) {
        Text(
            updateStatus,
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}

@Composable
private fun ModeCard(
    icon: ImageVector,
    title: String,
    subtitle: String,
    selected: Boolean,
    onClick: () -> Unit,
) {
    val scheme = MaterialTheme.colorScheme
    Card(
        onClick = onClick,
        modifier = Modifier.fillMaxWidth(),
        colors = CardDefaults.cardColors(
            containerColor = if (selected) scheme.primaryContainer else scheme.surfaceVariant,
        ),
        border = if (selected) BorderStroke(2.dp, scheme.primary) else null,
    ) {
        Row(modifier = Modifier.padding(16.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                modifier = Modifier.size(32.dp),
                tint = if (selected) scheme.primary else scheme.onSurfaceVariant,
            )
            Spacer(Modifier.width(16.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(title, style = MaterialTheme.typography.titleMedium)
                Text(subtitle, style = MaterialTheme.typography.bodySmall, color = scheme.onSurfaceVariant)
            }
            if (selected) {
                Spacer(Modifier.width(8.dp))
                Icon(Icons.Filled.Check, contentDescription = "On", tint = scheme.primary)
            }
        }
    }
}

@Composable
private fun ChoiceRow(label: String, selected: Boolean, onClick: () -> Unit) {
    val scheme = MaterialTheme.colorScheme
    Card(
        onClick = onClick,
        modifier = Modifier.fillMaxWidth().padding(vertical = 3.dp),
        colors = CardDefaults.cardColors(
            containerColor = if (selected) scheme.primaryContainer else scheme.surfaceVariant,
        ),
    ) {
        Row(modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            Text(label, modifier = Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
            if (selected) Icon(Icons.Filled.Check, contentDescription = "Selected", tint = scheme.primary)
        }
    }
}
