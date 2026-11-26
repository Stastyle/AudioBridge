package com.audiobridge;

import java.math.BigInteger;
import java.security.SecureRandom;

/**
 * X25519 Diffie-Hellman (RFC 7748) in plain Java.
 *
 * The platform's own X25519 (KeyPairGenerator / KeyAgreement / XECPublicKey) behaves differently
 * across Android versions and vendors, and failed on real phones: the handshake threw and the
 * connection was dropped. Plain math has no such dependency and is identical to the Windows
 * side (X25519.cs), so both ends are guaranteed to agree.
 *
 * Not constant-time (BigInteger). Acceptable here: keys are ephemeral, one handshake each.
 */
public final class X25519 {
    private static final BigInteger P = BigInteger.ONE.shiftLeft(255).subtract(BigInteger.valueOf(19));
    private static final BigInteger A24 = BigInteger.valueOf(121665);
    private static final BigInteger P_MINUS_2 = P.subtract(BigInteger.valueOf(2));
    private static final SecureRandom RANDOM = new SecureRandom();

    private X25519() {}

    public static byte[] generatePrivateKey() {
        byte[] k = new byte[32];
        RANDOM.nextBytes(k);
        return k;
    }

    public static byte[] publicKey(byte[] privateKey32) {
        byte[] base = new byte[32];
        base[0] = 9;
        return scalarMult(privateKey32, base);
    }

    /** Computes the shared secret; rejects peer keys that would produce an all-zero secret. */
    public static byte[] sharedSecret(byte[] privateKey32, byte[] peerPublicKey32) {
        byte[] secret = scalarMult(privateKey32, peerPublicKey32);
        int acc = 0;
        for (byte b : secret) acc |= b;
        if (acc == 0) throw new IllegalStateException("Invalid peer public key (all-zero shared secret)");
        return secret;
    }

    public static byte[] scalarMult(byte[] scalar32, byte[] u32) {
        if (scalar32 == null || scalar32.length != 32) throw new IllegalArgumentException("scalar must be 32 bytes");
        if (u32 == null || u32.length != 32) throw new IllegalArgumentException("u must be 32 bytes");

        byte[] k = scalar32.clone();
        k[0] &= (byte) 248;
        k[31] &= 127;
        k[31] |= 64;

        byte[] uBytes = u32.clone();
        uBytes[31] &= 127; // mask the unused top bit, per RFC 7748

        BigInteger x1 = fromLittleEndian(uBytes).mod(P);
        BigInteger x2 = BigInteger.ONE, z2 = BigInteger.ZERO;
        BigInteger x3 = x1, z3 = BigInteger.ONE;
        int swap = 0;

        for (int t = 254; t >= 0; t--) {
            int kt = ((k[t >> 3] & 0xFF) >> (t & 7)) & 1;
            swap ^= kt;
            if (swap != 0) {
                BigInteger tmp = x2; x2 = x3; x3 = tmp;
                tmp = z2; z2 = z3; z3 = tmp;
            }
            swap = kt;

            BigInteger a = x2.add(z2).mod(P);
            BigInteger aa = a.multiply(a).mod(P);
            BigInteger b = x2.subtract(z2).mod(P);
            BigInteger bb = b.multiply(b).mod(P);
            BigInteger e = aa.subtract(bb).mod(P);
            BigInteger c = x3.add(z3).mod(P);
            BigInteger d = x3.subtract(z3).mod(P);
            BigInteger da = d.multiply(a).mod(P);
            BigInteger cb = c.multiply(b).mod(P);

            BigInteger sum = da.add(cb).mod(P);
            BigInteger diff = da.subtract(cb).mod(P);
            x3 = sum.multiply(sum).mod(P);
            z3 = x1.multiply(diff.multiply(diff).mod(P)).mod(P);
            x2 = aa.multiply(bb).mod(P);
            z2 = e.multiply(aa.add(A24.multiply(e)).mod(P)).mod(P);
        }

        if (swap != 0) {
            BigInteger tmp = x2; x2 = x3; x3 = tmp;
            tmp = z2; z2 = z3; z3 = tmp;
        }

        BigInteger result = x2.multiply(z2.modPow(P_MINUS_2, P)).mod(P);
        return toLittleEndian32(result);
    }

    private static BigInteger fromLittleEndian(byte[] le) {
        byte[] be = new byte[le.length];
        for (int i = 0; i < le.length; i++) be[i] = le[le.length - 1 - i];
        return new BigInteger(1, be);
    }

    private static byte[] toLittleEndian32(BigInteger v) {
        byte[] be = v.toByteArray(); // big-endian, may carry a leading sign byte
        byte[] le = new byte[32];
        for (int i = 0; i < be.length && i < 32; i++) le[i] = be[be.length - 1 - i];
        return le;
    }
}
