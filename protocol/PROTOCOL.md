# NAILONG LINK Wire Protocol v1

## Transport & Ports
- **Control Channel**: TCP port `24800`, dual-stack `[::]`, encrypted with **TLS 1.3** (self-signed ECDSA P-256 server cert; SHA-256 fingerprint pinned on tablet via QR / pairing).
- **Media Channel**: UDP port `24801`, dual-stack `[::]`, encrypted per-packet with **AES-256-GCM** using an ephemeral 32-byte key + 4-byte salt negotiated inside the TLS 1.3 control channel.

## TCP Control Channel Framing
Every frame is big-endian:
```
[4 bytes uint32 payloadLen][1 byte msgType][payloadLen bytes payload]
```
Maximum allowed `payloadLen` = 16 MiB (for 2560×1600 lossless RGB PNG static crisp frames).

| MsgType | Name | Direction | Payload |
|---------|------|-----------|---------|
| `0x00` | `SERVER_CHALLENGE` | S → C | JSON `{ "protocolVersion": 1, "serverName": "...", "nonceB64": "...", "certFingerprint": "..." }` |
| `0x01` | `HELLO_AUTH` | C → S | JSON `{ "deviceId", "deviceName", "pubKeySpkiB64", "pin", "signatureB64", "nonceB64", "clientCapabilities" }` |
| `0x02` | `AUTH_RESULT` | S → C | JSON `{ "ok", "reason", "sessionId", "udpPort", "udpKeyB64", "udpSaltB64", "serverName", "activeWidth", "activeHeight", "activeFps", "codec", "preset", "audioEnabled", "crispStaticEnabled", "powerSaveEnabled", "hostScreenMode", "tabletOnlyInput", "allowVirtualKeyboard", "displays": [...] }` |
| `0x10` | `CONFIG_CHANGE` | C ↔ S | JSON `{ "width"?, "height"?, "fps"?, "preset"?, "bitrateKbps"?, "audioEnabled"?, "crispStaticEnabled"?, "powerSaveEnabled"?, "displayId"?, "hostScreenMode"?, "tabletOnlyInput"? }` |
| `0x11` | `KEYFRAME_REQ` | C → S | JSON `{ "reason" }` |
| `0x12` | `PING` | C → S | 16 bytes BE: `[int64 clientSendUs][int64 unused]` |
| `0x13` | `PONG` | S → C | 16 bytes BE: `[int64 clientSendUs][int64 serverRecvUs]` |
| `0x20` | `INPUT_EVENT` | C → S | Binary compact event (see below) |
| `0x21` | `CLIPBOARD_SYNC` | C ↔ S | UTF-8 text bytes (echo-guarded by SHA-256 hash) |
| `0x30` | `STATIC_CRISP_FRAME` | S → C | Binary: `[uint32 frameSeq][uint16 width][uint16 height][uint32 pngLen][pngBytes]` |
| `0x40` | `STATS_FEEDBACK` | C → S | JSON `{ "rxFps", "decodeMs", "lossPermille", "jitterMs", "recvBitrateKbps", "rttMs" }` |
| `0x41` | `SERVER_STATS` | S → C | JSON `{ "txFps", "bitrateKbps", "encodeMs", "captureMs", "crispCount", "encoderName", "isIdlePowerSave", "activeWidth", "activeHeight", "preset", "hostScreenMode", "tabletOnlyInput", "allowVirtualKeyboard" }` |
| `0x50` | `DISCONNECT` | C ↔ S | JSON `{ "reason" }` |

### Presets
- `"code"` — 代码文字: HEVC high bitrate (45 Mbps LAN / 18 Mbps remote) + 150ms static lossless RGB 4:4:4 PNG overlay.
- `"video"` — 影音同步: HEVC balanced (35 Mbps LAN / 16 Mbps remote) + smooth A/V sync.
- `"game"` — 游戏极速: HEVC ultra-low-latency (50 Mbps LAN / 20 Mbps remote), zero-buffer immediate render, static PNG disabled.
- `"remote"` — 远程省流: HEVC dynamic bitrate ABR (4–25 Mbps) + XOR FEC + 1-frame anti-jitter.

