using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AudioBridge;

public partial class Form1 : Form
{
    private NotifyIcon       _tray          = null!;
    private ToolStripMenuItem _menuSpeakers = null!;
    private Sender?          _sender;
    private Receiver?        _receiver;

    // Step 25: UDP discovery listener state (started on ctor + OnShown; closed once connected).
    // Hard-coded 12344 per plan. Listens for "ABCD:<port>:<name>" beacons, auto-fills txtHost
    // (sender IP from packet) only if not manually edited by user. Rate-limited tray balloon.
    private CancellationTokenSource? _discoveryCts;
    private Task? _discoveryTask;
    private bool _hostManuallyEdited = false;
    private bool _isAutoFilling = false;
    private DateTime _lastDiscoveryBalloon = DateTime.MinValue;

    public Form1()
    {
        InitializeComponent();
        SetupTray();

        // Step 25: track manual edits to txtHost so discovery does not overwrite user-typed IP.
        // Programmatic sets during auto-fill set _isAutoFilling to suppress the flag.
        txtHost.TextChanged += (_, __) =>
        {
            if (!_isAutoFilling)
                _hostManuallyEdited = true;
        };

        // Step 25: start discovery on startup.
        StartDiscoveryListenerIfNeeded();
    }

    private void SetupTray()
    {
        _tray = new NotifyIcon
        {
            Icon    = SystemIcons.Application,
            Visible = true,
            Text    = "AudioBridge",
        };

        _menuSpeakers = new ToolStripMenuItem("PC speakers")
        {
            CheckOnClick = false,
            Enabled      = false,
        };
        // "PC speakers" toggle (tray context menu):
        // In fallback (no VB-Cable, post-5a-fix): controls whether local speakers are muted
        // via endpoint SetMute. Defaults to "enabled" (play normally) -- see btnStart streaming
        // handler. Toggling it mutes locals only; the phone stream always receives live master
        // volume * gain (speakers toggle does not affect capture volume scalar).
        // In VB-Cable: disabled (irrelevant; audio never reaches physical speakers).
        // No user-facing string changes; behavior documented in comments + WasapiLoopback.
        _menuSpeakers.Click += (_, _) =>
        {
            if (_sender == null) return;
            bool enable = !_sender.AreSpeakersEnabled;
            _sender.SetSpeakersEnabled(enable);
            _menuSpeakers.Checked = enable;
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_menuSpeakers);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add("Exit", null, (_, _) => { StopDiscoveryListener(); _sender?.Dispose(); _receiver?.Dispose(); _tray.Visible = false; Application.Exit(); });
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    private void ShowWindow()
    {
        Show();
        WindowState   = FormWindowState.Normal;
        ShowInTaskbar = true;
        BringToFront();
        Activate();
        // Step 25: re-arm discovery listener whenever window is (re)shown (e.g. from tray).
        StartDiscoveryListenerIfNeeded();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel      = true;
            Hide();
            ShowInTaskbar = false;
        }
        else
        {
            _tray.Visible = false;
            StopDiscoveryListener();
            _sender?.Dispose();
            _receiver?.Dispose();
            base.OnFormClosing(e);
        }
    }

