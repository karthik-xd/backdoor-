# Wire Protocol & Cryptography Specification (v1)

## 1. Relay Transport (`/ws`)

Clients connect to `ws(s)://<relay-host>/ws` and send an unencrypted JSON registration message first:

```json
{
  "type": "register",
  "role": "pc" | "phone",
  "deviceId": "pc-uuid-or-short-id",
  "clientId": "phone-or-pc-instance-id"
}
```

Relay replies with JSON control status frames (`type`: `registered`, `peer_status`, `error`) when needed, and forwards all subsequent binary frames between the `pc` socket and connected `phone` socket(s) for that `deviceId`.

For targeted routing from `pc` to a specific `phone` (or vice versa), binary frames carry a 16-byte/string route header or relay broadcasts/unicasts within the `deviceId` room:

### Relay Binary Frame Envelope
```text
[magic: 2B = 0x42 0x44 ("BD")]
[version: 1B = 0x01]
[channel: 1B]   // 0x01 = Handshake/Pairing (plaintext JSON), 0x02 = Encrypted Control JSON, 0x03 = Encrypted Screen Frame
[senderRole: 1B] // 0x01 = PC, 0x02 = Phone
[nonce: 12B]    // 96-bit AES-GCM nonce (zeroed for channel 0x01)
[payload: NB]   // Plaintext JSON for 0x01; AES-256-GCM ciphertext||16B-tag for 0x02 & 0x03
```

Additional authenticated data (AAD) for AES-256-GCM is the first 5 header bytes (`magic || version || channel || senderRole`).

---

## 2. Pairing & Session Key Exchange (`channel = 0x01`)

1. **Pairing Mode (first time)**:
   - PC generates `deviceId`, 6-digit `pin`, `pairingSecret` (random 32B base64), and its long-term ECDSA P-256 `pcIdentityPub` (SubjectPublicKeyInfo base64).
   - Phone obtains `{ relayUrl, deviceId, pin, pcIdentityPub }` via QR scan or manual entry.
   - Phone sends `pair.request`:
     ```json
     {
       "type": "pair.request",
       "phoneId": "...",
       "phoneName": "Pixel / Galaxy",
       "pin": "123456",
       "phoneIdentityPub": "<base64 SPKI P-256>"
     }
     ```
   - PC verifies `pin`, prompts local user `Approve [y/N]`, stores `phoneIdentityPub`, and replies `pair.approved`.

2. **Session Handshake (every connection)**:
   - Phone sends `auth.hello` with `phoneId`, ephemeral ECDH P-256 `phoneEphemeralPub`, random `clientNonce`, and ECDSA signature over `("auth.hello" | deviceId | phoneId | phoneEphemeralPub | clientNonce)`.
   - PC verifies signature against paired `phoneIdentityPub`, generates ephemeral ECDH P-256 `pcEphemeralPub` + `serverNonce`, signs response with `pcIdentityPriv`, and sends `auth.challenge_ok`.
   - Both derive 32-byte AES-256-GCM session key:
     `sessionKey = HKDF-SHA256(ikm = ECDH(P256), salt = clientNonce || serverNonce, info = "backdoor-remote-v1", len = 32)`.

---

## 3. Encrypted Control Messages (`channel = 0x02`, JSON)

- `input.mouse`: `{ "t": "input.mouse", "dx": 12, "dy": -5, "x": null, "y": null, "btn": "left|right|middle|none", "act": "move|down|up|click|double|scroll", "sx": 0, "sy": -120 }`
- `input.key`: `{ "t": "input.key", "vk": 65, "ctrl": false, "alt": false, "shift": false, "win": false, "act": "press|down|up", "text": null }`
- `input.media`: `{ "t": "input.media", "cmd": "play_pause|next|prev|stop" }`
- `audio.get` / `audio.set` / `audio.state`: `{ "t": "audio.state", "volume": 65, "muted": false }`
- `power.exec`: `{ "t": "power.exec", "cmd": "lock|sleep|restart|shutdown", "confirm": true }`
- `app.list` / `app.catalog`: `{ "t": "app.catalog", "apps": [...], "macros": [...] }`
- `app.launch`: `{ "t": "app.launch", "id": "notepad" }`
- `app.macro`: `{ "t": "app.macro", "id": "alt_tab" }`
- `app.context`: `{ "t": "app.context", "process": "vlc", "title": "VLC media player", "actions": [...] }`
- `screen.config`: `{ "t": "screen.config", "enabled": true, "maxWidth": 1280, "maxFps": 30, "quality": 65 }`
- `screen.state`: `{ "t": "screen.state", "streaming": false, "reason": "desktop_hidden|paused|active", "app": "game.exe", "title": "...", "w": 1280, "h": 720 }`

---

## 4. Encrypted Screen Frame Payload (`channel = 0x03`)

Inside AES-GCM decrypted plaintext:
```text
[width: 2B uint16 big-endian]
[height: 2B uint16 big-endian]
[codec: 1B]      // 0x01 = JPEG
[timestamp: 8B uint64 big-endian ms]
[imageBytes: ...]
```
