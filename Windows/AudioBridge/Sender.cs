using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AudioBridge
{
    /// <summary>
    /// Captures PC audio via WASAPI loopback and streams encoded packets to the phone over TCP.
    /// Each packet is prefixed with a 4-byte LE length so the receiver can frame the stream.
    /// </summary>
    public sealed class Sender : IDisposable
    {
        private readonly string _host;
        private readonly int    _port;
        private WasapiLoopback? _loopback;
        private TcpClient?      _client;
        private NetworkStream?  _stream;
        private uint            _seq;
        private volatile bool   _active;
        private volatile bool   _stopRequested;

        // v2 crypto state (set after successful handshake in ConnectOnce)
        private byte[]? _aesKey;
        private byte[]? _baseNonce;

        // Set to false if the local platform cannot generate X25519 keys (some Insider Windows builds)
        private bool _encryptionEnabled = true;

        // Step 23: reconnect constants (not user-configurable per YAGNI/plan)
        private const int MaxRetries = 5;
        private const int ReconnectDelayMs = 2000;

        public event Action<string>? OnStatus;

        public Sender(string host, int port)
        {
            _host = host;
            _port = port;
        }

        /// <summary>Connects to the phone and starts WASAPI capture. Wraps connect in retry loop (Step 23).
        /// On initial failure or disconnect detected in SendPcm, auto-retries up to MaxRetries with 2s backoff.
        /// Emits "Reconnecting… (attempt X/5)" and final "Could not reconnect — press Start to try again."
        /// Loopback is started early so capture continues during reconnects (send resumes on success).
        /// </summary>
        public void Start()
        {
            _stopRequested = false;
            _seq = 0;

            OnStatus?.Invoke($"Connecting to {_host}:{_port}…");

            // Create/start loopback early (before/during connect attempts). SendPcm will gate on _active.
            // This keeps PC audio capture alive across reconnect attempts (no drop of source).
            _loopback = new WasapiLoopback();
            // Wire WasapiLoopback's OnStatus (for format diagnostics etc.) through to our OnStatus
            // so the UI (Form1) receives "Format: ..." lines emitted from StartCapture.
            _loopback.OnStatus += msg => OnStatus?.Invoke(msg);
            _loopback.OnPcm16 += SendPcm;
            _loopback.Start();

            AttemptConnectLoop(isInitial: true);
        }

        private void AttemptConnectLoop(bool isInitial)
        {
            Exception? lastEx = null;
            for (int attempt = 1; attempt <= MaxRetries; attempt++)
            {
                if (_stopRequested) return;

                try
                {
                    if (attempt > 1 || !isInitial)
                    {
                        string reconnectMsg = $"Reconnecting… (attempt {attempt}/{MaxRetries})";
                        if (lastEx != null) reconnectMsg += $" — {lastEx.Message}";
                        OnStatus?.Invoke(reconnectMsg);
                        Thread.Sleep(ReconnectDelayMs);
                        if (_stopRequested) return;
                    }

                    ConnectOnce();

                    string routeLabel = _loopback!.IsUsingVbCable ? "  |  via VB-Cable" : "";
                    string encLabel = _encryptionEnabled ? "" : "  |  UNENCRYPTED (platform limitation)";
                    OnStatus?.Invoke($"Streaming → {_host}:{_port}  |  {_loopback.SampleRate} Hz  {_loopback.Channels}ch{routeLabel}{encLabel}");
                    return; // success for this attempt; streaming will continue until SendPcm error or Stop
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    CleanupConnection();
                    if (attempt == MaxRetries)
                    {
                        // Final failure after all retries (initial or post-disconnect). Stop capture.
                        _loopback?.Stop();
                        _loopback?.Dispose();
                        _loopback = null;
                        OnStatus?.Invoke($"Could not reconnect — {ex.Message}. Press Start to try again.");
                        return; // do not throw; status handler in Form1 will clean UI state + re-enable Start
                    }
                    // else: loop will show reconnect status (with error) + sleep on next iteration
                }
            }
        }

        private void ConnectOnce()
        {
            _client = new TcpClient { NoDelay = true };  // disable Nagle — every 10 ms packet must go out immediately
            var connectTask = _client.ConnectAsync(_host, _port);
            if (!connectTask.Wait(TimeSpan.FromSeconds(8)))
                throw new TimeoutException($"No response from {_host}:{_port} within 8 s. Make sure AudioBridge is listening on the phone.");

            _stream = _client.GetStream();

            // ===== v2 Handshake (client side): send first, receive reply, derive keys =====
            // Per protocol.md + plan Step 27: raw 34B (LE type 0x0001 + 32B X25519 pub), no length prefix.
            // Must complete before _active and before any audio packets.
            PerformClientHandshake();

            _active = true;
        }

        private void PerformClientHandshake()
        {
            if (_stream == null) throw new InvalidOperationException("No stream for handshake");

            byte[]? myPub = null;
            ECDiffieHellman? myEcdh = null;

            try
            {
                (myPub, myEcdh) = AudioPacket.GenerateX25519KeyPair();
            }
            catch (Exception ex)
            {
                if (IsPlatformX25519NotSupported(ex))
                {
                    // This specific Windows build (e.g. Insider 26200) does not support the X25519 curve in its CNG provider.
                    // Fall back to plaintext mode so the connection can still be established.
                    _encryptionEnabled = false;
                    myPub = null;
                    myEcdh = null;
                }
                else
                {
                    // Do not mask the detailed diagnostic message.
                    throw new CryptographicException("X25519 keypair generation failed: " + ex.Message, ex);
                }
            }

            if (_encryptionEnabled && myPub != null && myEcdh != null)
            {
                try
                {
                    // Send: 2B LE type (0x0001) + 32B pub  (fixed, no len prefix)
                    Span<byte> hsOut = stackalloc byte[34];
                    BinaryPrimitives.WriteUInt16LittleEndian(hsOut, 0x0001);
                    myPub.CopyTo(hsOut.Slice(2));
                    _stream.Write(hsOut);

                    // Receive exactly 34B reply from server
                    byte[] hsIn = new byte[34];
                    if (!ReadExact(hsIn, 34))
                        throw new IOException("Handshake reply truncated (possible v1 server or network issue)");

                    ushort replyType = BinaryPrimitives.ReadUInt16LittleEndian(hsIn);
                    if (replyType != 0x0001)
                    {
                        if (hsIn.Length >= 3 && hsIn[0] == 0xCD && hsIn[1] == 0xAB && hsIn[2] == 0x01)
                            throw new CryptographicException("Incompatible v1 server detected during handshake — use updated AudioBridge on both sides");
                        throw new CryptographicException($"Invalid handshake reply type 0x{replyType:X4} (expected 0x0001)");
                    }

                    byte[] peerPub = new byte[32];
                    Array.Copy(hsIn, 2, peerPub, 0, 32);

                    byte[] shared = AudioPacket.DeriveX25519Shared(myEcdh, peerPub);
                    (_aesKey, _baseNonce) = AudioPacket.DeriveSessionKeys(shared);
                }
                finally
                {
                    myEcdh?.Dispose();
                }
            }
            else
            {
                // Plaintext fallback: send 0x0000 marker (no crypto)
                Span<byte> hsOut = stackalloc byte[34];
                BinaryPrimitives.WriteUInt16LittleEndian(hsOut, 0x0000);
                _stream.Write(hsOut);

                byte[] hsIn = new byte[34];
                if (!ReadExact(hsIn, 34))
                    throw new IOException("Handshake reply truncated");

                _aesKey = null;
                _baseNonce = null;
            }
        }

        private static bool IsPlatformX25519NotSupported(Exception ex)
        {
            string combined = (ex.Message + " " + (ex.InnerException?.Message ?? "")).ToLowerInvariant();
            return combined.Contains("not valid for this platform") ||
                   (combined.Contains("x25519") && combined.Contains("platform")) ||
                   (combined.Contains("curve") && combined.Contains("not valid"));
        }

        private bool ReadExact(byte[] buf, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = _stream!.Read(buf, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        private void CleanupConnection()
        {
            _active = false;
            _aesKey = null;
            _baseNonce = null;
            try { _stream?.Close(); } catch { }
            try { _client?.Close(); } catch { }
            _stream = null;
            _client = null;
        }

        private void SendPcm(byte[] pcm16, int sampleRate, int channels)
        {
            if (!_active || _stream == null) return;
            try
            {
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

                if (_encryptionEnabled && _aesKey != null && _baseNonce != null)
                {
                    // v2 encrypted path
                    byte[] header24 = AudioPacket.BuildHeaderV2(pkt);
                    var (ct, tag) = AudioPacket.EncryptPayload(_aesKey, _baseNonce, seq, pcm16, header24);

                    byte[] wirePacket = new byte[24 + ct.Length + 16];
                    Array.Copy(header24, 0, wirePacket, 0, 24);
                    Array.Copy(ct, 0, wirePacket, 24, ct.Length);
                    Array.Copy(tag, 0, wirePacket, 24 + ct.Length, 16);

                    Span<byte> lenBuf = stackalloc byte[4];
                    lenBuf[0] = (byte)( wirePacket.Length        & 0xFF);
                    lenBuf[1] = (byte)((wirePacket.Length >>  8) & 0xFF);
                    lenBuf[2] = (byte)((wirePacket.Length >> 16) & 0xFF);
                    lenBuf[3] = (byte)((wirePacket.Length >> 24) & 0xFF);

                    lock (_stream)
                    {
                        _stream.Write(lenBuf);
                        _stream.Write(wirePacket, 0, wirePacket.Length);
                    }
                }
                else
                {
                    // Plaintext fallback (platform does not support X25519)
                    byte[] clearPacket = AudioPacket.Encode(pkt); // v2 header + payload, no crypto

                    Span<byte> lenBuf = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, clearPacket.Length);

                    lock (_stream)
                    {
                        _stream.Write(lenBuf);
                        _stream.Write(clearPacket, 0, clearPacket.Length);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_active)
                {
                    _active = false;
                    OnStatus?.Invoke($"Connection lost: {ex.Message}");
                    CleanupConnection();
                    if (!_stopRequested)
                    {
                        Task.Run(() =>
                        {
                            try { AttemptConnectLoop(isInitial: false); }
                            catch { }
                        });
                    }
                }
            }
        }

        public bool AreSpeakersEnabled         => _loopback?.AreSpeakersEnabled ?? true;
        public void SetSpeakersEnabled(bool e) => _loopback?.SetSpeakersEnabled(e);

        public float GainMultiplier
        {
            get => _loopback?.GainMultiplier ?? 1f;
            set { if (_loopback != null) _loopback.GainMultiplier = value; }
        }

        public void Stop()
        {
            _stopRequested = true;
            _active = false;
            _loopback?.Stop();
            _loopback?.Dispose();
            _loopback = null;
            CleanupConnection();
        }

        public void Dispose() => Stop();
    }
}
