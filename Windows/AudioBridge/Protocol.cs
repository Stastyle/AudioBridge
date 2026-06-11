using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography; // for simple CRC, but we'll implement CRC32

namespace AudioBridge
{
    public enum Direction { PcToPhone = 0, PhoneToPc = 1 }
    public enum QualityMode { Music = 0, Voice = 1 }
    public enum Codec { Pcm = 0 /* Opus = 1 reserved */ }

    public class AudioPacket
    {
        public Direction Direction { get; set; }
        public QualityMode Quality { get; set; }
        public Codec CodecType { get; set; } = Codec.Pcm;
        public uint Seq { get; set; }
        public long Timestamp { get; set; } // nanoseconds
        public ushort SampleRate { get; set; } = 48000;
        public byte Channels { get; set; } = 2;
        public byte BitsPerSample { get; set; } = 16;
        public byte[] Payload { get; set; } = Array.Empty<byte>();

        public static byte[] Encode(AudioPacket pkt)
        {
            // v2: version 0x02, no CRC32 (GCM provides integrity). See protocol.md.
            return Encode(pkt, version: 2);
        }

        public static byte[] Encode(AudioPacket pkt, byte version)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            // Magic 0xABCD
            writer.Write((ushort)0xABCD);
            writer.Write(version); // 2 for encrypted; 1 kept for reference/v1 detection paths

            byte flags = (byte)((int)pkt.Direction & 0x01);
            flags |= (byte)(((int)pkt.Quality & 0x01) << 1);
            flags |= (byte)(((int)pkt.CodecType & 0x01) << 3);
            writer.Write(flags);

            writer.Write(pkt.Seq);
            writer.Write(pkt.Timestamp);
            writer.Write(pkt.SampleRate);
            writer.Write(pkt.Channels);
            writer.Write(pkt.BitsPerSample);
            writer.Write((uint)pkt.Payload.Length);
            writer.Write(pkt.Payload);

            if (version == 1)
            {
                // CRC32 of everything before CRC (v1 only)
                var data = ms.ToArray();
                uint crc = Crc32.Compute(data);
                writer.Write(crc);
            }
            // v2: ends after payload; header(24) + payload on wire before AEAD ct+tag is handled by caller

            return ms.ToArray();
        }

        /// <summary>
        /// Returns the first 24 bytes (header) for a v2 packet. Used as AAD for AES-GCM.
        /// The PayloadLen field reflects the *plaintext* payload length.
        /// </summary>
        public static byte[] BuildHeaderV2(AudioPacket pkt)
        {
            // Build via encode then slice; avoids duplicating serialization.
            byte[] full = Encode(pkt, version: 2);
            byte[] header = new byte[24];
            Array.Copy(full, 0, header, 0, 24);
            return header;
        }

        public static AudioPacket? Decode(byte[] data)
        {
            if (data.Length < 24) return null;
            using var ms = new MemoryStream(data);
            using var reader = new BinaryReader(ms);

            ushort magic = reader.ReadUInt16();
            if (magic != 0xABCD) return null;

            byte version = reader.ReadByte();
            if (version != 1 && version != 2) return null;

            byte flags = reader.ReadByte();
            var direction = (Direction)(flags & 0x01);
            var quality = (QualityMode)((flags >> 1) & 0x01);
            var codec = (Codec)((flags >> 3) & 0x01);

            uint seq = reader.ReadUInt32();
            long ts = reader.ReadInt64();
            ushort rate = reader.ReadUInt16();
            byte ch = reader.ReadByte();
            byte bits = reader.ReadByte();
            uint payloadLen = reader.ReadUInt32();

            byte[] payload;
            if (version == 1)
            {
                if (data.Length < 24 + payloadLen + 4) return null;
                payload = reader.ReadBytes((int)payloadLen);
                uint receivedCrc = reader.ReadUInt32();

                // Verify CRC (recompute on header + payload)
                byte[] headerPlusPayload = new byte[24 + payloadLen];
                Array.Copy(data, 0, headerPlusPayload, 0, 24 + payloadLen);
                uint computedCrc = Crc32.Compute(headerPlusPayload);
                if (computedCrc != receivedCrc) return null;
            }
            else // v2: after handshake + decrypt, caller passes exactly header(24) + plaintextPayload (no CRC)
            {
                if (data.Length < 24 + payloadLen) return null;
                payload = reader.ReadBytes((int)payloadLen);
                // No CRC in v2; GCM tag + AAD already verified by caller before calling Decode on cleartext header+pt
            }

            return new AudioPacket
            {
                Direction = direction,
                Quality = quality,
                CodecType = codec,
                Seq = seq,
                Timestamp = ts,
                SampleRate = rate,
                Channels = ch,
                BitsPerSample = bits,
                Payload = payload
            };
        }

