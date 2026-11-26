using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace AudioBridge
{
    /// <summary>
    /// Phone → PC. Listens for the phone, decrypts its audio stream and plays it on this PC's
    /// default output device. Stays listening until stopped, so the phone can come and go.
    /// Only the paired phone is accepted. Once it has proved who it is, its new connection
    /// replaces the previous one, so a phone that vanished without saying goodbye can never
    /// block the next connection, while a stranger's connection attempt changes nothing.
    /// </summary>
    public sealed class Receiver : IDisposable
    {
        private readonly int _port;
        private readonly Identity _identity;

        private WasapiPlayback? _playback;
        private TcpListener?    _listener;
        private TcpClient?      _current;
        private readonly object _clientLock = new();
        private volatile bool   _stopRequested;

        /// <summary>Raised on a background thread. The string is a human-readable detail.</summary>
        public event Action<LinkState, string>? OnState;

        /// <summary>Technical details for the log (background thread).</summary>
        public event Action<string>? OnLog;

        public Receiver(int port, Identity identity)
        {
            _port = port;
            _identity = identity;
        }

        /// <summary>
        /// Opens the speakers and the listening port, then accepts in the background.
        /// Throws with a readable message if either cannot be opened. Call from a background thread.
        /// </summary>
        public void Start()
        {
            _stopRequested = false;

            var playback = new WasapiPlayback();
            playback.OnStatus += msg => OnLog?.Invoke(msg);
            try
            {
                playback.Start();
            }
            catch (Exception ex)
            {
                playback.Dispose();
                throw new InvalidOperationException($"Couldn't open this PC's speakers ({ex.Message}).", ex);
            }

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Any, _port);
                listener.Start();
            }
            catch (SocketException ex)
            {
                playback.Dispose();
                string why = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? $"Port {_port} is already in use. Is another AudioBridge running?"
                    : $"Couldn't listen on port {_port} ({ex.Message}).";
                throw new InvalidOperationException(why, ex);
            }

            _playback = playback;
            _listener = listener;
            OnLog?.Invoke($"Listening on port {_port}.");

            new Thread(AcceptLoop) { IsBackground = true, Name = "ReceiverAccept" }.Start();
        }

        private void AcceptLoop()
        {
            while (!_stopRequested)
            {
                TcpClient client;
                try
                {
                    client = _listener!.AcceptTcpClient();
                }
                catch
                {
                    if (_stopRequested) return;
                    Thread.Sleep(200);
                    continue;
                }

                new Thread(() => HandleClient(client)) { IsBackground = true, Name = "ReceiverClient" }.Start();
            }
        }

        private void HandleClient(TcpClient client)
        {
            string peer = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "phone";
            bool connected = false;
            string? failure = null;

            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 5000; // a stray connection must not hang the handshake
                var stream = client.GetStream();

                // Throws unless this is the paired phone. Until then nothing else is touched.
                var (key, nonce) = Handshake.Server(stream, _identity);

                client.ReceiveTimeout = 0;
                NetUtil.EnableFastKeepAlive(client.Client);

                TcpClient? previous;
                lock (_clientLock)
                {
                    previous = _current;
                    _current = client;
                }
                try { previous?.Close(); } catch { }

                connected = true;
                OnLog?.Invoke($"Phone connected from {peer}, encrypted.");
                OnState?.Invoke(LinkState.Connected, peer);

                ReceiveLoop(stream, key, nonce);
                OnLog?.Invoke("The phone closed the connection.");
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
            finally
            {
                bool wasCurrent, idle;
                lock (_clientLock)
                {
                    wasCurrent = ReferenceEquals(_current, client);
                    if (wasCurrent) _current = null;
                    idle = _current == null;
                }
                try { client.Close(); } catch { }

                if (!_stopRequested)
                {
                    if (!connected)
                    {
                        // Never got past the handshake: a stranger, or a phone that needs pairing.
                        OnLog?.Invoke($"Refused a connection from {peer}: {failure}");
                        if (idle)
                            OnState?.Invoke(LinkState.Waiting, $"A device at {peer} tried to connect and was refused. {failure}");
                    }
                    else if (wasCurrent)
                    {
                        if (failure != null) OnLog?.Invoke($"Connection from {peer} ended: {failure}");
                        OnState?.Invoke(LinkState.Waiting, "The phone disconnected. Waiting for it to come back…");
                    }
                }
            }
        }

        /// <summary>Returns normally when the phone closes the connection; throws on any error.</summary>
        private void ReceiveLoop(NetworkStream stream, byte[] key, byte[] nonce)
        {
            var lenBuf = new byte[4];
            bool warnedFormat = false;

            while (!_stopRequested)
            {
                if (!ReadExact(stream, lenBuf, 4)) return;

                int pktLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (pktLen < 24 + 16 || pktLen > 1024 * 1024)
                    throw new InvalidDataException($"Bad packet length {pktLen}.");

                var pkt = new byte[pktLen];
                if (!ReadExact(stream, pkt, pktLen)) return;

                // Packet = 24-byte header (authenticated, not encrypted) + ciphertext + 16-byte GCM tag.
                byte version = pkt[2];
                if (version != 2)
                    throw new InvalidDataException($"Unsupported packet version {version}.");

                uint seq       = BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(4));
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(pkt.AsSpan(20));
                if (payloadLen < 0 || pktLen != 24 + payloadLen + 16)
                    throw new InvalidDataException("Packet size doesn't match its header.");

                byte[] header24 = pkt.AsSpan(0, 24).ToArray();
                byte[] ct       = pkt.AsSpan(24, payloadLen).ToArray();
                byte[] tag      = pkt.AsSpan(24 + payloadLen, 16).ToArray();

                // Throws if the packet was tampered with or the keys don't match.
                byte[] pcm = AudioPacket.DecryptPayload(key, nonce, seq, ct, tag, header24);

                ushort magic   = BinaryPrimitives.ReadUInt16LittleEndian(header24);
                bool fromPhone = (header24[3] & 0x01) == (int)Direction.PhoneToPc;
                bool isPcm     = ((header24[3] >> 3) & 0x01) == (int)Codec.Pcm;
                if (magic != 0xABCD || !fromPhone) continue;

                int rate = BinaryPrimitives.ReadUInt16LittleEndian(header24.AsSpan(16));
                int ch   = header24[18];
                int bits = header24[19];
                if (!isPcm || rate != 48000 || ch != 2 || bits != 16)
                {
                    if (!warnedFormat)
                    {
                        warnedFormat = true;
                        OnLog?.Invoke($"Ignoring audio in an unsupported format ({rate} Hz, {ch} ch, {bits}-bit).");
                    }
                    continue;
                }

                _playback?.FeedPcm16(pcm);
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buf, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = stream.Read(buf, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        public void Stop()
        {
            _stopRequested = true;

            try { _listener?.Stop(); } catch { } // unblocks AcceptTcpClient
            _listener = null;

            TcpClient? client;
            lock (_clientLock)
            {
                client = _current;
                _current = null;
            }
            try { client?.Close(); } catch { }

            var pb = _playback;
            _playback = null;
            pb?.Dispose();
        }

        public void Dispose() => Stop();
    }
}
