using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace AudioBridge
{
    /// <summary>Where a Sender or Receiver currently stands.</summary>
    public enum LinkState
    {
        /// <summary>Not connected yet (or connection lost) and still trying.</summary>
        Waiting,
        /// <summary>Connected; audio is flowing.</summary>
        Connected,
    }

    /// <summary>
    /// PC → phone. Captures this PC's sound (WASAPI loopback) and streams it, encrypted, to the
    /// paired phone over TCP. Keeps retrying until stopped, so the phone can come and go.
    /// </summary>
    public sealed class Sender : IDisposable
    {
        private const int ConnectTimeoutMs = 5000;
        private const int RetryDelayMs     = 2000;

        /// <summary>
        /// How long silence is streamed after the PC goes quiet (see KeepAwakeLoop). Windows
        /// captures nothing while nothing plays, so without it the phone's audio path and the
        /// Bluetooth link to the headphones fall asleep, and waking them swallows the first
        /// second of the next sound (a short notification can vanish completely).
        /// </summary>
        private const int KeepAwakeMs = 60_000;

        private readonly Identity _identity;
        private readonly object _targetLock = new();
        private readonly object _connLock   = new();
        private readonly object _sendLock   = new(); // two threads send: capture and keep-awake
        private string _host;
        private int    _port;

        private WasapiLoopback? _loopback;
        private TcpClient?      _client;
        private NetworkStream?  _stream;
        private uint            _seq;
        private volatile bool   _active;
        private volatile bool   _stopRequested;
        private float           _gain = 1f;

        // Session keys, set by the handshake before any audio is sent.
        private byte[]? _aesKey;
        private byte[]? _baseNonce;

        private long _lastSoundTicks;          // Environment.TickCount64 when something audible was last captured
        private long _lastCaptureTicks;        // ... when Windows last delivered anything, audible or not
        private int  _lastSampleRate = 48000;
        private int  _lastChannels   = 2;

        /// <summary>Raised on a background thread. The string is a human-readable detail.</summary>
        public event Action<LinkState, string>? OnState;

        /// <summary>Technical details for the log (background thread).</summary>
        public event Action<string>? OnLog;

        /// <summary>Applied when Start() is called. No effect when VB-Cable is in use.</summary>
        public bool MuteSpeakers { get; set; } = true;

        public bool   UsingVbCable            => _loopback?.IsUsingVbCable ?? false;
        public string PreviousDefaultRenderId => _loopback?.PreviousDefaultRenderId ?? "";

        public Sender(string host, int port, Identity identity)
        {
            _host = host ?? "";
            _port = port;
            _identity = identity;
        }

        /// <summary>
        /// Changes where to connect. Takes effect on the next attempt, so it can be called while
        /// the sender is still looking for the phone (e.g. when discovery finds it).
        /// </summary>
        public void SetTarget(string host, int port)
        {
            lock (_targetLock)
            {
                _host = host ?? "";
                _port = port;
            }
        }

        public float GainMultiplier
        {
            get => _gain;
            set
            {
                _gain = Math.Clamp(value, 0f, 1f);
                var lb = _loopback;
                if (lb != null) lb.GainMultiplier = _gain;
            }
        }

        public void SetSpeakersMuted(bool muted) => _loopback?.SetSpeakersEnabled(!muted);

        /// <summary>
        /// Starts capturing and begins connecting in the background.
        /// Throws if this PC's audio cannot be captured. Call from a background thread.
        /// </summary>
        public void Start()
        {
            _stopRequested = false;
            _seq = 0;

            var loopback = new WasapiLoopback
            {
                GainMultiplier      = _gain,
                MuteSpeakersOnStart = MuteSpeakers,
            };
            loopback.OnStatus += msg => OnLog?.Invoke(msg);
            loopback.OnPcm16  += SendPcm;
            try
            {
                loopback.Start();
            }
            catch
            {
                loopback.Dispose(); // restores speakers / default device if they were already changed
                throw;
            }
            _loopback = loopback;

            StartConnectThread();
            new Thread(KeepAwakeLoop) { IsBackground = true, Name = "SenderKeepAwake" }.Start();
        }

        private void StartConnectThread()
        {
            new Thread(ConnectLoop) { IsBackground = true, Name = "SenderConnect" }.Start();
        }

        private void ConnectLoop()
        {
            bool saidNoTarget = false;

            while (!_stopRequested)
            {
                string host;
                int port;
                lock (_targetLock) { host = _host; port = _port; }

                if (string.IsNullOrWhiteSpace(host))
                {
                    if (!saidNoTarget)
                    {
                        saidNoTarget = true;
                        OnState?.Invoke(LinkState.Waiting, "");
                    }
                    SleepUnlessStopped(500);
                    continue;
                }

                try
                {
                    ConnectOnce(host, port);
                    if (_stopRequested) { CleanupConnection(); return; }

                    var lb = _loopback;
                    string route = lb != null && lb.IsUsingVbCable ? ", via VB-Cable" : "";
                    OnLog?.Invoke($"Connected to {host}:{port}. {lb?.SampleRate} Hz, {lb?.Channels} ch, encrypted{route}.");
                    OnState?.Invoke(LinkState.Connected, host);
                    return; // SendPcm takes it from here, and restarts this loop if the link drops
                }
                catch (Exception ex)
                {
                    CleanupConnection();
                    if (_stopRequested) return;
                    OnLog?.Invoke($"Could not connect to {host}:{port}: {ex.Message}");
                    OnState?.Invoke(LinkState.Waiting, DescribeFailure(ex, host));
                    SleepUnlessStopped(RetryDelayMs);
                }
            }
        }

        private static string DescribeFailure(Exception ex, string host)
        {
            if (ex is WrongDeviceException)
                return $"The device at {host} is not your paired phone.";
            if (ex is NotPairedException)
                return "Your phone no longer recognises this PC. Pair them again (Connection details → Pair a different phone).";
            if (ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                return $"Found {host}, but the phone app isn't waiting for PC sound yet.";
            if (ex is TimeoutException or SocketException)
                return $"No answer from {host}. Are the phone and this PC on the same Wi‑Fi?";
            if (ex is CryptographicException or IOException)
                return $"{host} answered, but it isn't a current AudioBridge. Update the app on the phone.";
            return ex.Message;
        }

        private void SleepUnlessStopped(int ms)
        {
            for (int waited = 0; waited < ms && !_stopRequested; waited += 100)
                Thread.Sleep(100);
        }

        private void ConnectOnce(string host, int port)
        {
            var client = new TcpClient { NoDelay = true }; // every ~10 ms packet must leave immediately
            _client = client;

            var connectTask = client.ConnectAsync(host, port);
            try
            {
                if (!connectTask.Wait(ConnectTimeoutMs))
                    throw new TimeoutException($"No response from {host}:{port}.");
            }
            catch (AggregateException ae) when (ae.InnerException != null)
            {
                throw ae.InnerException;
            }

            // A phone that silently drops off Wi-Fi must not freeze the capture thread for long.
            client.SendTimeout    = 3000;
            client.ReceiveTimeout = 5000;

            var stream = client.GetStream();
            (_aesKey, _baseNonce) = Handshake.Client(stream, _identity);

            client.ReceiveTimeout = 0;
            NetUtil.EnableFastKeepAlive(client.Client);

            _stream = stream;
            // Treat connecting as "sound just now": the link is kept awake for the first minute,
            // so the very first sound after pressing the button isn't clipped either.
            Volatile.Write(ref _lastSoundTicks, Environment.TickCount64);
            _active = true;

            // The phone never sends anything after the handshake, so a read only returns when the
            // connection ends. Without this, a phone that leaves while the PC is silent would go
            // unnoticed once the keep-awake minute is over (nothing is sent, so no send can fail).
            new Thread(() => WatchForClose(client, stream)) { IsBackground = true, Name = "SenderWatch" }.Start();
        }

        private void WatchForClose(TcpClient client, NetworkStream stream)
        {
            try
            {
                var buf = new byte[16];
                while (stream.Read(buf, 0, buf.Length) > 0) { }
            }
            catch { /* closed or reset */ }
            HandleConnectionLost(client, "The phone closed the connection.");
        }

        /// <summary>Called by whichever notices first: a sending thread (send failed) or the watcher.</summary>
        private void HandleConnectionLost(TcpClient? client, string reason)
        {
            lock (_connLock)
            {
                if (client == null || !_active || !ReferenceEquals(_client, client)) return; // already handled
                CleanupConnection();
            }
            if (_stopRequested) return;

            OnLog?.Invoke(reason);
            OnState?.Invoke(LinkState.Waiting, "The connection to the phone dropped. Reconnecting…");
            StartConnectThread();
        }

        private void CleanupConnection()
        {
            _active = false;
            try { _stream?.Close(); } catch { }
            try { _client?.Close(); } catch { }
            _stream    = null;
            _client    = null;
            _aesKey    = null;
            _baseNonce = null;
        }

        /// <summary>Called on the capture thread for every chunk of captured audio.</summary>
        private void SendPcm(byte[] pcm16, int sampleRate, int channels)
        {
            _lastSampleRate = sampleRate;
            _lastChannels   = channels;
            long now = Environment.TickCount64;
            Volatile.Write(ref _lastCaptureTicks, now);

            if (IsAudible(pcm16))
                Volatile.Write(ref _lastSoundTicks, now);
            else if (now - Volatile.Read(ref _lastSoundTicks) > KeepAwakeMs)
                return; // an app is holding the sound device open but playing nothing: let the link sleep

            SendPacket(pcm16, sampleRate, channels);
        }

        /// <summary>False for digital silence (and for noise far too quiet to hear, about -70 dB).</summary>
        private static bool IsAudible(byte[] pcm16)
        {
            for (int i = 0; i + 1 < pcm16.Length; i += 2)
            {
                int sample = (short)(pcm16[i] | (pcm16[i + 1] << 8));
                if (sample > 8 || sample < -8) return true;
            }
            return false;
        }

        /// <summary>
        /// While nothing is playing, Windows usually hands the capture nothing at all. For
        /// KeepAwakeMs after the last audible sound this thread sends silence instead, so the phone
        /// keeps "playing" and the next sound starts instantly. After that the link is allowed to
        /// fall asleep (SendPcm likewise stops forwarding captured silence after that minute).
        /// </summary>
        private void KeepAwakeLoop()
        {
            const double PacketMs = 10.0;
            // Slightly faster than real time: the phone's buffer then stays full during the
            // silence (it discards the surplus), ready to absorb network jitter when sound resumes.
            const double PeriodMs = 9.9;
            const int    QuietMs  = 30; // no captured audio for this long = the PC went silent

            var clock = Stopwatch.StartNew();
            double nextMs = 0;

            while (!_stopRequested)
            {
                Thread.Sleep(5);

                long ticks = Environment.TickCount64;
                long quietFor   = ticks - Volatile.Read(ref _lastSoundTicks);
                long nothingFor = ticks - Volatile.Read(ref _lastCaptureTicks);
                double now = clock.Elapsed.TotalMilliseconds;
                // Windows delivers nothing at all (as opposed to captured silence, which SendPcm
                // forwards itself), and the last audible sound was less than a minute ago.
                bool sendSilence = _active && nothingFor >= QuietMs && quietFor <= KeepAwakeMs;
                if (!sendSilence)
                {
                    nextMs = now; // the schedule starts when silence does
                    continue;
                }
                if (now - nextMs > 200) nextMs = now; // fell far behind (PC was busy): don't burst

                while (nextMs <= now && !_stopRequested)
                {
                    int rate = _lastSampleRate, channels = _lastChannels;
                    SendPacket(new byte[(int)(rate * PacketMs / 1000) * channels * 2], rate, channels);
                    nextMs += PeriodMs;
                }
            }
        }

        private void SendPacket(byte[] pcm16, int sampleRate, int channels)
        {
            if (!_active) return;
            TcpClient? client = null;
            try
            {
                lock (_sendLock)
                {
                    client = _client;
                    var stream = _stream;
                    var key    = _aesKey;
                    var nonce  = _baseNonce;
                    if (stream == null || key == null || nonce == null) return;

                    uint seq = _seq++;
                    var pkt = new AudioPacket
                    {
                        Direction     = Direction.PcToPhone,
                        Quality       = QualityMode.Music,
                        Seq           = seq,
                        Timestamp     = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
                        SampleRate    = (ushort)sampleRate,
                        Channels      = (byte)channels,
                        BitsPerSample = 16,
                        Payload       = pcm16,
                    };

                    byte[] header24 = AudioPacket.BuildHeaderV2(pkt);
                    var (ct, tag) = AudioPacket.EncryptPayload(key, nonce, seq, pcm16, header24);

                    // Wire: [4-byte LE length][24-byte header][ciphertext][16-byte GCM tag]
                    int packetLen = 24 + ct.Length + 16;
                    byte[] wire = new byte[4 + packetLen];
                    BinaryPrimitives.WriteInt32LittleEndian(wire, packetLen);
                    Buffer.BlockCopy(header24, 0, wire, 4, 24);
                    Buffer.BlockCopy(ct, 0, wire, 28, ct.Length);
                    Buffer.BlockCopy(tag, 0, wire, 28 + ct.Length, 16);

                    stream.Write(wire, 0, wire.Length);
                }
            }
            catch (Exception ex)
            {
                HandleConnectionLost(client, $"Connection lost: {ex.Message}");
            }
        }

        public void Stop()
        {
            _stopRequested = true;
            _active = false;
            var lb = _loopback;
            _loopback = null;
            lb?.Dispose(); // stops capture, restores speaker mute / default playback device
            lock (_connLock) CleanupConnection();
        }

        public void Dispose() => Stop();
    }

    internal static class NetUtil
    {
        /// <summary>Makes TCP notice a peer that vanished (Wi-Fi off, out of range) within ~10 seconds.</summary>
        public static void EnableFastKeepAlive(Socket socket)
        {
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
            }
            catch { /* best effort */ }
        }
    }
}
