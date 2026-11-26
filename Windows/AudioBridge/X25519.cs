using System;
using System.Numerics;
using System.Security.Cryptography;

namespace AudioBridge
{
    /// <summary>
    /// X25519 Diffie-Hellman (RFC 7748), implemented in managed code.
    ///
    /// .NET on Windows has no X25519 support (ECDiffieHellman rejects the curve), which used to
    /// force the PC into an unencrypted fallback. This removes the platform dependency.
    ///
    /// It is not constant-time (BigInteger), which is acceptable here: keys are ephemeral and
    /// used for exactly one handshake per connection.
    /// </summary>
    public static class X25519
    {
        private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        private static readonly BigInteger A24 = 121665;
        private static readonly byte[] BasePoint = CreateBasePoint();

        private static byte[] CreateBasePoint()
        {
            var b = new byte[32];
            b[0] = 9;
            return b;
        }

        public static byte[] GeneratePrivateKey() => RandomNumberGenerator.GetBytes(32);

        public static byte[] GetPublicKey(byte[] privateKey32) => ScalarMult(privateKey32, BasePoint);

        /// <summary>Computes the shared secret. Throws if the peer key is a low-order point.</summary>
        public static byte[] SharedSecret(byte[] privateKey32, byte[] peerPublicKey32)
        {
            byte[] secret = ScalarMult(privateKey32, peerPublicKey32);
            int acc = 0;
            foreach (byte b in secret) acc |= b;
            if (acc == 0)
                throw new CryptographicException("Invalid peer public key (all-zero shared secret)");
            return secret;
        }

        public static byte[] ScalarMult(byte[] scalar32, byte[] u32)
        {
            if (scalar32 == null || scalar32.Length != 32) throw new ArgumentException("scalar must be 32 bytes");
            if (u32 == null || u32.Length != 32) throw new ArgumentException("u must be 32 bytes");

            byte[] k = (byte[])scalar32.Clone();
            k[0] &= 248;
            k[31] &= 127;
            k[31] |= 64;

            byte[] uBytes = (byte[])u32.Clone();
            uBytes[31] &= 127; // mask the unused top bit, per RFC 7748

            BigInteger x1 = Mod(new BigInteger(uBytes, isUnsigned: true, isBigEndian: false));
            BigInteger x2 = BigInteger.One, z2 = BigInteger.Zero;
            BigInteger x3 = x1, z3 = BigInteger.One;
            int swap = 0;

            for (int t = 254; t >= 0; t--)
            {
                int kt = (k[t >> 3] >> (t & 7)) & 1;
                swap ^= kt;
                if (swap != 0)
                {
                    (x2, x3) = (x3, x2);
                    (z2, z3) = (z3, z2);
                }
                swap = kt;

                BigInteger a = Mod(x2 + z2);
                BigInteger aa = Mod(a * a);
                BigInteger b = Mod(x2 - z2);
                BigInteger bb = Mod(b * b);
                BigInteger e = Mod(aa - bb);
                BigInteger c = Mod(x3 + z3);
                BigInteger d = Mod(x3 - z3);
                BigInteger da = Mod(d * a);
                BigInteger cb = Mod(c * b);

                BigInteger sum = Mod(da + cb);
                BigInteger diff = Mod(da - cb);
                x3 = Mod(sum * sum);
                z3 = Mod(x1 * Mod(diff * diff));
                x2 = Mod(aa * bb);
                z2 = Mod(e * Mod(aa + A24 * e));
            }

            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }

            BigInteger result = Mod(x2 * BigInteger.ModPow(z2, P - 2, P));

            byte[] output = new byte[32];
            if (!result.TryWriteBytes(output, out _, isUnsigned: true, isBigEndian: false))
                throw new CryptographicException("X25519 result did not fit in 32 bytes");
            return output;
        }

        private static BigInteger Mod(BigInteger v)
        {
            BigInteger r = v % P;
            return r.Sign < 0 ? r + P : r;
        }
    }
}
