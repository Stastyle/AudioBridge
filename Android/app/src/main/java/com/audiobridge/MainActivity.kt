package com.audiobridge

import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.media.AudioDeviceInfo
import android.media.projection.MediaProjectionManager
import android.os.Bundle
import android.os.IBinder
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Headphones
import androidx.compose.material.icons.filled.Speaker
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

class MainActivity : ComponentActivity() {

    private var service: AudioBridgeService? = null
    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            service = (binder as AudioBridgeService.LocalBinder).getService()
            service?.addStatusListener(statusListener)
            _status.value = service?.statusText ?: "Idle"
        }
        override fun onServiceDisconnected(name: ComponentName) {
            service?.removeStatusListener(statusListener)
            service = null
        }
    }

    private val _status = mutableStateOf("Idle")
    private val _listening = mutableStateOf(false)
    private val _sending = mutableStateOf(false)
    private val _targetIp = mutableStateOf("192.168.1.100") // placeholder for Send-to-PC target (PC listener IP); edit for test / future QR

    private val statusListener: (String) -> Unit = { msg ->
        _status.value = msg
        // Derive active state from status for safety, but explicit _listening/_sending control the UI toggle.
        val idleish = (msg == "Idle" || msg.contains("denied") || msg.contains("cancelled") || msg.contains("stopped") || msg.contains("error"))
        if (idleish) {
            _listening.value = false
            _sending.value = false
        }
    }

    // MediaProjection consent launcher (per answered design: modern registerForActivityResult in Compose Activity).
    // On success, forward resultCode + data Intent + target host via startService extras to service (which owns Sender).
    private val captureLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            val target = _targetIp.value.trim().ifBlank { "192.168.1.100" }
            val svcIntent = Intent(this, AudioBridgeService::class.java)
                .setAction(AudioBridgeService.ACTION_START_SEND)
                .putExtra(AudioBridgeService.EXTRA_RESULT_CODE, result.resultCode)
                .putExtra(AudioBridgeService.EXTRA_PROJECTION_DATA, result.data)
                .putExtra(AudioBridgeService.EXTRA_TARGET_HOST, target)
            startService(svcIntent)
            // Service will set sending status via onStatus; _sending already true from click handler.
        } else {
            _status.value = "MediaProjection consent denied — send cancelled"
            _sending.value = false
            _listening.value = false
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent {
            MaterialTheme {
                Surface(
                    modifier = Modifier.fillMaxSize(),
                    color = MaterialTheme.colorScheme.background
                ) {
                    val devices = service?.getAvailableOutputDevices() ?: emptyList()
                    val currentDev = service?.getCurrentOutputDevice()
                    val currentName = currentDev?.productName?.toString() ?: "System default"
                    AudioBridgeScreen(
                        status = _status.value,
                        listening = _listening.value,
                        sending = _sending.value,
                        localIp = service?.getLocalIp() ?: "—",
                        targetIp = _targetIp.value,
                        onTargetIpChange = { _targetIp.value = it },
                        onStartReceive = { startListening() },
                        onStartSend = { startSending() },
                        onStop = { stopAll() },
                        currentDeviceName = currentName,
                        availableDevices = devices.mapIndexed { idx, d -> 
                            "${d.productName} (${deviceTypeName(d.type)})" 
                        },
                        onDeviceSelected = { idx ->
                            if (idx in devices.indices) service?.setOutputDevice(devices[idx])
                        },
                        onFollowSystemDefault = {
                            service?.clearManualDeviceSelection()
                        },
                    )
                }
            }
        }
    }

    override fun onStart() {
        super.onStart()
        val intent = Intent(this, AudioBridgeService::class.java)
        startForegroundService(intent)
        bindService(intent, connection, Context.BIND_AUTO_CREATE)
    }

    override fun onStop() {
        super.onStop()
        service?.removeStatusListener(statusListener)
        unbindService(connection)
        service = null
    }

    private fun startListening() {
        _listening.value = true
        _sending.value = false
        service?.startListening()
    }

    private fun startSending() {
        _sending.value = true
        _listening.value = false
        // Trigger standard Android audio capture consent (no screen, audio only). Result handled in captureLauncher.
        val mgr = getSystemService(MediaProjectionManager::class.java)
        val captureIntent = mgr.createScreenCaptureIntent()
        captureLauncher.launch(captureIntent)
    }

    private fun stopAll() {
        _listening.value = false
        _sending.value = false
        val intent = Intent(this, AudioBridgeService::class.java)
            .setAction(AudioBridgeService.ACTION_STOP)
        startService(intent)
    }
}

