using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AudioBridge;

/// <summary>
/// The main window. Two big choices ("PC sound → Phone", "Phone sound → PC"), one Stop button,
/// and a status line that always says what is happening and what to do next.
/// The phone is found automatically; typing an address is only a fallback.
/// </summary>
public sealed class Form1 : Form
{
    private enum Mode { Idle, ToPhone, FromPhone }

    // Same wording as the phone app, so instructions can refer to the buttons by name.
    private const string ToPhoneTitle   = "PC sound → Phone";
    private const string FromPhoneTitle = "Phone sound → PC";

    // ── controls ──────────────────────────────────────────────────────────────
    private readonly StatusDot _dot = new();
    private readonly Label     _lblHeadline = new();
    private readonly Label     _lblDetail = new();
    private readonly ModeCard  _cardToPhone = new();
    private readonly ModeCard  _cardFromPhone = new();
    private readonly Button    _btnStop = new();
    private readonly Label     _lblVolume = new();
    private readonly TrackBar  _trkGain = new();
    private readonly Label     _lblGainPct = new();
    private readonly CheckBox  _chkMute = new();
    private readonly LinkLabel _lnkDetails = new();
    private readonly Panel     _pnlDetails = new();
    private readonly TextBox   _txtHost = new();
    private readonly TextBox   _txtPort = new();
    private readonly Label     _lblThisPc = new();
    private readonly TextBox   _txtLog = new();
    private readonly Panel     _pnlPair = new();   // shown instead of the mode cards until paired
    private readonly TextBox   _txtCode = new();
    private readonly Button    _btnPair = new();
    private readonly Label     _lblPaired = new();
    private readonly LinkLabel _lnkUnpair = new();
    private readonly LinkLabel _lnkGetApp = new();
    private readonly LinkLabel _lnkUpdate = new();
    private bool _checkingUpdate;
    private readonly ToolTip   _tips = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 1000 };

    private NotifyIcon        _tray = null!;
    private ToolStripMenuItem _miToPhone = null!;
    private ToolStripMenuItem _miFromPhone = null!;
    private ToolStripMenuItem _miStop = null!;
    private Icon _icoIdle = null!, _icoWaiting = null!, _icoConnected = null!, _icoError = null!;

    // ── state (UI thread only) ────────────────────────────────────────────────
    private readonly Settings _settings = Settings.Load();
    private Mode      _mode = Mode.Idle;
    private LinkState _link = LinkState.Waiting;
    private string    _linkDetail = "";
    private string?   _error;
    private Sender?   _sender;
    private Receiver? _receiver;
    private readonly BeaconListener _phoneFinder = new();
    private readonly Announcer      _announcer = new();

    // Keeping the two devices on the same direction (see Discovery.cs). _identity is a cached
    // copy of who this PC is paired with; _epoch counts direction choices across both devices.
    private Identity _identity;
    private long     _epoch;
    private DateTime _lastReplyUtc = DateTime.MinValue;

    private DateTime _phoneSeenUtc = DateTime.MinValue;
    private string   _phoneName;

    // Phones currently showing a pairing code, by device ID.
    private readonly Dictionary<string, (string Ip, int Port, string Name, DateTime SeenUtc)> _pairCandidates = new();
    private bool _pairing;

    /// <summary>Where both apps can be downloaded (opened by "Get the phone app").</summary>
    private const string DownloadUrl = "https://github.com/Stastyle/AudioBridge/releases/latest";
    private bool     _settingHostFromCode;
    private bool     _exiting;
    private string   _lastLog = "";
    private int      _collapsedHeight;
    private RegisteredWaitHandle? _showSignalWait;

    // Starting and stopping audio touches COM audio devices and can take a moment, so it runs
    // off the UI thread, strictly one operation after another.
    private Task _lifecycle = Task.CompletedTask;

    public Form1()
    {
        _phoneName = _settings.IsPaired ? _settings.PairedPhoneName : "";
        _identity  = _settings.ToIdentity();
        _epoch     = _settings.ModeEpoch;
        BuildUi();
        BuildTray();
        ApplySettingsToUi();
        RefreshUi();
    }

    // ── construction ──────────────────────────────────────────────────────────

    private void BuildUi()
    {
        SuspendLayout();

        Text            = "AudioBridge";
        Font            = new Font("Segoe UI", 9f);
        BackColor       = Color.FromArgb(250, 250, 250);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox     = false;
        StartPosition   = FormStartPosition.CenterScreen;

        const int L = 20, W = 440;

        _dot.SetBounds(L, 22, 16, 16);

        _lblHeadline.SetBounds(L + 24, 14, W - 24, 30);
        _lblHeadline.Font = new Font("Segoe UI Semibold", 13f);
        _lblHeadline.ForeColor = Palette.Text;
        _lblHeadline.AutoEllipsis = true;
        _lblHeadline.UseMnemonic = false;

        _lblDetail.SetBounds(L + 24, 46, W - 24, 52);
        _lblDetail.ForeColor = Palette.Muted;
        _lblDetail.UseMnemonic = false;

        _cardToPhone.SetBounds(L, 106, W, 64);
        _cardToPhone.Glyph    = Palette.GlyphHeadphones;
        _cardToPhone.Title    = ToPhoneTitle;
        _cardToPhone.Subtitle = "Hear this PC in the headphones connected to your phone";
        _cardToPhone.AccessibleName = ToPhoneTitle;
        _cardToPhone.TabIndex = 0;
        _cardToPhone.Click += (_, _) => UserChoose(Mode.ToPhone);

        _cardFromPhone.SetBounds(L, 178, W, 64);
        _cardFromPhone.Glyph    = Palette.GlyphSpeakers;
        _cardFromPhone.Title    = FromPhoneTitle;
        _cardFromPhone.Subtitle = "Hear your phone's music and videos on this PC's speakers";
        _cardFromPhone.AccessibleName = FromPhoneTitle;
        _cardFromPhone.TabIndex = 1;
        _cardFromPhone.Click += (_, _) => UserChoose(Mode.FromPhone);

        _btnStop.SetBounds(L, 252, W, 34);
        _btnStop.Text = "Stop";
        _btnStop.TabIndex = 2;
        _btnStop.Click += (_, _) => UserChoose(Mode.Idle);

        // ── pairing (takes the place of the two cards and Stop until a phone is paired) ──
        _pnlPair.SetBounds(L, 106, W, 180);
        _pnlPair.Visible = false;

        var lblCode = new Label { Text = "Code shown on the phone", ForeColor = Palette.Text };
        lblCode.SetBounds(0, 6, W, 20);

        _txtCode.SetBounds(0, 30, 180, 40);
        _txtCode.Font = new Font("Segoe UI", 18f);
        _txtCode.MaxLength = 7; // 6 digits, and a space if typed as shown ("123 456")
        _txtCode.TextAlign = HorizontalAlignment.Center;
        _txtCode.PlaceholderText = "000 000";
        _txtCode.AccessibleName = "Pairing code";
        _txtCode.TabIndex = 0;
        _txtCode.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            StartPairing();
        };

        _btnPair.SetBounds(192, 30, 110, 40);
        _btnPair.Text = "Pair";
        _btnPair.AccessibleName = "Pair";
        _btnPair.TabIndex = 1;
        _btnPair.Click += (_, _) => StartPairing();

        var lblPairHelp = new Label
        {
            Text = "Pairing is done once. After it, this PC only ever plays on your phone and only " +
                   "accepts sound from it, even when other people nearby use AudioBridge too.",
            ForeColor = Palette.Muted,
        };
        lblPairHelp.SetBounds(0, 84, W, 52);

        _pnlPair.Controls.AddRange(new Control[] { lblCode, _txtCode, _btnPair, lblPairHelp });

        var separator = new Label { BackColor = Palette.Border };
        separator.SetBounds(L, 300, W, 1);

        _lblVolume.SetBounds(L, 318, 160, 20);
        _lblVolume.Text = "Volume sent to the phone";

        _trkGain.AutoSize = false;
        _trkGain.SetBounds(L + 162, 312, 226, 32);
        _trkGain.Minimum = 0;
        _trkGain.Maximum = 100;
        _trkGain.TickStyle = TickStyle.None;
        _trkGain.SmallChange = 5;
        _trkGain.LargeChange = 10;
        _trkGain.TabIndex = 3;
        _trkGain.AccessibleName = "Volume sent to the phone";
        _trkGain.ValueChanged += (_, _) => OnGainChanged();

        _lblGainPct.SetBounds(L + 394, 318, 46, 20);
        _lblGainPct.TextAlign = ContentAlignment.TopRight;

        _chkMute.SetBounds(L, 350, W, 24);
        _chkMute.Text = "Keep this PC's speakers quiet while its sound plays on the phone";
        _chkMute.TabIndex = 4;
        _chkMute.CheckedChanged += (_, _) => OnMuteChanged();

        _lnkDetails.SetBounds(L, 382, 150, 20);
        _lnkDetails.Text = "Connection details ▾";
        _lnkDetails.LinkBehavior = LinkBehavior.HoverUnderline;
        _lnkDetails.LinkColor = Palette.Accent;
        _lnkDetails.TabIndex = 5;
        _lnkDetails.LinkClicked += (_, _) => ToggleDetails();

        _lnkUpdate.SetBounds(L + 150, 382, 140, 20);
        _lnkUpdate.Text = "Check for updates";
        _lnkUpdate.TextAlign = ContentAlignment.TopCenter;
        _lnkUpdate.LinkBehavior = LinkBehavior.HoverUnderline;
        _lnkUpdate.LinkColor = Palette.Accent;
        _lnkUpdate.TabIndex = 6;
        _lnkUpdate.LinkClicked += (_, _) => _ = CheckForUpdatesAsync();

        _lnkGetApp.SetBounds(L + 290, 382, 150, 20);
        _lnkGetApp.Text = "Get the phone app";
        _lnkGetApp.TextAlign = ContentAlignment.TopRight;
        _lnkGetApp.LinkBehavior = LinkBehavior.HoverUnderline;
        _lnkGetApp.LinkColor = Palette.Accent;
        _lnkGetApp.TabIndex = 7;
        _lnkGetApp.LinkClicked += (_, _) => OpenDownloadPage();

        // ── details (collapsed by default) ──
        _pnlDetails.SetBounds(L, 410, W, 230);
        _pnlDetails.Visible = false;

        _lblPaired.SetBounds(0, 3, 270, 20);
        _lblPaired.AutoEllipsis = true;
        _lblPaired.UseMnemonic = false;

        _lnkUnpair.SetBounds(270, 3, 170, 20);
        _lnkUnpair.Text = "Pair a different phone";
        _lnkUnpair.TextAlign = ContentAlignment.TopRight;
        _lnkUnpair.LinkBehavior = LinkBehavior.HoverUnderline;
        _lnkUnpair.LinkColor = Palette.Accent;
        _lnkUnpair.LinkClicked += (_, _) => ForgetPairing();

        var lblAddr = new Label { Text = "Phone address" };
        lblAddr.SetBounds(0, 31, 92, 20);
        _txtHost.SetBounds(96, 28, 170, 23);
        _txtHost.PlaceholderText = "found automatically";
        _txtHost.AccessibleName = "Phone address";
        _txtHost.TextChanged += (_, _) => OnHostEdited();
        var lblPort = new Label { Text = "Port" };
        lblPort.SetBounds(282, 31, 30, 20);
        _txtPort.SetBounds(314, 28, 60, 23);
        _txtPort.AccessibleName = "Port";

        var lblAddrHint = new Label
        {
            Text = "You only need to type this if the phone isn't found by itself. " +
                   "The phone shows its address while it waits.",
            ForeColor = Palette.Muted,
        };
        lblAddrHint.SetBounds(0, 56, W, 34);

        _lblThisPc.SetBounds(0, 94, W, 20);
        _lblThisPc.ForeColor = Palette.Muted;
        _lblThisPc.AutoEllipsis = true;
        _lblThisPc.UseMnemonic = false;

        _txtLog.SetBounds(0, 118, W, 106);
        _txtLog.Multiline = true;
        _txtLog.ReadOnly = true;
        _txtLog.ScrollBars = ScrollBars.Vertical;
        _txtLog.BackColor = Color.White;
        _txtLog.Font = new Font("Consolas", 8.5f);
        _txtLog.AccessibleName = "Log";
        _txtLog.TabStop = false;

        _pnlDetails.Controls.AddRange(new Control[]
        {
            _lblPaired, _lnkUnpair, lblAddr, _txtHost, lblPort, _txtPort, lblAddrHint, _lblThisPc, _txtLog,
        });

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode       = AutoScaleMode.Dpi;
        ClientSize          = new Size(L + W + L, 412);

        Controls.AddRange(new Control[]
        {
            _dot, _lblHeadline, _lblDetail, _cardToPhone, _cardFromPhone, _btnStop, _pnlPair, separator,
            _lblVolume, _trkGain, _lblGainPct, _chkMute, _lnkDetails, _lnkUpdate, _lnkGetApp, _pnlDetails,
        });

        _tips.SetToolTip(_lnkUpdate, $"This is version {Updater.Display(Updater.Current)}.");
        _tips.SetToolTip(_trkGain, "How loud this PC's sound is on the phone. You can also use the phone's volume keys.");

        _icoIdle      = Palette.MakeIcon(Palette.Idle, 32);
        _icoWaiting   = Palette.MakeIcon(Palette.Waiting, 32);
        _icoConnected = Palette.MakeIcon(Palette.Connected, 32);
        _icoError     = Palette.MakeIcon(Palette.Error, 32);
        Icon = Palette.MakeIcon(Palette.Accent, 48);

        _uiTimer.Tick += (_, _) => RefreshUi();

        ResumeLayout(false);
        PerformLayout();
    }

    private void BuildTray()
    {
        _miToPhone   = new ToolStripMenuItem(ToPhoneTitle,   null, (_, _) => UserChoose(Mode.ToPhone));
        _miFromPhone = new ToolStripMenuItem(FromPhoneTitle, null, (_, _) => UserChoose(Mode.FromPhone));
        _miStop      = new ToolStripMenuItem("Stop",         null, (_, _) => UserChoose(Mode.Idle));

        var menu = new ContextMenuStrip();
        menu.Items.Add(_miToPhone);
        menu.Items.Add(_miFromPhone);
        menu.Items.Add(_miStop);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open AudioBridge", null, (_, _) => ShowWindow());
        menu.Items.Add("Check for updates", null, (_, _) => { ShowWindow(); _ = CheckForUpdatesAsync(); });
        menu.Items.Add("Exit", null, (_, _) => ExitApp());

        _tray = new NotifyIcon
        {
            Icon = _icoIdle,
            Text = "AudioBridge",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
    }

    private void ApplySettingsToUi()
    {
        _settingHostFromCode = true;
        _txtHost.Text = _settings.PhoneHost;
        _settingHostFromCode = false;
        _txtPort.Text = _settings.Port.ToString();
        _trkGain.Value = _settings.GainPercent;
        _lblGainPct.Text = $"{_settings.GainPercent}%";
        _chkMute.Checked = _settings.MuteSpeakers;

        var addrs = Discovery.LocalAddresses();
        _lblThisPc.Text = addrs.Count > 0
            ? $"This PC: {Environment.MachineName}  ·  {string.Join(", ", addrs.Take(3))}"
            : $"This PC: {Environment.MachineName}  ·  not connected to a network";
    }

    // ── window lifetime ───────────────────────────────────────────────────────

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _collapsedHeight = ClientSize.Height;

        _phoneFinder.StateReceived += (ip, msg) => Post(() => OnPhoneState(ip, msg));
        _phoneFinder.PairingFound += (ip, port, id, name) => Post(() => OnPairingPhoneFound(ip, port, id, name));
        if (!_phoneFinder.Start())
            Log("Automatic phone discovery is unavailable (UDP port 12344 is in use). Type the phone's address under Connection details.");
        _announcer.Start();
        Announce();

        // A second launch asks the running copy to show its window instead of starting again.
        _showSignalWait = ThreadPool.RegisterWaitForSingleObject(
            Program.ShowSignal, (_, _) => Post(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        RecoverFromUncleanExit();
        _uiTimer.Start();
    }

    /// <summary>
    /// With VB-Cable, sending redirects the Windows default playback device. If the app was
    /// killed mid-stream, that redirect is still in place and the PC seems to have no sound.
    /// </summary>
    private void RecoverFromUncleanExit()
    {
        string id = _settings.RestoreDefaultDeviceId;
        if (string.IsNullOrEmpty(id)) return;

        _settings.RestoreDefaultDeviceId = "";
        _settings.Save();
        Enqueue(() =>
        {
            try
            {
                WasapiLoopback.RestoreDefaultRender(id);
                Post(() => Log("AudioBridge didn't close cleanly last time. Your normal playback device has been restored."));
            }
            catch (Exception ex)
            {
                Post(() => Log($"Couldn't restore the previous playback device: {ex.Message}"));
            }
        });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window while sound is playing keeps it playing (in the tray).
        // Closing it while nothing is happening really closes the app.
        if (e.CloseReason == CloseReason.UserClosing && !_exiting && _mode != Mode.Idle)
        {
            e.Cancel = true;
            Hide();
            if (!_settings.TrayHintShown)
            {
                _settings.TrayHintShown = true;
                _settings.Save();
                _tray.ShowBalloonTip(4000, "AudioBridge is still running",
                    "The sound keeps playing. Click this icon to open AudioBridge, or right-click it to stop.", ToolTipIcon.Info);
            }
            return;
        }

        Shutdown();
        base.OnFormClosing(e);
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    private void Shutdown()
    {
        _uiTimer.Stop();
        _showSignalWait?.Unregister(null);
        _phoneFinder.Dispose();
        ReadSettingsFromUi();
        if (_mode != Mode.Idle && _settings.IsPaired)
        {
            // Closing the app is a Stop: tell the phone, so it doesn't sit waiting for this PC.
            StopCurrent();
            _epoch++;
            _settings.ModeEpoch = _epoch;
            Announce();
            _announcer.SendNow();
            _announcer.SendNow();
        }
        _announcer.Dispose();
        StopCurrent();
        // Give the audio teardown (un-mute speakers / restore the default device) time to finish.
        try { _lifecycle.Wait(4000); } catch { }
        _settings.RestoreDefaultDeviceId = "";
        _settings.Save();
        _tray.Visible = false;
        _tray.Dispose();
    }

    private void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    // ── starting and stopping ─────────────────────────────────────────────────

    private void StartToPhone()
    {
        if (_mode == Mode.ToPhone || !_settings.IsPaired) return;
        if (!TryReadPort(out int port)) return;

        StopCurrent();
        _error = null;
        ReadSettingsFromUi();
        _settings.Save();

        var s = new Sender(_txtHost.Text.Trim(), port, _identity)
        {
            MuteSpeakers   = _chkMute.Checked,
            GainMultiplier = _trkGain.Value / 100f,
        };
        s.OnState += (state, detail) => Post(() => { if (ReferenceEquals(_sender, s)) OnLinkState(state, detail); });
        s.OnLog   += msg => Post(() => Log(msg));

        _sender     = s;
        _mode       = Mode.ToPhone;
        _link       = LinkState.Waiting;
        _linkDetail = "";
        Log($"Starting: {ToPhoneTitle}");

        Enqueue(() =>
        {
            try
            {
                s.Start();
                bool vbCable = s.UsingVbCable;
                string restoreId = s.PreviousDefaultRenderId;
                Post(() =>
                {
                    if (!ReferenceEquals(_sender, s)) return;
                    _settings.RestoreDefaultDeviceId = restoreId;
                    _settings.Save();
                    _chkMute.Enabled = !vbCable;
                    _tips.SetToolTip(_chkMute, vbCable
                        ? "VB-Cable is installed, so this PC's speakers are always quiet while sending."
                        : "");
                });
            }
            catch (Exception ex)
            {
                s.Dispose();
                Post(() => { if (ReferenceEquals(_sender, s)) Fail($"Couldn't capture this PC's sound ({ex.Message})."); });
            }
        });

        RefreshUi();
    }

    private void StartFromPhone()
    {
        if (_mode == Mode.FromPhone || !_settings.IsPaired) return;
        if (!TryReadPort(out int port)) return;

        StopCurrent();
        _error = null;
        ReadSettingsFromUi();
        _settings.Save();

        var r = new Receiver(port, _identity);
        r.OnState += (state, detail) => Post(() => { if (ReferenceEquals(_receiver, r)) OnLinkState(state, detail); });
        r.OnLog   += msg => Post(() => Log(msg));

        _receiver   = r;
        _mode       = Mode.FromPhone;
        _link       = LinkState.Waiting;
        _linkDetail = "";
        Log($"Starting: {FromPhoneTitle}");

        Enqueue(() =>
        {
            try
            {
                r.Start();
            }
            catch (Exception ex)
            {
                r.Dispose();
                Post(() => { if (ReferenceEquals(_receiver, r)) Fail(ex.Message); });
            }
        });

        RefreshUi();
    }

    private void StopByUser()
    {
        if (_mode == Mode.Idle) return;
        StopCurrent();
        _error = null;
        Log("Stopped.");
        RefreshUi();
    }

    /// <summary>Tears down whatever is running. Safe to call when nothing is.</summary>
    private void StopCurrent()
    {
        var s = _sender;
        var r = _receiver;
        _sender = null;
        _receiver = null;

        if (s != null || r != null)
        {
            Enqueue(() =>
            {
                s?.Dispose();
                r?.Dispose();
                if (s != null)
                    Post(() =>
                    {
                        if (_sender != null) return; // a new send already started and owns the marker
                        _settings.RestoreDefaultDeviceId = "";
                        _settings.Save();
                    });
            });
        }

        _mode = Mode.Idle;
        _chkMute.Enabled = true;
        _tips.SetToolTip(_chkMute, "");
    }

    private void Fail(string message)
    {
        StopCurrent();
        _error = message;
        Log($"Error: {message}");
        // Counts as a Stop for the phone too; otherwise it would keep asking this PC to try again.
        BumpEpoch();
        Announce(burst: true);
        RefreshUi();
        if (!Visible)
            _tray.ShowBalloonTip(5000, "AudioBridge stopped", message, ToolTipIcon.Error);
    }

    private void OnLinkState(LinkState state, string detail)
    {
        bool changed = state != _link;
        _link = state;
        _linkDetail = detail;
        Announce(); // announcing stops once connected, and resumes if the connection drops
        RefreshUi();

        if (changed && !Visible)
        {
            if (state == LinkState.Connected)
                _tray.ShowBalloonTip(2500, "AudioBridge", _lblHeadline.Text, ToolTipIcon.Info);
            else
                _tray.ShowBalloonTip(2500, "AudioBridge", "The phone disconnected. Waiting for it to come back…", ToolTipIcon.Warning);
        }
    }

    // ── discovery ─────────────────────────────────────────────────────────────

    // ── keeping the two devices on the same direction ─────────────────────────

    private static int ModeCode(Mode m) => m switch
    {
        Mode.ToPhone   => StateMessage.PcToPhone,
        Mode.FromPhone => StateMessage.PhoneToPc,
        _              => StateMessage.Stopped,
    };

    /// <summary>The user picked a direction (or Stop) on this PC. The phone will follow.</summary>
    private void UserChoose(Mode mode)
    {
        if (!_settings.IsPaired || mode == _mode) return;

        BumpEpoch();
        switch (mode)
        {
            case Mode.ToPhone:   StartToPhone();   break;
            case Mode.FromPhone: StartFromPhone(); break;
            default:             StopByUser();     break;
        }
        Announce(burst: true);
    }

    private void BumpEpoch()
    {
        _epoch++;
        _settings.ModeEpoch = _epoch;
        _settings.Save();
    }

    /// <summary>Brings what this PC tells the phone up to date with the current state.</summary>
    private void Announce(bool burst = false)
    {
        if (!_identity.IsPaired)
        {
            _announcer.Set(null, false, "");
            return;
        }

        // The port matters for "Phone sound → PC": it is where the phone connects to.
        int port = _mode == Mode.FromPhone && int.TryParse(_txtPort.Text.Trim(), out int p) ? p : 0;
        string text = StateMessage.Build(_settings.DeviceId, _epoch, ModeCode(_mode), port, _identity.PairKey!);
        bool waiting = _mode != Mode.Idle && _link != LinkState.Connected;
        _announcer.Set(text, continuous: waiting, unicastHost: _txtHost.Text.Trim());
        if (burst) _announcer.Burst();
    }

    /// <summary>The paired phone said which direction it is in.</summary>
    private void OnPhoneState(string ip, StateMessage msg)
    {
        // Other people's devices talk on the same network. Only our own phone counts, and only
        // if the message really carries our pairing key.
        if (!_identity.IsPaired || msg.SenderId != _settings.PairedPhoneId) return;
        if (!msg.IsAuthentic(_identity.PairKey!)) return;

        int mine = ModeCode(_mode);
        bool differs = msg.Mode != mine;

        // The more recent choice wins. With equal counts (one side restarted), a running
        // direction beats "stopped", and otherwise the lower device ID decides.
        bool phoneWins = msg.Epoch > _epoch ||
            (msg.Epoch == _epoch && differs &&
             (mine == StateMessage.Stopped ||
              (msg.Mode != StateMessage.Stopped && string.CompareOrdinal(msg.SenderId, _settings.DeviceId) < 0)));

        if (phoneWins)
        {
            _epoch = msg.Epoch;
            _settings.ModeEpoch = _epoch;
            _settings.Save();
            if (differs) Follow(msg.Mode, ip, msg.Port);
        }
        else if (msg.Epoch < _epoch || differs)
        {
            // The phone is behind (it missed our last change). Tell it again, at most once a second.
            if ((DateTime.UtcNow - _lastReplyUtc).TotalSeconds >= 1)
            {
                _lastReplyUtc = DateTime.UtcNow;
                _announcer.Burst(1);
            }
            return;
        }

        // Same direction on both sides. For "PC sound → Phone" the message also says where the
        // phone is listening right now.
        if (msg.Mode == StateMessage.PcToPhone && msg.Port > 0) OnPhoneFound(ip, msg.Port);
    }

    private void Follow(int mode, string ip, int port)
    {
        switch (mode)
        {
            case StateMessage.PcToPhone:
                Log($"{Capitalize(PhoneLabel)} chose “{ToPhoneTitle}”.");
                if (port > 0) OnPhoneFound(ip, port);
                StartToPhone();
                break;

            case StateMessage.PhoneToPc:
                Log($"{Capitalize(PhoneLabel)} chose “{FromPhoneTitle}”.");
                StartFromPhone();
                break;

            default:
                if (_mode == Mode.Idle) break;
                StopCurrent();
                _error = null;
                Log($"Stopped from {PhoneLabel}.");
                RefreshUi();
                break;
        }
        Announce();
        if (!Visible && mode != StateMessage.Stopped)
            _tray.ShowBalloonTip(2500, "AudioBridge", $"{Capitalize(PhoneLabel)} switched to “{(mode == StateMessage.PcToPhone ? ToPhoneTitle : FromPhoneTitle)}”.", ToolTipIcon.Info);
    }

    /// <summary>The paired phone is listening for PC sound at this address right now.</summary>
    private void OnPhoneFound(string ip, int port)
    {
        bool isNew = (DateTime.UtcNow - _phoneSeenUtc).TotalSeconds > 6;
        _phoneSeenUtc = DateTime.UtcNow;

        // It wins over whatever address was remembered (phones get a new address from the
        // router every so often).
        if (!_txtHost.Focused && !_txtPort.Focused)
        {
            if (_txtHost.Text.Trim() != ip)
            {
                _settingHostFromCode = true;
                _txtHost.Text = ip;
                _settingHostFromCode = false;
            }
            if (_txtPort.Text.Trim() != port.ToString())
                _txtPort.Text = port.ToString();
        }

        if (_settings.PhoneHost != ip || _settings.Port != port)
        {
            _settings.PhoneHost = ip;
            _settings.Port = port;
            _settings.Save();
        }

        if (isNew) Log($"Found {PhoneLabel} at {ip}:{port}.");

        if (_mode == Mode.ToPhone && _link == LinkState.Waiting)
            _sender?.SetTarget(ip, port);

        RefreshUi();
    }

    private void OnHostEdited()
    {
        if (_settingHostFromCode) return;
        if (_mode == Mode.ToPhone && _link == LinkState.Waiting && int.TryParse(_txtPort.Text.Trim(), out int port))
            _sender?.SetTarget(_txtHost.Text.Trim(), port);
    }

    private string PhoneLabel => string.IsNullOrWhiteSpace(_phoneName) ? "the phone" : _phoneName;

    // ── pairing ───────────────────────────────────────────────────────────────

    private void OnPairingPhoneFound(string ip, int port, string id, string name)
    {
        _pairCandidates[id] = (ip, port, name, DateTime.UtcNow);
        if (!_settings.IsPaired || id == _settings.PairedPhoneId) RefreshUi();
    }

    /// <summary>Phones that announced a pairing code in the last few seconds.</summary>
    private List<(string Ip, int Port, string Name)> PhonesShowingCode()
    {
        var now = DateTime.UtcNow;
        return _pairCandidates.Values
            .Where(c => (now - c.SeenUtc).TotalSeconds < 6)
            .Select(c => (c.Ip, c.Port, c.Name))
            .ToList();
    }

    /// <summary>
    /// True while the phone this PC is paired with is itself showing a pairing code: it forgot
    /// this PC (its pairings were cleared, or the app was reinstalled) and wants to pair again.
    /// </summary>
    private bool PairedPhoneAsksToPair() =>
        _settings.IsPaired &&
        _pairCandidates.TryGetValue(_settings.PairedPhoneId, out var c) &&
        (DateTime.UtcNow - c.SeenUtc).TotalSeconds < 6;

    private void StartPairing()
    {
        if (_pairing || (_settings.IsPaired && !PairedPhoneAsksToPair())) return;

        string code = new string(_txtCode.Text.Where(char.IsDigit).ToArray());
        if (code.Length != 6)
        {
            _error = "The pairing code has 6 digits. On the phone, open AudioBridge and tap “Pair with a PC” to see it.";
            RefreshUi();
            return;
        }

        // The code picks the phone: it is tried against every phone that is showing one, and
        // only the phone showing this code accepts it.
        var targets = PhonesShowingCode().Select(c => (c.Ip, c.Port)).ToList();
        string typed = _txtHost.Text.Trim();
        if (typed.Length > 0 && targets.All(t => t.Ip != typed)) targets.Add((typed, Pairing.Port));
        if (targets.Count == 0)
        {
            _error = "No phone on this network is showing a pairing code. On the phone, tap “Pair with a PC” " +
                     "and keep that screen open. If it is open, type the phone's address under Connection details.";
            RefreshUi();
            return;
        }

        _pairing = true;
        _error = null;
        var me = _settings.ToIdentity();
        RefreshUi();

        Task.Run(() =>
        {
            Pairing.Result? result = null;
            string host = "";
            int reached = 0;
            foreach (var (ip, port) in targets)
            {
                try
                {
                    var r = Pairing.TryPair(ip, port, code, me);
                    reached++;
                    if (r != null) { result = r; host = ip; break; }
                }
                catch (Exception ex)
                {
                    Post(() => Log($"Pairing with {ip}: {ex.Message}"));
                }
            }
            Post(() => OnPairingFinished(result, host, reached));
        });
    }

    private void OnPairingFinished(Pairing.Result? result, string host, int reached)
    {
        _pairing = false;

        if (result == null)
        {
            _error = reached > 0
                ? "That code doesn't match the one on the phone. Check it and try again."
                : "Couldn't reach a phone that is showing a pairing code. Are the phone and this PC on the same Wi‑Fi?";
            RefreshUi();
            _txtCode.Focus();
            _txtCode.SelectAll();
            return;
        }

        StopCurrent(); // anything still running belongs to the previous pairing
        _settings.SetPairing(result.PhoneId, result.PhoneName, result.PairKey);
        _settings.PhoneHost = host;
        _settings.PhoneName = result.PhoneName;
        _settings.Save();

        _identity = _settings.ToIdentity();
        _epoch = _settings.ModeEpoch;
        _phoneName = result.PhoneName;
        _settingHostFromCode = true;
        _txtHost.Text = host;
        _settingHostFromCode = false;
        _txtCode.Clear();
        _pairCandidates.Clear();
        _error = null;
        Log($"Paired with {PhoneLabel}.");
        Announce();
        RefreshUi();
    }

    private void ForgetPairing()
    {
        if (!_settings.IsPaired) return;

        var answer = MessageBox.Show(this,
            $"Forget {PhoneLabel} and pair a different phone?\n\n" +
            $"This PC will not work with {PhoneLabel} again until they are paired once more.",
            "AudioBridge", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer != DialogResult.OK) return;

        if (_mode != Mode.Idle) UserChoose(Mode.Idle); // tells the phone to stop, while it still listens to us
        _announcer.SendNow();
        _settings.ClearPairing();
        _settings.PhoneHost = "";
        _settings.PhoneName = "";
        _settings.Save();

        _identity = _settings.ToIdentity();
        _epoch = 0;
        Announce();
        _phoneName = "";
        _phoneSeenUtc = DateTime.MinValue;
        _error = null;
        _settingHostFromCode = true;
        _txtHost.Text = "";
        _settingHostFromCode = false;
        Log("Pairing removed.");
        RefreshUi();
    }

    private void OpenDownloadPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(DownloadUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"Couldn't open the browser ({ex.Message}). The phone app is at {DownloadUrl}");
            if (!_pnlDetails.Visible) ToggleDetails();
        }
    }

    // ── updates ───────────────────────────────────────────────────────────────

    private async Task CheckForUpdatesAsync()
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        _lnkUpdate.Enabled = false;
        _lnkUpdate.Text = "Checking…";
        try
        {
            Updater.Release latest;
            try
            {
                latest = await Updater.GetLatestAsync();
            }
            catch (Exception ex)
            {
                Log($"Update check failed: {ex.Message}");
                if (MessageBox.Show(this,
                        "AudioBridge couldn't check for updates. Is this PC online?\n\nOpen the download page instead?",
                        "Check for updates", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    OpenUrl(Updater.ReleasesPage);
                return;
            }

            var current = Updater.Current;
            if (latest.Version <= current)
            {
                MessageBox.Show(this, $"You have the latest version ({Updater.Display(current)}).",
                    "Check for updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (latest.ExeUrl == null)
            {
                if (MessageBox.Show(this,
                        $"Version {Updater.Display(latest.Version)} is out, but it has no Windows download yet.\n\nOpen the download page?",
                        "Update available", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    OpenUrl(Updater.ReleasesPage);
                return;
            }

            string stops = _mode != Mode.Idle ? " Sound that is playing now stops for a moment." : "";
            if (MessageBox.Show(this,
                    $"AudioBridge {Updater.Display(latest.Version)} is available (you have {Updater.Display(current)}).\n\n" +
                    $"Download and install it now? AudioBridge restarts by itself.{stops}",
                    "Update available", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
                return;

            _lnkUpdate.Text = "Downloading…";
            string exe;
            try
            {
                exe = await Updater.DownloadAndReplaceAsync(latest);
            }
            catch (Exception ex)
            {
                Log($"Update failed: {ex.Message}");
                if (MessageBox.Show(this,
                        $"The update couldn't be installed ({ex.Message}).\n\nOpen the download page to get it by hand?",
                        "Update failed", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    OpenUrl(Updater.ReleasesPage);
                return;
            }

            Log($"Updated to {Updater.Display(latest.Version)}. Restarting…");
            Updater.StartUpdated(exe);
            ExitApp();
        }
        finally
        {
            _checkingUpdate = false;
            if (!IsDisposed)
            {
                _lnkUpdate.Text = "Check for updates";
                _lnkUpdate.Enabled = true;
            }
        }
    }

    private void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log($"Couldn't open the browser ({ex.Message}): {url}"); }
    }

    // ── settings and small handlers ───────────────────────────────────────────

    private bool TryReadPort(out int port)
    {
        if (int.TryParse(_txtPort.Text.Trim(), out port) && port >= 1 && port <= 65535)
            return true;

        _error = "The port under Connection details must be a number from 1 to 65535 (normally 12345).";
        if (!_pnlDetails.Visible) ToggleDetails();
        RefreshUi();
        return false;
    }

    private void ReadSettingsFromUi()
    {
        _settings.PhoneHost    = _txtHost.Text.Trim();
        _settings.PhoneName    = _phoneName;
        _settings.GainPercent  = _trkGain.Value;
        _settings.MuteSpeakers = _chkMute.Checked;
        if (int.TryParse(_txtPort.Text.Trim(), out int port) && port >= 1 && port <= 65535)
            _settings.Port = port;
    }

    private void OnGainChanged()
    {
        _lblGainPct.Text = $"{_trkGain.Value}%";
        if (_sender != null) _sender.GainMultiplier = _trkGain.Value / 100f;
    }

    private void OnMuteChanged()
    {
        _settings.MuteSpeakers = _chkMute.Checked;
        var s = _sender;
        if (s == null) return;
        bool mute = _chkMute.Checked;
        Enqueue(() => s.SetSpeakersMuted(mute));
    }

    private void ToggleDetails()
    {
        bool show = !_pnlDetails.Visible;
        _pnlDetails.Visible = show;
        _lnkDetails.Text = show ? "Connection details ▴" : "Connection details ▾";
        int height = show ? _pnlDetails.Bottom + LogicalToDeviceUnits(12) : _collapsedHeight;
        ClientSize = new Size(ClientSize.Width, height);
        if (show) _txtLog.SelectionStart = _txtLog.TextLength;
    }

    // ── presentation ──────────────────────────────────────────────────────────

    private void RefreshUi()
    {
        bool paired = _settings.IsPaired;
        bool rePair = PairedPhoneAsksToPair();
        bool showPairing = !paired || rePair;

        // Until a phone is paired there is nothing to start, so the pairing box takes the
        // place of the two choices. It also comes back when the paired phone asks to pair again.
        if (_pnlPair.Visible != showPairing)
        {
            _pnlPair.Visible       = showPairing;
            _cardToPhone.Visible   = !showPairing;
            _cardFromPhone.Visible = !showPairing;
            _btnStop.Visible       = !showPairing;
            if (showPairing && Visible) _txtCode.Focus();
        }
        _lnkUnpair.Visible = paired;
        _txtCode.Enabled = !_pairing;
        _btnPair.Enabled = !_pairing;
        string pairedText = paired ? $"Paired with: {PhoneLabel}" : "Not paired with a phone yet";
        if (_lblPaired.Text != pairedText) _lblPaired.Text = pairedText;

        Color color;
        string headline, detail;
        Icon icon;

        switch (_mode)
        {
            case var _ when rePair && !_pairing && _error == null:
                color = Palette.Accent; icon = _icoIdle;
                headline = $"{Capitalize(PhoneLabel)} asks to pair again";
                detail = "It no longer has a pairing with this PC. Type the code it is showing, then click Pair.";
                break;

            case Mode.ToPhone when _link == LinkState.Connected:
                color = Palette.Connected; icon = _icoConnected;
                headline = $"PC sound is playing on {PhoneLabel}";
                detail = "Adjust the volume below, or with the phone's volume keys.";
                break;

            case Mode.ToPhone:
                color = Palette.Waiting; icon = _icoWaiting;
                headline = $"Looking for {PhoneLabel}…";
                detail = (_linkDetail.Length > 0 ? _linkDetail + "\n" : "") +
                         "Open AudioBridge on the phone. It switches to this by itself.";
                break;

            case Mode.FromPhone when _link == LinkState.Connected:
                color = Palette.Connected; icon = _icoConnected;
                headline = "Phone sound is playing on this PC";
                detail = "Adjust the volume with the Windows volume control.";
                break;

            case Mode.FromPhone:
                color = Palette.Waiting; icon = _icoWaiting;
                headline = $"Waiting for {PhoneLabel}…";
                detail = _linkDetail.Length > 0
                    ? $"{_linkDetail}\nOpen AudioBridge on the phone and allow the Android prompt."
                    : "Open AudioBridge on the phone and allow the Android prompt that appears. " +
                      "If Windows asks about the firewall, choose Allow.";
                break;

            default:
                if (_pairing)
                {
                    color = Palette.Waiting; icon = _icoWaiting;
                    headline = "Pairing…";
                    detail = "Checking the code with the phone.";
                }
                else if (_error != null)
                {
                    color = Palette.Error; icon = _icoError;
                    headline = "That didn't work";
                    detail = _error;
                }
                else if (!paired)
                {
                    var showing = PhonesShowingCode();
                    if (showing.Count == 1)
                    {
                        color = Palette.Accent; icon = _icoIdle;
                        headline = $"{showing[0].Name} is ready to pair";
                        detail = "Type the code it is showing, then click Pair.";
                    }
                    else if (showing.Count > 1)
                    {
                        color = Palette.Accent; icon = _icoIdle;
                        headline = $"{showing.Count} phones are ready to pair";
                        detail = "Type the code shown on your own phone, then click Pair. The code picks the phone.";
                    }
                    else
                    {
                        color = Palette.Idle; icon = _icoIdle;
                        headline = "Pair with your phone";
                        detail = "On the phone, open AudioBridge and tap “Pair with a PC”. Then type the code " +
                                 "it shows here. Both must be on the same Wi‑Fi.";
                    }
                }
                else
                {
                    color = Palette.Idle; icon = _icoIdle;
                    headline = "Ready";
                    detail = $"Choose what you want to hear, here or on {PhoneLabel}. " +
                             "The other one follows by itself when AudioBridge is open on it.";
                }
                break;
        }

        _dot.Color = color;
        if (_lblHeadline.Text != headline) _lblHeadline.Text = headline;
        if (_lblDetail.Text != detail) _lblDetail.Text = detail;

        _cardToPhone.Selected   = _mode == Mode.ToPhone;
        _cardFromPhone.Selected = _mode == Mode.FromPhone;
        _btnStop.Enabled        = _mode != Mode.Idle;

        _miToPhone.Checked   = _mode == Mode.ToPhone;
        _miFromPhone.Checked = _mode == Mode.FromPhone;
        _miToPhone.Enabled   = paired;
        _miFromPhone.Enabled = paired;
        _miStop.Enabled      = _mode != Mode.Idle;

        if (!ReferenceEquals(_tray.Icon, icon)) _tray.Icon = icon;
        string tip = "AudioBridge – " + headline;
        if (tip.Length > 120) tip = tip.Substring(0, 120);
        if (_tray.Text != tip) _tray.Text = tip;
    }

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s.Substring(1);

    private void Log(string message)
    {
        if (message == _lastLog) return; // e.g. the same failed connection attempt every 2 seconds
        _lastLog = message;

        if (_txtLog.Lines.Length > 300)
            _txtLog.Lines = _txtLog.Lines.Skip(100).ToArray();
        _txtLog.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
    }

    // ── threading helpers ─────────────────────────────────────────────────────

    private void Post(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
        }
        catch { /* window is closing */ }
    }

    private void Enqueue(Action work)
    {
        _lifecycle = _lifecycle.ContinueWith(_ =>
        {
            try { work(); } catch { /* each operation reports its own errors */ }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiTimer.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