        // ===== v2 Encryption / Handshake helpers (X25519 + AES-GCM + HKDF) =====
        // Static members of AudioPacket for easy access from Sender/Receiver without new files.
        // All per protocol.md v2. Handshake raw 34B on stream (LE type + 32B pub). Client sends first.

        public static (byte[] pubKey32, ECDiffieHellman ecdh) GenerateX25519KeyPair()
        {
            Exception? lastEx = null;

            // Helper to build a robust X25519 ECCurve.
            // On some Insider / dev Windows builds (like 26200), the simple CreateFrom* methods
            // fail with "Oid.FriendlyName or Oid.Value property must be set".
            // Using CreateFromOid with an Oid that has both Value and FriendlyName set usually works.
            ECCurve CreateX25519Curve()
            {
                try
                {
                    return ECCurve.CreateFromFriendlyName("X25519");
                }
                catch
                {
                    // Explicit Oid with both properties set bypasses validation bugs in certain Windows CNG + .NET combos.
                    var oid = new Oid(value: "1.3.101.110", friendlyName: "X25519");
                    return ECCurve.CreateFromOid(oid);
                }
            }

            // Strategy 1: parameterless Create + GenerateKey (most reliable on modern Windows)
            try
            {
                var ecdh = ECDiffieHellman.Create();
                var curve = CreateX25519Curve();
                ecdh.GenerateKey(curve);
                var pubParams = ecdh.ExportParameters(false);
                byte[] pub = pubParams.Q.X ?? throw new CryptographicException("X25519 public key export returned null Q.X");
                if (pub.Length != 32)
                    throw new CryptographicException($"Unexpected X25519 pubkey length {pub.Length}");
                return (pub, ecdh);
            }
            catch (Exception ex) { lastEx = ex; }

            // Strategy 2: direct ECDiffieHellman.Create(curve) using the robust curve
            try
            {
                var curve = CreateX25519Curve();
                var ecdh = ECDiffieHellman.Create(curve);
                var pubParams = ecdh.ExportParameters(false);
                byte[] pub = pubParams.Q.X ?? throw new CryptographicException("X25519 public key export returned null Q.X");
                if (pub.Length != 32)
                    throw new CryptographicException($"Unexpected X25519 pubkey length {pub.Length}");
                return (pub, ecdh);
            }
            catch (Exception ex) { lastEx = ex; }

            // Strategy 3: fallback using raw OID via CreateFromOid (in case friendly name path has issues)
            try
            {
                var ecdh = ECDiffieHellman.Create();
                var oid = new Oid(value: "1.3.101.110", friendlyName: "X25519");
                var curve = ECCurve.CreateFromOid(oid);
                ecdh.GenerateKey(curve);
                var pubParams = ecdh.ExportParameters(false);
                byte[] pub = pubParams.Q.X ?? throw new CryptographicException("X25519 public key export returned null Q.X");
                if (pub.Length != 32)
                    throw new CryptographicException($"Unexpected X25519 pubkey length {pub.Length}");
                return (pub, ecdh);
            }
            catch (Exception ex) { lastEx = ex; }

            // All strategies failed - rich diagnostics.
            string os = Environment.OSVersion.ToString();
            string framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
            bool fips = false;
            try { fips = System.Security.Cryptography.CryptoConfig.AllowOnlyFipsAlgorithms; } catch { }
            string fipsMsg = fips ? " (FIPS mode is ENABLED - this often blocks X25519)" : "";

            throw new CryptographicException(
                $"Failed to generate X25519 keypair for v2 handshake after multiple strategies. " +
                $"OS: {os}, .NET: {framework}{fipsMsg}. " +
                "X25519 requires Windows 10 1607+ / Windows 11 with current updates. " +
                "Corporate machines often have FIPS or restricted CNG providers. " +
                "Disable FIPS if enabled (secpol.msc or registry), install all Windows updates, or try on a standard Win11 PC. " +
                $"Last inner error: {lastEx?.Message}",
                lastEx);
        }