@Composable
private fun AudioBridgeScreen(
    status: String,
    listening: Boolean,
    sending: Boolean,
    localIp: String,
    targetIp: String,
    onTargetIpChange: (String) -> Unit,
    onStartReceive: () -> Unit,
    onStartSend: () -> Unit,
    onStop: () -> Unit,
    currentDeviceName: String = "System default",
    availableDevices: List<String> = emptyList(),
    onDeviceSelected: (Int) -> Unit = {},
    onFollowSystemDefault: () -> Unit = {},
) {
    Column(
        modifier = Modifier
            .fillMaxSize()
            .padding(24.dp),
        verticalArrangement   = Arrangement.Center,
        horizontalAlignment   = Alignment.CenterHorizontally,
    ) {
        Icon(
            imageVector          = Icons.Filled.Headphones,
            contentDescription   = "Headphones",
            modifier             = Modifier.size(64.dp),
            tint                 = MaterialTheme.colorScheme.primary,
        )

        Spacer(Modifier.height(24.dp))

        Text(
            text  = "AudioBridge",
            style = MaterialTheme.typography.headlineMedium,
        )

        Spacer(Modifier.height(8.dp))

        Text(
            text  = "Streams PC audio to your phone → Buds",
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )

        Spacer(Modifier.height(32.dp))

        // ── IP card ── (stays relevant for Receive from PC / listener mode)
        Card(modifier = Modifier.fillMaxWidth()) {
            Column(modifier = Modifier.padding(16.dp)) {
                Text(
                    text  = "This phone's IP",
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Text(
                    text       = localIp,
                    fontSize   = 22.sp,
                    fontFamily = FontFamily.Monospace,
                    color      = MaterialTheme.colorScheme.primary,
                )
                Text(
                    text  = "Port 12345  —  enter this in the Windows app",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        }

        Spacer(Modifier.height(24.dp))

        // ── Status ──
        Text(
            text  = status,
            style = MaterialTheme.typography.bodyMedium,
            color = if (listening || sending) MaterialTheme.colorScheme.primary
                    else MaterialTheme.colorScheme.onSurfaceVariant,
        )

        Spacer(Modifier.height(16.dp))

        // ── Minimal target IP for Send (phone as client). Only shown when idle.
        // IP card above remains for receive. No QR / full discovery in this minimal wiring (per task scope).
        if (!listening && !sending) {
            OutlinedTextField(
                value = targetIp,
                onValueChange = onTargetIpChange,
                label = { Text("PC IP (for Send to PC)") },
                modifier = Modifier.fillMaxWidth(),
                singleLine = true,
                // textStyle omitted for broad compatibility (LocalTextStyle may require explicit import in some setups); monospace via fontFamily on parent if needed.
            )
            Spacer(Modifier.height(16.dp))
        }

        // ── Direction actions as prominent Cards (per plan/design "Big cards for Receive/Send" + "Two prominent cards").
        // Stop works for current role. One active direction enforced in service + handlers.
        if (!listening && !sending) {
            Card(
                modifier = Modifier.fillMaxWidth(),
                onClick = onStartReceive
            ) {
                Row(modifier = Modifier.padding(16.dp), verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Filled.Headphones, contentDescription = null)
                    Spacer(Modifier.width(12.dp))
                    Column {
                        Text("Receive from PC", style = MaterialTheme.typography.titleMedium)
                        Text("PC audio → phone → Buds (listen mode)", style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
            Spacer(Modifier.height(12.dp))
            Card(
                modifier = Modifier.fillMaxWidth(),
                onClick = onStartSend
            ) {
                Row(modifier = Modifier.padding(16.dp), verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Filled.Speaker, contentDescription = null)
                    Spacer(Modifier.width(12.dp))
                    Column {
                        Text("Send to PC", style = MaterialTheme.typography.titleMedium)
                        Text("Phone apps → PC speakers (internal audio only)", style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
        } else {
            if (listening) {
                // Device selection menu for Receive mode (PC audio -> Buds/speaker)
                Spacer(Modifier.height(12.dp))
                Text("Output device:", style = MaterialTheme.typography.labelMedium)
                Text(currentDeviceName, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.primary)

                // Always offer "Follow system default" first — this makes the app use whatever
                // the phone is currently routing media to (Buds if connected and selected in system picker,
                // speaker otherwise). Matches "make the default system device as default".
                Card(
                    modifier = Modifier.fillMaxWidth().padding(vertical = 2.dp),
                    onClick = onFollowSystemDefault
                ) {
                    Row(
                        modifier = Modifier.padding(12.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text("Follow system default", modifier = Modifier.weight(1f))
                        Text("⟳", color = MaterialTheme.colorScheme.primary)
                    }
                }

                if (availableDevices.isNotEmpty()) {
                    Spacer(Modifier.height(8.dp))
                    availableDevices.forEachIndexed { idx, name ->
                        val isCurrent = name == currentDeviceName
                        Card(
                            modifier = Modifier.fillMaxWidth().padding(vertical = 2.dp),
                            onClick = { onDeviceSelected(idx) }
                        ) {
                            Row(
                                modifier = Modifier.padding(12.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(name, modifier = Modifier.weight(1f))
                                if (isCurrent) Text("✓", color = MaterialTheme.colorScheme.primary)
                            }
                        }
                    }
                }
                Text(
                    "Tap a device to force it for this app's playback, or 'Follow system default' to let the phone decide (recommended when Buds are connected).",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }

            Card(
                modifier = Modifier.fillMaxWidth(),
                onClick = onStop
            ) {
                Row(modifier = Modifier.padding(16.dp), verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Filled.Stop, contentDescription = null)
                    Spacer(Modifier.width(12.dp))
                    Column {
                        Text("Stop", style = MaterialTheme.typography.titleMedium)
                        Text(
                            text = if (listening) "Stop receiving (PC→phone)" else "Stop sending (phone→PC)",
                            style = MaterialTheme.typography.bodySmall
                        )
                    }
                }
            }
        }
    }
}

private fun deviceTypeName(type: Int): String = when (type) {
    android.media.AudioDeviceInfo.TYPE_BUILTIN_SPEAKER -> "Speaker"
    android.media.AudioDeviceInfo.TYPE_BLUETOOTH_A2DP -> "Bluetooth (Buds)"
    android.media.AudioDeviceInfo.TYPE_WIRED_HEADSET -> "Wired headset"
    android.media.AudioDeviceInfo.TYPE_WIRED_HEADPHONES -> "Wired headphones"
    android.media.AudioDeviceInfo.TYPE_USB_DEVICE -> "USB"
    android.media.AudioDeviceInfo.TYPE_USB_HEADSET -> "USB headset"
    else -> "Device $type"
}
