# AudioBridge protocol

Version 3 (AudioBridge 1.1). Everything is little-endian. Three things travel between a PC and
a phone, all on the local network:

| What | Transport | Port |
|---|---|---|
| Audio, after a handshake | TCP | 12345 |
| Pairing (one time) | TCP | 12346, on the phone, only while it shows a code |
| "Which direction am I in" messages and pairing beacons | UDP broadcast | 12344 |

Each app creates a random 16-byte **device ID** on first run. A PC and a phone that have been
paired share a 32-byte **pairing key**. Unpaired devices can do nothing with each other except
pair.

## 1. Pairing

The phone shows a random 6-digit code and listens on TCP 12346. The user types the code on the
PC. The PC is the client.

```
PC    -> phone   "ABP1" | pcEph (32) | pcId (16) | nameLen (1) | name (UTF-8)
phone -> PC      "ABP1" | phEph (32) | phId (16) | nameLen (1) | name (UTF-8)

shared = X25519(own ephemeral private key, other ephemeral public key)
okm    = HKDF-SHA256(ikm  = shared || code (6 ASCII digits),
                     salt = "audiobridge-pair-v1",
                     info = pcId || phId,
                     L    = 96)
kPc = okm[0..32]   kPhone = okm[32..64]   pairingKey = okm[64..96]

PC    -> phone   HMAC-SHA256(kPc,    pcEph || phEph)        (32)
phone -> PC      HMAC-SHA256(kPhone, pcEph || phEph)        (32)
```

- The phone checks the PC's HMAC. If it is wrong (wrong code) the phone closes the connection
  and stores nothing. After 5 wrong attempts it replaces the code.
- The PC checks the phone's HMAC, then both store the other's ID, name and the pairing key.
- The PC does not need to know which phone to ask: it tries the code against every phone that is
  announcing a pairing beacon, and only the phone showing that code accepts it.

A PC is paired with one phone. A phone can be paired with several PCs.

Limit: the code is mixed into the key derivation directly, not through a PAKE. Someone who
actively intercepts the pairing connection itself could test all 1,000,000 codes offline. Pair
on a network you trust; after pairing, the 256-bit pairing key is what protects everything.

## 2. Audio connection

The side that plays the sound listens on TCP 12345; the side that captures it connects. So the
phone listens for "PC sound → Phone" and the PC listens for "Phone sound → PC". C is the
connecting side, S the listening side.

```
C -> S   type 0x0003 (u16) | cEph (32) | cId (16)                          (50 bytes)
S -> C   type 0x0003 (u16) | sEph (32) | sId (16) | status (1)             (51 bytes)
             status 0 = "I am paired with cId", 1 = "I am not" (S then closes)

shared = X25519(own ephemeral private key, other ephemeral public key)
okm    = HKDF-SHA256(ikm  = shared || pairingKey,
                     salt = "audiobridge-v3",
                     info = cId || sId,
                     L    = 108)
aesKey = okm[0..32]   baseNonce = okm[32..44]   kC = okm[44..76]   kS = okm[76..108]

C -> S   HMAC-SHA256(kC, cEph || sEph)                                      (32)
S -> C   HMAC-SHA256(kS, cEph || sEph)                                      (32)
```

- C closes if `sId` is not a device it is paired with, or if status is 1.
- S closes if `cId` is unknown, or if C's HMAC is wrong (C does not hold the pairing key).
- C closes if S's HMAC is wrong.
- Only after S has verified C does the new connection replace an existing one. A connection
  attempt from any other device therefore never interrupts audio that is playing.

Because the pairing key goes into the key derivation, a device without it can neither pass the
handshake nor derive the audio key. Each connection uses fresh ephemeral keys.

Then audio packets flow from C to S, each preceded by a 4-byte length:

```
[length (u32) = 24 + N + 16] [header (24)] [ciphertext (N)] [GCM tag (16)]
```

| Offset | Size | Field | |
|---|---|---|---|
| 0 | 2 | Magic | 0xABCD |
| 2 | 1 | Version | 0x02 (the packet format did not change in protocol 3) |
| 3 | 1 | Flags | bit 0: direction (0 = PC → phone, 1 = phone → PC); bits 1-2: quality (0 = music); bits 3-4: codec (0 = PCM) |
| 4 | 4 | Seq | +1 per packet (it may continue across reconnects: every connection has new keys) |
| 8 | 8 | Timestamp | sender's clock, Unix nanoseconds |
| 16 | 2 | SampleRate | 48000 |
| 18 | 1 | Channels | 2 |
| 19 | 1 | BitsPerSample | 16 |
| 20 | 4 | PayloadLen | N, the length of the plaintext |

- Payload: interleaved 16-bit PCM, normally 10 ms (480 frames, 1920 bytes) per packet.
- AES-256-GCM. Nonce = `baseNonce` with its first 4 bytes XORed with Seq. AAD = the 24 header
  bytes. A packet that fails authentication ends the connection.
- While the PC is silent it sends packets of zeros for one minute after the last audible sound,
  so that the phone's audio path (and Bluetooth headphones) stay awake; then it sends nothing
  until there is sound again.

## 3. Staying on the same direction

So that the direction only has to be chosen on one device, each device tells the other which
direction it is in, with a UDP text message to port 12344 (broadcast, and also sent straight to
the other device's last known address):

```
AB3S:<device id, 32 hex>:<epoch>:<mode>:<tcpPort>:<mac, 32 hex>
```

- `mode`: 0 = stopped, 1 = PC sound → Phone, 2 = Phone sound → PC.
- `tcpPort`: where the sender listens for the audio connection in this mode, or 0.
- `epoch`: a counter kept per pair. Every time the user chooses a direction or presses Stop on
  a device, that device adds 1. Starting or stopping because the *other* device said so does
  not add anything.
- `mac`: the first 16 bytes of HMAC-SHA256(pairingKey, everything before the last `:`), in hex.

A device sends its message every 2 seconds while it is in a direction but not connected, and a
few times right after any change. On receiving one it:

1. ignores it unless the sender ID is a paired device and the MAC is correct;
2. if the message's epoch is higher than its own: adopts that epoch and switches to that mode;
3. if the epochs are equal but the modes differ (one side was restarted, or the phone is still
   waiting for Android's capture consent): a running direction beats "stopped", otherwise the
   lower device ID wins;
4. if the message is older than its own state: answers with its own message, so the other side
   catches up.

In the same direction, the message also tells the connecting side where to connect (the source
address of the message and `tcpPort`), which is how the devices find each other.

Old or replayed messages carry an old epoch and change nothing; messages without the pairing key
are ignored. The phone can only hear these messages while AudioBridge is open on its screen or a
direction is active on it (Android does not let an idle app listen in the background). And when
the PC asks for "Phone sound → PC", the phone still has to show Android's capture prompt, because
Android requires the user's consent for every capture.

### Pairing beacon

While the phone shows a pairing code it broadcasts, every 2 seconds:

```
AB3R:<pairing port>:<device id, 32 hex>:<phone name>
```

It is not authenticated (nothing is paired yet). The PC only uses it to learn where pairing
requests can be sent.

## History

- **v1** (2026-06): unencrypted, CRC32 per packet.
- **v2**: X25519 + AES-256-GCM, no pairing: any device could connect to any other, and discovery
  used unauthenticated `ABCD:`/`ABPC:` beacons. Handshake type 0x0001 (and an unencrypted
  fallback, type 0x0000).
- **v3** (AudioBridge 1.1): pairing, authenticated handshake (type 0x0003), authenticated
  direction messages. v1 and v2 peers are refused.