### Signature Verification (TOFU Pairing)
- Client signs the raw decoded `nonceB64` bytes (32 random bytes from `SERVER_CHALLENGE`) with its ECDSA P-256 private key (`SHA256withECDSA`, DER signature, Base64-encoded).
- Server verifies the signature against the submitted X.509 SPKI public key (`pubKeySpkiB64`).
- If `deviceId` is already in `trusted_devices.json` AND its stored `pubKeySpkiB64` matches → accepted immediately!
- Otherwise, `pin` MUST match the active 6-digit ephemeral pairing PIN on the PC host (5-minute TTL). If valid, server pins `(deviceId, deviceName, pubKeySpkiB64)` into `trusted_devices.json` and accepts. Otherwise rejected with `ok: false`.

### Binary `INPUT_EVENT` (`0x20`)
All integers big-endian:
- Byte `0`: `kind`
  - `1 = MOUSE_MOVE`: `[uint16 xNorm (0..65535)][uint16 yNorm (0..65535)]` (5 bytes total)
  - `2 = MOUSE_BUTTON`: `[uint8 button (1=L,2=R,3=M)][uint8 down (1/0)][uint16 xNorm][uint16 yNorm]` (7 bytes total)
  - `3 = MOUSE_WHEEL`: `[int16 deltaX][int16 deltaY][uint16 xNorm][uint16 yNorm]` (9 bytes total)
  - `4 = KEY_COMBO`: `[uint8 modifierFlags (bit0=Ctrl,bit1=Shift,bit2=Alt,bit3=Win)][uint16 vkCode][uint8 down (1=down,0=up,2=tap)]` (5 bytes total)
  - `5 = TEXT_UNICODE`: `[uint16 utf8Len][utf8Bytes]`

## UDP Media Packet Layout
Each UDP datagram is:
```
[8 bytes uint64 packetCounter (BE)][ciphertext + 16-byte AES-256-GCM tag]
```
- **AES-256-GCM Nonce (12 bytes)**: `[4 bytes sessionSalt][8 bytes packetCounter (BE)]`
- **AAD (Associated Data)**: the 8-byte `packetCounter` (prevents counter tampering).
- **Plaintext** = `[24-byte header (BE)][payloadLen bytes payload]`:
  - Byte `0`: `uint8 mediaType` (`1=Video`, `2=Audio Opus`, `3=Video FEC Parity`, `4=Keepalive/Punch`, `5=NACK`)
  - Byte `1`: `uint8 flags` (`bit0=Keyframe/IDR`, `bit1=CodecH264`, `bit2=EndOfFrame`, `bit3=FecEnabled`)
  - Bytes `2..3`: `uint16 fragIndex` (for FEC parity: shard start index in frame)
  - Bytes `4..5`: `uint16 fragCount` (total video frags in frame; for FEC parity: K data shards covered)
  - Bytes `6..7`: `uint16 groupId` (FEC parity group ID within frame)
  - Bytes `8..11`: `uint32 frameSeq`
  - Bytes `12..19`: `uint64 captureTimestampUs` (monotonic microseconds)
  - Bytes `20..23`: `uint32 payloadLen`
- **Keepalive / NAT Punch (`mediaType=4`)**: Client sends immediately after `AUTH_RESULT` (and every 2s). Payload is UTF-8 `sessionId`. Server validates decrypted packet + `sessionId` and locks onto the sender's `IPEndPoint`.
- **NACK (`mediaType=5`)**: Client sends `[uint32 frameSeq][uint16 fragIndex]` when a fragment is missing (or requests IDR via TCP `KEYFRAME_REQ`).
- **XOR FEC Parity (`mediaType=3`)**: For each group of `K` video fragments (e.g. `K=6` normal, `K=4` IDR), payload is `[uint16 shardLen0][uint16 shardLen1]...[uint16 shardLen(K-1)][XOR bytes of length maxShardLen]`, where missing shard's exact byte length can be reconstructed from the parity header length table! Wait — for simplicity and zero overhead: each parity payload starts with `[uint16 xorOfLengths][XOR bytes of zero-padded shards up to maxLen]`. Since any single missing shard's original length is `xorOfLengths XOR (XOR of all other K-1 shard lengths)`, we recover the exact original fragment bytes in 0ms!

## Pairing QR Code JSON Payload
Compact JSON encoded directly into QR code:
```json
{
  "v": 1,
  "name": "PC-NAME",
  "fp": "SHA256-HEX-CERT-FINGERPRINT",
  "pin": "123456",
  "port": 24800,
  "udp": 24801,
  "endpoints": [
    { "type": "lan", "host": "192.168.1.10" },
    { "type": "overlay", "host": "10.144.144.1" },
    { "type": "ipv6", "host": "240e:..." }
  ]
}
```