        public static byte[] DeriveX25519Shared(ECDiffieHellman localEcdh, byte[] peerPub32)
        {
            if (peerPub32 == null || peerPub32.Length != 32)
                throw new CryptographicException("Invalid peer X25519 pubkey");
            var curve = ECCurve.CreateFromValue("1.3.101.110");
            var peerParams = new ECParameters
            {
                Curve = curve,
                Q = new ECPoint { X = peerPub32, Y = Array.Empty<byte>() }
            };
            using var peerEcdh = ECDiffieHellman.Create(peerParams);
            return localEcdh.DeriveRawSecretAgreement(peerEcdh.PublicKey);
        }

        public static (byte[] aesKey32, byte[] baseNonce12) DeriveSessionKeys(byte[] sharedSecret)
        {
            if (sharedSecret == null || sharedSecret.Length != 32)
                throw new CryptographicException("X25519 shared secret must be 32 bytes");
            byte[] salt = System.Text.Encoding.UTF8.GetBytes("audiobridge-v2");
            byte[] okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm: sharedSecret, outputLength: 44, salt: salt, info: null);
            byte[] key = new byte[32];
            byte[] nonce = new byte[12];
            Array.Copy(okm, 0, key, 0, 32);
            Array.Copy(okm, 32, nonce, 0, 12);
            return (key, nonce);
        }

        public static byte[] DeriveNonce(byte[] baseNonce12, uint seq)
        {
            if (baseNonce12 == null || baseNonce12.Length != 12)
                throw new ArgumentException("baseNonce must be 12 bytes");
            byte[] nonce = (byte[])baseNonce12.Clone();
            nonce[0] ^= (byte)(seq & 0xFF);
            nonce[1] ^= (byte)((seq >> 8) & 0xFF);
            nonce[2] ^= (byte)((seq >> 16) & 0xFF);
            nonce[3] ^= (byte)((seq >> 24) & 0xFF);
            return nonce;
        }

        public static (byte[] ct, byte[] tag) EncryptPayload(byte[] aesKey, byte[] baseNonce, uint seq, byte[] plaintext, byte[] aadHeader24)
        {
            if (plaintext == null) plaintext = Array.Empty<byte>();
            byte[] nonce = DeriveNonce(baseNonce, seq);
            byte[] ct = new byte[plaintext.Length];
            byte[] tag = new byte[16];
            using var aes = new AesGcm(aesKey, 16);
            aes.Encrypt(nonce, plaintext, ct, tag, aadHeader24);
            return (ct, tag);
        }

        public static byte[] DecryptPayload(byte[] aesKey, byte[] baseNonce, uint seq, byte[] ciphertext, byte[] tag, byte[] aadHeader24)
        {
            byte[] nonce = DeriveNonce(baseNonce, seq);
            byte[] plaintext = new byte[ciphertext?.Length ?? 0];
            using var aes = new AesGcm(aesKey, 16);
            aes.Decrypt(nonce, ciphertext ?? Array.Empty<byte>(), tag ?? Array.Empty<byte>(), plaintext, aadHeader24);
            return plaintext;
        }
    }

    public static class Crc32
    {
        private static readonly uint[] Table = new uint[256];

        static Crc32()
        {
            const uint poly = 0xEDB88320;
            for (uint i = 0; i < 256; i++)
            {
                uint crc = i;
                for (int j = 0; j < 8; j++)
                    crc = (crc >> 1) ^ (poly & (uint)-(int)(crc & 1));
                Table[i] = crc;
            }
        }

        public static uint Compute(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte b in data)
                crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return ~crc;
        }
    }
}