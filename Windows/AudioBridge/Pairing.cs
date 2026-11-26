using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AudioBridge
{
    // Pairing: why and how.
    //
    // On a shared network (an office) several people run AudioBridge at once. Without pairing,
    // a PC would stream to whichever phone it noticed first. So a PC and a phone are paired once,
    // with a 6-digit code the phone shows and the user types on the PC. From then on:
    //   - each side only connects to, and only accepts, the device it is paired with;
    //   - every connection proves knowledge of the pairing key, so another device cannot pose
    //     as the paired one, and the audio key cannot be derived without it.
    // Wire formats are in protocol.md.

    /// <summary>The other side knows this device's ID but has no pairing with it (any more).</summary>
    public sealed class NotPairedException : Exception
    {
        public NotPairedException(string message) : base(message) { }
    }

    /// <summary>Something answered, but it is not the device this PC is paired with.</summary>
    public sealed class WrongDeviceException : Exception
    {
        public WrongDeviceException(string message) : base(message) { }
    }

    /// <summary>Who this PC is and which phone it is paired with. Immutable snapshot.</summary>
    public sealed class Identity
    {
        public byte[]  DeviceId { get; }
        public string  Name     { get; }
        public byte[]? PeerId   { get; }
        public byte[]? PairKey  { get; }

        public bool IsPaired => PeerId is { Length: 16 } && PairKey is { Length: 32 };

        public Identity(byte[] deviceId, string name, byte[]? peerId, byte[]? pairKey)
        {
            DeviceId = deviceId;
            Name     = name;
            PeerId   = peerId;
            PairKey  = pairKey;
        }
    }

    /// <summary>The handshake that opens every audio connection (both directions).</summary>
    public static class Handshake
    {
        private const ushort Type = 0x0003;
        private const string Salt = "audiobridge-v3";

        /// <summary>This PC connects to the phone. Returns the AES key and base nonce.</summary>
        public static (byte[] key, byte[] nonce) Client(Stream s, Identity me)
        {
            if (!me.IsPaired) throw new NotPairedException("This PC isn't paired with a phone yet.");

            var (myPub, myPriv) = AudioPacket.GenerateX25519KeyPair();

            byte[] hello = new byte[50];
            BinaryPrimitives.WriteUInt16LittleEndian(hello, Type);
            myPub.CopyTo(hello, 2);
            me.DeviceId.CopyTo(hello, 34);
            s.Write(hello);

            byte[] reply = ReadExact(s, 51) ?? throw new IOException("The handshake reply was cut short.");
            if (BinaryPrimitives.ReadUInt16LittleEndian(reply) != Type)
                throw new CryptographicException("The other side runs a different version of AudioBridge.");

            byte[] peerPub = reply.AsSpan(2, 32).ToArray();
            byte[] peerId  = reply.AsSpan(34, 16).ToArray();
            if (!CryptographicOperations.FixedTimeEquals(peerId, me.PeerId))
                throw new WrongDeviceException("That device is not the phone this PC is paired with.");
            if (reply[50] != 0)
                throw new NotPairedException("The phone no longer has a pairing with this PC.");

            byte[] okm = Derive(myPriv, peerPub, me.PairKey!, clientId: me.DeviceId, serverId: peerId);
            byte[] kC = okm.AsSpan(44, 32).ToArray(), kS = okm.AsSpan(76, 32).ToArray();

            s.Write(AudioPacket.Hmac(kC, myPub, peerPub));
            byte[]? proof = ReadExact(s, 32);
            if (proof == null || !CryptographicOperations.FixedTimeEquals(proof, AudioPacket.Hmac(kS, myPub, peerPub)))
                throw new NotPairedException("The phone's pairing with this PC doesn't match.");

            return (okm.AsSpan(0, 32).ToArray(), okm.AsSpan(32, 12).ToArray());
        }

        /// <summary>The phone connects to this PC. Throws unless it is the paired phone.</summary>
        public static (byte[] key, byte[] nonce) Server(Stream s, Identity me)
        {
            byte[] hello = ReadExact(s, 50) ?? throw new IOException("The handshake was cut short.");
            if (BinaryPrimitives.ReadUInt16LittleEndian(hello) != Type)
                throw new CryptographicException("The other side runs a different version of AudioBridge.");

            byte[] peerPub = hello.AsSpan(2, 32).ToArray();
            byte[] peerId  = hello.AsSpan(34, 16).ToArray();
            bool known = me.IsPaired && CryptographicOperations.FixedTimeEquals(peerId, me.PeerId);

            var (myPub, myPriv) = AudioPacket.GenerateX25519KeyPair();
            byte[] reply = new byte[51];
            BinaryPrimitives.WriteUInt16LittleEndian(reply, Type);
            myPub.CopyTo(reply, 2);
            me.DeviceId.CopyTo(reply, 34);
            reply[50] = (byte)(known ? 0 : 1);
            s.Write(reply);

            if (!known) throw new NotPairedException("It is not the phone this PC is paired with.");

            byte[] okm = Derive(myPriv, peerPub, me.PairKey!, clientId: peerId, serverId: me.DeviceId);
            byte[] kC = okm.AsSpan(44, 32).ToArray(), kS = okm.AsSpan(76, 32).ToArray();

            byte[]? proof = ReadExact(s, 32);
            if (proof == null || !CryptographicOperations.FixedTimeEquals(proof, AudioPacket.Hmac(kC, peerPub, myPub)))
                throw new NotPairedException("Its pairing with this PC doesn't match.");
            s.Write(AudioPacket.Hmac(kS, peerPub, myPub));

            return (okm.AsSpan(0, 32).ToArray(), okm.AsSpan(32, 12).ToArray());
        }

        // 108 bytes: AES key (32) | base nonce (12) | client proof key (32) | server proof key (32)
        private static byte[] Derive(byte[] myPriv, byte[] peerPub, byte[] pairKey, byte[] clientId, byte[] serverId)
        {
            byte[] shared = AudioPacket.DeriveX25519Shared(myPriv, peerPub);
            return AudioPacket.Hkdf(AudioPacket.Concat(shared, pairKey), Salt, AudioPacket.Concat(clientId, serverId), 108);
        }

        internal static byte[]? ReadExact(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int n = s.Read(buf, offset, count - offset);
                if (n <= 0) return null;
                offset += n;
            }
            return buf;
        }
    }

    /// <summary>One-time pairing with a phone that is showing a pairing code.</summary>
    public static class Pairing
    {
        public const int Port = 12346;
        private const string Salt = "audiobridge-pair-v1";
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ABP1");

        public sealed record Result(byte[] PhoneId, string PhoneName, byte[] PairKey);

        /// <summary>
        /// Tries the code against one phone. Returns null when that phone's code is different
        /// (it simply hangs up); throws when the phone cannot be reached at all.
        /// </summary>
        public static Result? TryPair(string host, int port, string code, Identity me)
        {
            using var client = new TcpClient { NoDelay = true };
            if (!client.ConnectAsync(host, port).Wait(3000))
                throw new TimeoutException($"No answer from {host}.");
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            var s = client.GetStream();

            var (myPub, myPriv) = AudioPacket.GenerateX25519KeyPair();
            byte[] name = Encoding.UTF8.GetBytes(me.Name.Length > 40 ? me.Name.Substring(0, 40) : me.Name);
            s.Write(AudioPacket.Concat(Magic, myPub, me.DeviceId, new[] { (byte)name.Length }, name));

            byte[]? head = Handshake.ReadExact(s, 4 + 32 + 16 + 1);
            if (head == null || !head.AsSpan(0, 4).SequenceEqual(Magic))
                throw new IOException($"{host} isn't an AudioBridge phone in pairing mode.");
            byte[] phonePub = head.AsSpan(4, 32).ToArray();
            byte[] phoneId  = head.AsSpan(36, 16).ToArray();
            byte[] phoneNameBytes = Handshake.ReadExact(s, head[52]) ?? throw new IOException("The reply was cut short.");

            byte[] shared = AudioPacket.DeriveX25519Shared(myPriv, phonePub);
            byte[] okm = AudioPacket.Hkdf(
                AudioPacket.Concat(shared, Encoding.ASCII.GetBytes(code)), Salt,
                AudioPacket.Concat(me.DeviceId, phoneId), 96);
            byte[] kPc = okm.AsSpan(0, 32).ToArray(), kPhone = okm.AsSpan(32, 32).ToArray();

            s.Write(AudioPacket.Hmac(kPc, myPub, phonePub));

            byte[]? proof;
            try { proof = Handshake.ReadExact(s, 32); }
            catch (IOException) { proof = null; } // the phone hangs up on a wrong code
            if (proof == null) return null;
            if (!CryptographicOperations.FixedTimeEquals(proof, AudioPacket.Hmac(kPhone, myPub, phonePub)))
                return null;

            return new Result(phoneId, Encoding.UTF8.GetString(phoneNameBytes), okm.AsSpan(64, 32).ToArray());
        }
    }
}