    // Step 25: "whenever the window is shown" trigger for UDP discovery (in addition to ctor/startup).
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        StartDiscoveryListenerIfNeeded();
    }

    private void btnStart_Click(object sender, EventArgs e)
    {
        // One active direction: stop receive if running before starting send (coord per plan Step 11 + role switching).
        StopActiveReceiverIfAny();

        string host = txtHost.Text.Trim();
        if (string.IsNullOrEmpty(host))
        {
            lblStatus.Text = "Enter the phone's IP address first.";
            return;
        }

        if (!int.TryParse(txtPort.Text.Trim(), out int port) || port < 1 || port > 65535)
        {
            lblStatus.Text = "Invalid port.";
            return;
        }

        btnStart.Enabled = false;
        lblStatus.Text   = "Connecting…";

        Task.Run(() =>
        {
            try
            {
                var s = new Sender(host, port);
                s.OnStatus += msg => Invoke(() =>
                {
                    lblStatus.Text = msg;
                    // Long/diagnostic errors (e.g. X25519 keypair failure with OS/FIPS details) are shown in a MessageBox
                    // so the user can see and copy the *entire* text even if the status box is small.
                    if (msg.Contains("X25519") || msg.Contains("keypair") || msg.Length > 150)
                    {
                        try { MessageBox.Show(msg, "AudioBridge - Full Error Details (copy from here)", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
                    }
                    if (msg.StartsWith("Streaming"))
                    {
                        Hide();
                        ShowInTaskbar = false;
                        bool vbCable = msg.Contains("VB-Cable");
                        // When VB-Cable is active, audio bypasses speakers entirely —
                        // the "PC speakers" toggle is irrelevant so we hide it (Enabled=false).
                        // In fallback (!vbCable) per 5a fix (speakers play normally by default):
                        // start with Checked=true so the tray toggle reflects reality (speakers enabled).
                        // (User can still click it to mute locals if desired; see SetupTray comment.)
                        // Prior code always set false (tied to old forced-mute behavior).
                        _menuSpeakers.Enabled = !vbCable;
                        _menuSpeakers.Checked = !vbCable;
                        _tray.ShowBalloonTip(2000, "AudioBridge", msg, ToolTipIcon.Info);

                        // Assign _sender and enable Stop only on actual successful (re)connect.
                        // This ensures that on initial retry exhaustion we don't leave _sender set.
                        // Gain applied from current slider at (re)connect time.
                        s.GainMultiplier = trkGain.Value / 100f;
                        _sender = s;
                        btnStop.Enabled = true;
                        btnListen.Enabled = false;
                        _tray.Text = $"AudioBridge → {host}";
                        // Step 25: close discovery listener once connected (in send role).
                        StopDiscoveryListener();
                    }
                    else if (msg.Contains("Could not reconnect"))
                    {
                        // Step 23 final failure path (after retries from initial or SendPcm disconnect).
                        // Clean like btnStop, re-enable Start, show window so user can edit IP/retry manually.
                        _sender?.Dispose();
                        _sender = null;
                        btnStart.Enabled = true;
                        btnListen.Enabled = true;
                        btnStop.Enabled = false;
                        _tray.Text = "AudioBridge";
                        _menuSpeakers.Enabled = false;
                        _menuSpeakers.Checked = false;
                        ShowWindow();
                        // Re-arm discovery after final reconnect failure so user can discover fresh phone beacon for manual retry.
                        StartDiscoveryListenerIfNeeded();
                    }
                });
                s.Start();
                // Note: assignments for _sender / btnStop / gain now happen inside the "Streaming" status
                // handler above (and "Could not reconnect" handler cleans). This supports internal
                // retry loop in Sender.Start() and post-stream disconnect auto-retry.
            }
            catch (Exception ex)
            {
                Invoke(() =>
                {
                    lblStatus.Text   = $"Error: {ex.Message}";
                    btnStart.Enabled = true;
                    btnListen.Enabled = true;
                    // Re-arm discovery on setup error.
                    StartDiscoveryListenerIfNeeded();
                });
            }
        });
    }

    private void trkGain_ValueChanged(object sender, EventArgs e)
    {
        int pct = trkGain.Value;
        lblGainPct.Text = $"{pct}%";
        if (_sender != null)
            _sender.GainMultiplier = pct / 100f;
    }

    private void btnStop_Click(object sender, EventArgs e)
    {
        // Generalized stop for either active role (send or receive). Mirrors prior sender-only logic.
        bool wasReceiving = _receiver != null;
        _receiver?.Dispose();
        _receiver = null;

        _sender?.Dispose();   // restores PC speaker mute state (if was sending)
        _sender = null;

        btnStart.Enabled = true;
        btnListen.Enabled = true;
        btnStop.Enabled  = false;
        lblStatus.Text   = "Stopped.";
        _tray.Text       = "AudioBridge";
        _menuSpeakers.Enabled = false;
        _menuSpeakers.Checked = false;

        // Re-enable gain controls (only relevant for send direction).
        trkGain.Enabled = true;

        // Step 25: after explicit stop, reset manual-edit flag (so future beacons can auto-fill again)
        // and re-arm the discovery listener (startup/Shown contract + to pick up phone beacons for next session).
        _hostManuallyEdited = false;
        if (wasReceiving)
        {
            // For receive we hid the window; restore it on explicit stop.
            ShowWindow();
        }
        StartDiscoveryListenerIfNeeded();
    }

    // ── New for Step 11: receive / listen path (PhoneToPc) ────────────────────────

    private void btnListen_Click(object sender, EventArgs e)
    {
        // One active direction: stop send/capture if running before starting receive playback.
        StopActiveSenderIfAny();

        if (!int.TryParse(txtPort.Text.Trim(), out int port) || port < 1 || port > 65535)
        {
            lblStatus.Text = "Invalid port.";
            return;
        }

        string bind = txtHost.Text.Trim(); // optional bind IP for listener (empty/Any = 0.0.0.0)
        btnStart.Enabled  = false;
        btnListen.Enabled = false;
        lblStatus.Text    = "Listening…";

        Task.Run(() =>
        {
            try
            {
                var r = new Receiver(bind, port);
                r.OnStatus += msg => Invoke(() =>
                {
                    lblStatus.Text = msg;

                    if (msg.Contains("X25519") || msg.Contains("keypair") || msg.Length > 150)
                    {
                        try { MessageBox.Show(msg, "AudioBridge - Full Error Details (copy from here)", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
                    }

                    if (msg.Contains("Phone connected") || msg.Contains("receiving from phone"))
                    {
                        Hide();
                        ShowInTaskbar = false;
                        _tray.ShowBalloonTip(2000, "AudioBridge", "Receiving from phone — playing on speakers", ToolTipIcon.Info);

                        _receiver = r;
                        btnStop.Enabled = true;
                        _tray.Text = "AudioBridge ← phone";

                        // Disable gain (receive plays at full; user uses Windows master volume per design decision).
                        trkGain.Enabled = false;
                        // Buttons: keep Listen disabled while role active.
                        btnListen.Enabled = false;

                        // Step 25: close discovery listener once connected (in listen/receive role).
                        StopDiscoveryListener();
                    }
                    else if (msg.StartsWith("Phone disconnected") || msg.Contains("still listening"))
                    {
                        // Keep listening UI state; _receiver stays set until explicit Stop.
                        // Do not re-enable Start/Stop changes here.
                    }
                    else if (msg.Contains("Listener fatal") || msg.Contains("WASAPI playback init failed"))
                    {
                        // Fatal during listen setup: clean like stop.
                        _receiver?.Dispose();
                        _receiver = null;
                        btnStart.Enabled = true;
                        btnListen.Enabled = true;
                        btnStop.Enabled = false;
                        trkGain.Enabled = true;
                        _tray.Text = "AudioBridge";
                        ShowWindow();
                        // Re-arm discovery after fatal (e.g. bad prior bind IP); allows fresh beacon to help next attempt.
                        StartDiscoveryListenerIfNeeded();
                    }
                });
                r.Start();
            }
            catch (Exception ex)
            {
                Invoke(() =>
                {
                    lblStatus.Text    = $"Error: {ex.Message}";
                    btnStart.Enabled  = true;
                    btnListen.Enabled = true;
                    trkGain.Enabled   = true;
                    // Re-arm discovery on setup error so beacon can still help recover.
                    StartDiscoveryListenerIfNeeded();
                });
            }
        });
    }

    private void StopActiveSenderIfAny()
    {
        if (_sender != null)
        {
            _sender.Dispose();
            _sender = null;
            // UI reset bits for send path (mirrors parts of old btnStop but without full stop UI).
            btnStart.Enabled = true;
            btnListen.Enabled = true;
            btnStop.Enabled  = false;
            _tray.Text       = "AudioBridge";
            _menuSpeakers.Enabled = false;
            _menuSpeakers.Checked = false;
            trkGain.Enabled = true;
        }
        // After stopping prior sender (e.g. before switching to listen or explicit), re-arm discovery.
        StartDiscoveryListenerIfNeeded();
    }

    private void StopActiveReceiverIfAny()
    {
        if (_receiver != null)
        {
            _receiver.Dispose();
            _receiver = null;
            btnStart.Enabled = true;
            btnListen.Enabled = true;
            btnStop.Enabled  = false;
            _tray.Text       = "AudioBridge";
            trkGain.Enabled  = true;
            // Keep window visible or not as appropriate; caller will set status.
        }
        // After stopping prior receiver (e.g. before switching to send), re-arm discovery.
        StartDiscoveryListenerIfNeeded();
    }

    // ── Step 25: UDP discovery listener (UdpClient on 12344) + auto-fill + balloon ──
    // Listens for beacons of form "ABCD:<tcpListenPort>:<displayName>" (UTF8).
    // On valid beacon from phone (in its listener mode), auto-fills txtHost with *sender* IP
    // unless user manually edited the field since last auto or start. Shows rate-limited
    // tray balloon. Started on startup/Shown; closed once a connect succeeds (either role).
    // Re-armed after explicit Stop (so next listen-for-phone or send can discover).

    private void StartDiscoveryListenerIfNeeded()
    {
        if (_sender != null || _receiver != null) return;
        if (_discoveryCts != null && !_discoveryCts.IsCancellationRequested) return;

        StopDiscoveryListener(); // ensure clean prior

        _discoveryCts = new CancellationTokenSource();
        var token = _discoveryCts.Token;
        _discoveryTask = Task.Run(() => DiscoveryReceiveLoop(token));
    }

    private void StopDiscoveryListener()
    {
        var cts = _discoveryCts;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            _discoveryCts = null;
        }
        // Task will observe cancel, close its UdpClient, and exit. Fire-and-forget is fine.
    }

    private void DiscoveryReceiveLoop(CancellationToken ct)
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(12344);
            // Best-effort reuse in case of rapid restart (e.g. after stop + re-show).
            try { udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); } catch { }

            IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Use timeout so we can periodically check cancellation without dedicated async receive.
                    udp.Client.ReceiveTimeout = 1000;
                    byte[] data = udp.Receive(ref remoteEp);
                    if (data == null || data.Length == 0) continue;

                    string text = Encoding.UTF8.GetString(data).Trim('\0', ' ', '\r', '\n', '\t');
                    if (!text.StartsWith("ABCD:")) continue;

                    var parts = text.Split(':', 3);
                    if (parts.Length < 2) continue;
                    if (!int.TryParse(parts[1], out int beaconPort) || beaconPort <= 0 || beaconPort > 65535) continue;

                    // Valid beacon from phone listener. Use the *packet sender's* IP for txtHost (respecting manual-edit guard)
                    // and — crucially — set txtPort to the exact port advertised in the beacon.
                    // This ensures that when the PC "recognizes" the phone (via "Receive from PC" on Android),
                    // clicking Start will connect to the correct TCP port the Android Receiver/ServerSocket is actually listening on.
                    // Previously beaconPort was parsed only for validation and then ignored, which could cause
                    // "recognizes but cannot connect" if txtPort.Text was stale, default-mismatched, or edited.
                    string phoneIp = remoteEp.Address.ToString();
                    Invoke(() =>
                    {
                        TryAutoFillHostFromDiscovery(phoneIp);
                        txtPort.Text = beaconPort.ToString();
                    });
                }
                catch (SocketException sx) when (sx.SocketErrorCode == SocketError.TimedOut || sx.SocketErrorCode == SocketError.Interrupted)
                {
                    // Expected for our poll timeout or during shutdown.
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    // Swallow bad packets / transient errors; discovery is best-effort.
                }
            }
        }
        catch
        {
            // Bind failure or other fatal for this loop (e.g. port in use by another instance) — silent.
        }
        finally
        {
            try { udp?.Close(); } catch { }
        }
    }

    private void TryAutoFillHostFromDiscovery(string ip)
    {
        if (_sender != null || _receiver != null) return;

        string current = (txtHost.Text ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(current) && _hostManuallyEdited)
            return; // do not overwrite manual entry (per Step 25)

        _isAutoFilling = true;
        try
        {
            txtHost.Text = ip;
        }
        finally
        {
            _isAutoFilling = false;
        }
        _hostManuallyEdited = false; // treat as auto-filled now; next user keystroke will set manual flag

        // Rate-limited balloon per answers (Info, ~2500ms, once per ~25-30s to avoid spam from 2s beacons).
        var now = DateTime.UtcNow;
        if ((now - _lastDiscoveryBalloon).TotalSeconds > 25)
        {
            _lastDiscoveryBalloon = now;
            try
            {
                _tray.ShowBalloonTip(2500, "AudioBridge", $"Phone found at {ip} — click Start to connect.", ToolTipIcon.Info);
            }
            catch { }
        }
    }
}
