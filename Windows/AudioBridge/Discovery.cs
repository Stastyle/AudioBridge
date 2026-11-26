using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AudioBridge
{
    // How the PC and the phone find each other and stay in step, so nobody types IP addresses
    // and a direction only has to be chosen on one of the two. Everything here is small UDP
    // text messages on port 12344, broadcast to the local network.
    //
    //   State message    "AB3S:<device id>:<epoch>:<mode>:<tcpPort>:<mac>"
    //       "This is the direction I am in." Sent every 2 s while a direction is chosen but the
    //       two are not connected yet, and a few times right after any change (including Stop).
    //       mode: 0 = stopped, 1 = PC sound → Phone, 2 = Phone sound → PC.
    //       epoch: counts the user's choices; the higher epoch is the more recent choice and the
    //       other side follows it. tcpPort: where the sender listens for the audio connection.
    //       mac: HMAC with the pairing key, so only the paired device can change this one's
    //       direction; everyone else's messages (and forgeries) are ignored.
    //
    //   Pairing beacon   "AB3R:<pairingPort>:<device id>:<phone name>"
    //       A phone is showing a pairing code. Not authenticated: nothing is paired yet.

    public static class Discovery
    {
        public const int    BeaconPort    = 12344;
        public const string StatePrefix   = "AB3S:";
        public const string PairingPrefix = "AB3R:";

        /// <summary>This PC's IPv4 addresses, most likely LAN address first.</summary>
        public static List<string> LocalAddresses()
        {
            var withGateway = new List<string>();
            var others = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    var props = nic.GetIPProperties();
                    bool hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.")) continue; // no DHCP lease, not reachable
                        (hasGateway ? withGateway : others).Add(ip);
                    }
                }
            }
            catch { /* best effort */ }
            withGateway.AddRange(others);
            return withGateway;
        }
    }

    /// <summary>"This is the direction I am in", signed with the pairing key.</summary>
    public sealed class StateMessage
    {
        public const int Stopped = 0, PcToPhone = 1, PhoneToPc = 2;

        public string SenderId { get; private set; } = "";
        public long   Epoch    { get; private set; }
        public int    Mode     { get; private set; }
        public int    Port     { get; private set; }

        private string _body = "";
        private string _mac  = "";

        public static string Build(string senderIdHex, long epoch, int mode, int port, byte[] pairKey)
        {
            string body = $"{Discovery.StatePrefix}{senderIdHex}:{epoch}:{mode}:{port}";
            return body + ":" + Mac(pairKey, body);
        }

        public static StateMessage? Parse(string text)
        {
            string[] p = text.Split(':');
            if (p.Length != 6 || p[1].Length != 32 || p[5].Length != 32) return null;
            if (!long.TryParse(p[2], out long epoch) || epoch < 0) return null;
            if (!int.TryParse(p[3], out int mode) || mode < 0 || mode > 2) return null;
            if (!int.TryParse(p[4], out int port) || port < 0 || port > 65535) return null;
            return new StateMessage
            {
                SenderId = p[1].ToLowerInvariant(),
                Epoch    = epoch,
                Mode     = mode,
                Port     = port,
                _body    = text.Substring(0, text.LastIndexOf(':')),
                _mac     = p[5].ToLowerInvariant(),
            };
        }

        /// <summary>True only if the sender holds the pairing key.</summary>
        public bool IsAuthentic(byte[] pairKey) =>
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(pairKey, _body)), Encoding.ASCII.GetBytes(_mac));

        private static string Mac(byte[] key, string body) =>
            Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body)), 0, 16).ToLowerInvariant();
    }

    /// <summary>Listens on the discovery port for state messages and pairing beacons.</summary>
    public sealed class BeaconListener : IDisposable
    {
        private UdpClient? _udp;
        private volatile bool _running;

        /// <summary>(ip, message). Not verified yet: the receiver checks IsAuthentic. Background thread.</summary>
        public event Action<string, StateMessage>? StateReceived;

        /// <summary>(ip, pairingPort, deviceId, name). A phone is showing a pairing code.</summary>
        public event Action<string, int, string, string>? PairingFound;

        /// <summary>Returns false if the discovery port could not be opened (discovery is then simply unavailable).</summary>
        public bool Start()
        {
            if (_running) return true;
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.ExclusiveAddressUse = false;
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, Discovery.BeaconPort));
                _udp = udp;
            }
            catch
            {
                return false;
            }

            _running = true;
            new Thread(ReceiveLoop) { IsBackground = true, Name = "BeaconListener" }.Start();
            return true;
        }

        private void ReceiveLoop()
        {
            var udp = _udp;
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (_running && udp != null)
            {
                try
                {
                    byte[] data = udp.Receive(ref remote);
                    if (data.Length > 512) continue;
                    string text = Encoding.UTF8.GetString(data).Trim('\0', ' ', '\r', '\n', '\t');
                    string ip = remote.Address.ToString();

                    if (text.StartsWith(Discovery.StatePrefix))
                    {
                        var msg = StateMessage.Parse(text);
                        if (msg != null) StateReceived?.Invoke(ip, msg);
                    }
                    else if (text.StartsWith(Discovery.PairingPrefix))
                    {
                        string[] parts = text.Split(':', 4);
                        if (parts.Length < 4) continue;
                        if (!int.TryParse(parts[1], out int port) || port < 1 || port > 65535) continue;
                        string id = parts[2].Trim().ToLowerInvariant();
                        if (id.Length != 32) continue;

                        string name = parts[3].Trim();
                        if (name.Length > 40) name = name.Substring(0, 40);
                        PairingFound?.Invoke(ip, port, id, name);
                    }
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (!_running) return; }
                catch { /* ignore malformed packets */ }
            }
        }

        public void Stop()
        {
            _running = false;
            try { _udp?.Close(); } catch { }
            _udp = null;
        }

        public void Dispose() => Stop();
    }

    /// <summary>Sends this PC's state message: repeatedly while waiting, in a short burst after a change.</summary>
    public sealed class Announcer : IDisposable
    {
        private readonly object _lock = new();
        private byte[]? _payload;
        private string  _unicastHost = "";
        private bool    _continuous;
        private int     _burstLeft;
        private volatile bool _running;

        public void Start()
        {
            if (_running) return;
            _running = true;
            new Thread(Loop) { IsBackground = true, Name = "Announcer" }.Start();
        }

        /// <summary>
        /// What to announce (null: nothing). <paramref name="continuous"/>: keep repeating every
        /// 2 s. <paramref name="unicastHost"/>: also sent straight to this address, for networks
        /// that block broadcasts.
        /// </summary>
        public void Set(string? text, bool continuous, string unicastHost)
        {
            lock (_lock)
            {
                _payload     = text == null ? null : Encoding.UTF8.GetBytes(text);
                _continuous  = continuous;
                _unicastHost = unicastHost ?? "";
            }
        }

        /// <summary>Send the current message a few times right away (a change the other side should hear now).</summary>
        public void Burst(int times = 5)
        {
            lock (_lock) _burstLeft = Math.Max(_burstLeft, times);
        }

        /// <summary>Sends once, immediately, on the calling thread (used while the app is closing).</summary>
        public void SendNow()
        {
            byte[]? payload;
            string host;
            lock (_lock) { payload = _payload; host = _unicastHost; }
            if (payload != null) Send(payload, host);
        }

        private void Loop()
        {
            int ticksSinceSend = 0;
            while (_running)
            {
                Thread.Sleep(500);
                ticksSinceSend++;

                byte[]? payload;
                string host;
                bool send;
                lock (_lock)
                {
                    payload = _payload;
                    host = _unicastHost;
                    send = _burstLeft > 0 || (_continuous && ticksSinceSend >= 4);
                    if (_burstLeft > 0) _burstLeft--;
                }
                if (payload == null || !send) continue;

                ticksSinceSend = 0;
                Send(payload, host);
            }
        }

        // A plain 255.255.255.255 broadcast leaves through only one network adapter, which on a PC
        // with VPN / virtual adapters is often the wrong one. So send once per adapter, to that
        // adapter's own subnet broadcast address as well.
        private static void Send(byte[] payload, string unicastHost)
        {
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        try
                        {
                            using var udp = new UdpClient(new IPEndPoint(ua.Address, 0));
                            udp.EnableBroadcast = true;

                            byte[] ip   = ua.Address.GetAddressBytes();
                            byte[] mask = ua.IPv4Mask?.GetAddressBytes() ?? new byte[] { 255, 255, 255, 0 };
                            byte[] bc   = new byte[4];
                            for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);

                            udp.Send(payload, payload.Length, new IPEndPoint(new IPAddress(bc), Discovery.BeaconPort));
                            udp.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, Discovery.BeaconPort));
                        }
                        catch { /* this adapter can't broadcast; try the next */ }
                    }
                }

                if (IPAddress.TryParse(unicastHost, out var direct))
                {
                    using var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Send(payload, payload.Length, new IPEndPoint(direct, Discovery.BeaconPort));
                }
            }
            catch { /* best effort */ }
        }

        public void Stop() => _running = false;

        public void Dispose() => Stop();
    }
}
