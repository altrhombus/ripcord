# PS5 Remote Play — PSN cloud API (the decrypted tier-1 surface)

> **Scope note.** The API shape recorded here (endpoints, methods, ordering, field names) is accurate and
> current; `Ripcord.Cloud.Halyard` is built from it. Two things it is not: (1) this tier is not a `v2`
> feature. Cloud/PSN authentication is the *account* path, orthogonal to which control plane the console
> speaks; a `v1` LAN session needs none of it. (2) The `data1/2/3` seeds do not bootstrap the *direct*
> (`v1` LAN) session's crypto: a LAN session establishes against a console with no internet. `data1`/`data2`
> are the account/no-PIN registration seed-delivery key/material, solved `[C]`; see "The no-PIN registration
> seed" below and `ps5-remoteplay-v1-spec.md` §2.0. Cloud *play* (streaming from a datacentre rather than
> your own console) would be a different protocol; we have no data on it and nothing here describes it.

Status: draft. This document records the API shape (endpoints, methods, request/response structure,
ordering), not any values.

Source: own captures of the author's own PSN account traffic from the author's own machine, via a
locally-trusted TLS-terminating debugging proxy, first written 2026-07-12/07-13. The sources are set
out in [`NOTICE`](../../NOTICE); each source is recorded in `docs/protocol-research-log.md`.

**Redaction note.** This document is the most sensitive in the set and the rules are strict. The raw
captures contain live credentials and personal data: OAuth access/refresh tokens and authorization codes,
WebAuthn/passkey challenge material, account identifiers (numeric account id, hashed account id, online
ID), date of birth, console and client device unique IDs (`duid`), console names, candidate IP addresses
(LAN and reflexive/relay), session UUIDs, and push-context UUIDs. None of these are reproduced here or
anywhere in the repo, and the raw `.saz`/pcap files are gitignored and never committed. Only endpoint
paths, method names, field *names*, and structural shape are documented. Placeholders like `<token>`,
`<accountId>`, `<duid>`, `<uuid>`, `<ip>` stand in for real values throughout.

**One value from these captures is deliberately committed, and it is not in the list above:** the vendor
desktop client's own OAuth `client_id`/`client_secret`, which ships populated in
`clients/windows/src/Ripcord.Cloud.Halyard/Data/halyard-oauth-client.json`. It authenticates an application,
not a person, and [`NOTICE`](../../NOTICE) describes it and holds the rule. Nothing else from these captures
is committed, and no *user* credential is: the signed-in account's refresh token lives encrypted in the
user's own `account.json`.

*Evidence:* `cap96`, `cap105`, `cap107`.

## Why this matters

Before the direct-console protocol (the UDP/RUDP or TCP session in the other specs) runs, the client makes
a sequence of PSN cloud calls that authenticate the user, look up account/region context, and coordinate
the remote-play session through a cloud "session manager" that notifies the console out of band. This tier
is what a cold start needs beyond a console whose address and key are already known.

## Initial sign-in: OAuth2 authorization-code flow (with passkey)

Observed on a cold sign-in from a signed-out state. The app delegates sign-in to Sony's account web
flow, obtains an authorization code, and exchanges it for tokens:

1. `GET ca.account.sony.com/api/v1/oauth/authorize?...` → `302` to the sign-in web UI on
   `my.account.sony.com`. (Interspersed POSTs to obfuscated `my.account.sony.com/...` paths are
   Akamai bot-detection sensor traffic, not part of the auth protocol.) The vendor client's query `[W]`:
   `service_entity=urn:service-entity:psn`, `response_type=code`, `client_id=<client-id>`, `redirect_uri`
   (step 4), `device_type=PC_APP`, `duid=<duid>`, `scope` (space-separated), `request_locale` (`en_US`),
   `ui=pr`, `service_logo=ps`, `layout_type=popup`, `smcid=remoteplay`, `prompt=always`, an empty
   `PlatformPrivacyWs1`, `elements_visibility=no_aclink`, and no `state`. Ripcord sends the same without
   `service_logo`, `layout_type`, `PlatformPrivacyWs1` and `elements_visibility` `[X]`.
2. **Passkey / WebAuthn sign-in** (the QR-code-on-phone method): `POST
   ca.account.sony.com/api/authn/v3/sso/passkeyChallenge` → `201` returning a WebAuthn
   `credential_options` blob (`challenge` bytes, `rpId: my.account.sony.com`,
   `userVerification: required`, ~120 s timeout) plus an `authentication_ticket`. The QR code is
   cross-device (hybrid) WebAuthn - the phone holds the passkey and signs the challenge. The
   assertion is verified via `POST web.np.playstation.com/api/accountManagement/v3/users/passkey`
   and `POST ca.account.sony.com/api/authn/v3/sso`. This is standard FIDO2/WebAuthn; nothing
   Sony-specific to reimplement beyond driving the endpoints.
3. `POST ca.account.sony.com/api/v1/oauth/authorizeCheck` → `204`, then
   `GET ca.account.sony.com/api/v1/oauth/authorize?...` → `302` carrying the authorization code.
4. **Redirect catch**: `GET https://remoteplay.dl.playstation.net/remoteplay/redirect?code=<code>&cid=<uuid>`
   - the app's OAuth `redirect_uri` is that `remoteplay/redirect` URL, and this is how the native app
   receives the code from the web flow.
5. **Code exchange** (same token endpoint the refresh grant uses):

   ```
   POST https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/token
   grant_type=authorization_code&code=<code>&redirect_uri=https://remoteplay.dl.playstation.net/remoteplay/redirect&device_type=PC_APP&duid=<clientDuid>
   ```

   → the initial `{ access_token, refresh_token, ... }`. The client passes its own device unique id
   (`duid`) and `device_type=PC_APP`. Thereafter the app uses the refresh-token grant below.

(There is a *separate* set of `ca.account.sony.com/api/authz/v3/oauth/token` calls during this flow -
those are the account web app's own internal tokens, not the Remote Play client's. The client's
token is the `auth.api.sonyentertainmentnetwork.com/2.0/oauth/token` one.)

A **consent / data-reporting** step also runs here (the app prompts for a data-sharing level):
`GET privacytemplate.api.playstation.com/.../data_profiling_onboarding` and
`GET privacysettings.api.playstation.com/v2/users/me/settings?...` fetch the template and current
settings. No obvious cloud *write* of the chosen level ("limited") was observed - it appears to be
applied client-side as a telemetry flag (governing the `sbahn:pc.telemetry.publish` scope). Not
protocol-relevant to remote play.

*Evidence:* `session6-new-sign-in-with-remoteplay`.

## Auth: OAuth2 refresh-token grant (subsequent runs)

```
POST https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/token
Authorization: Basic <app client_id:client_secret, base64>   ← the app's own fixed credential, not the user's
Content-Type: application/x-www-form-urlencoded

grant_type=refresh_token&refresh_token=<token>&scope=<space-separated scopes>
```

Response: `200 OK`, JSON `{ access_token, token_type: "bearer", refresh_token, expires_in, scope }`.
`expires_in` was ~3600 s (one hour). The returned `refresh_token` is long-lived and is what the app
persists between runs; the sign-in "SSO" the user experiences is really "the app still holds a valid
refresh token."

The scopes requested enumerate the cloud services the client uses, and map onto the other calls below:

- `psn:clientapp`
- `referenceDataService:countryConfig.read`
- `pushNotification:webSocket.desktop.connect` — the push channel (see below)
- `sessionManager:remotePlaySession.system.update` — the remote-play session manager (see below)
- `sbahn:pc.telemetry.publish` — a telemetry sink

Every subsequent call carries `Authorization: Bearer <access_token>`.

**The app's Basic client credential is bundled, and its value is not reproduced in this document.** It is
a fixed credential that authenticates the application, not a user. PSN offers no third-party registration,
so there is no credential of our own to obtain; the bundled one came from our own capture of our own
traffic, and a build can omit or override it. [`NOTICE`](../../NOTICE), "Application OAuth credential",
holds the rule.

## Account/identity and profile lookups

Run once per sign-in, in this order, before any console connection:

| Purpose | Endpoint | Notes |
|---|---|---|
| Account info | `GET vl.api.np.km.playstation.net/vl/api/v1/s2s/users/me/info` | Returns account id, a hashed account id, **region**, language, online ID, and age/parental-control fields. Responded `201`. **This is an identity/account-context endpoint, not a key-management one** - see the correction note below. |
| Profile base URL | `GET asm.np.community.playstation.net/asm/v1/apps/me/baseUrls/userProfile` | Service-discovery: answers `{"url": "https://<fqdn>/userProfile"}` `[W]`. That `url`, `/userProfile` included, is `<profileBaseUrl>` below. |
| User profile | `GET <profileBaseUrl>/v1/users/<onlineId>/profile?fields=avatarUrl,personalDetail,plus&avatarUrlScheme=secure` | Avatar, PS-Plus status, display details. |
| Avatar image | `GET image.api.playstation.com/profile/images/...` | The avatar PNG. |

**Ripcord's own profile call** (2026-12-28) [W]: `GET <profileBaseUrl>/v1/users/<onlineId>/profile?fields=avatarUrl&avatarUrlScheme=secure`
with the sign-in's bearer token answers `{"avatarUrl": "<https address>"}`. The address was on
`static-resource.np.community.playstation.net`, not the host in the row above, and the image is fetched with no
`Authorization` header (`200`, `image/png`). `avatarUrlScheme=secure` is the vendor client's own parameter.

*Evidence:* `cap124`, `run-2026-12-28b`.

**The host containing `.km.` is not a key-management service.** It is an account-info endpoint
(`users/me/info`) returning identity/region/age data. No registration key is in its response, and none is
fetched from the cloud: the key originates at first-time pairing, in the console's `/sess/rgst` response
(registkey + companion), and is held client-side afterwards (`ps5-remoteplay-v1-spec.md` §2.0). On the
account route the cloud delivers only the encrypted seed that decrypts that response (see "The no-PIN
registration seed" below).

## Console list — cloud discovery of the account's consoles

The list of PS5s on the account. It is a cloud-discovery mechanism, distinct from LAN mDNS/SRCH
(`ps5-local-discovery.md`):

```
GET https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/clients?platform=PS5&includeFields=device&limit=5&offset=0
→ { "clients": [ {
      "device": { "name": "<console name>", "language": "en-US",
                  "wakeupEnabledPowerModes": ["networkStandby","mainOnStandby"],
                  "enabledFeatures": ["remotePlay"], "updatedDateTime": "..." },
      "duid": "<consoleDuid>", "platform": "PS5",
      "deviceProperties": [], "version": "7", "updatedDateTime": "..." }, ... ] }
```

`limit=5` is the vendor client's `[W]`. Ripcord sends `limit=10` `[X]`; nothing in our captures says the value
matters.

**Asked for PS5s only, even for a PS4 (checked 2026-12-17).** Across our captures the vendor client asks this
list with `platform=PS5` and nothing else, and that includes its session with a PS4: it
asked for PS5s, then woke the PS4 through the PS4-only `remoteConsole/wakeUp?platform=PS4`. So the client does
not learn of a PS4 from this list; it knows it from its own pairing. Whether `platform=PS4` would answer is `[X]`
and unasked: no capture sends it.

Per-console fields worth noting:
- `name` — the console's display name (same value the LAN `SRCH` response returns as `host-name`,
  see `ps5-local-discovery.md`).
- `duid` — the console's device unique id, used to target it in the connect command and signaling
  below. **Not** reproduced (it's a stable hardware identifier).
- `wakeupEnabledPowerModes` — which standby modes allow remote wake-up (e.g.
  `["networkStandby","mainOnStandby"]`, or `[]` if remote wake is disabled).
- `enabledFeatures` — includes `"remotePlay"` when the console is set up for it.

**What this response does *not* carry:** there is no presence, online or signed-in field. Both flags above
are *configuration* (what the console is set up to permit), and neither says whether it has a live session
with the account service right now. A console signed out of PSN appears here exactly as a healthy one does,
and the connect command is then accepted and never delivered; see the wake section below. So this endpoint
answers "which consoles may I remote-play, and may I wake them", and not "can I reach them".

*Evidence:* `cap124`.

## Client self-update check

```
GET https://remoteplay.dl.playstation.net/remoteplay/module/win/rp-version-win.json
→ { checksum, uri (installer .exe), version }
```

A plain version manifest the vendor client compares against its own build to offer updates. Also seen:
repeated `HEAD /remoteplay/redirect` requests throughout. Ripcord does not fetch the manifest.

## Push channel address

```
GET https://mobile-pushcl.np.communication.playstation.net/np/serveraddr?version=2.1&fields=keepAliveStatus&keepAliveStatusType=3
→ { fqdn: "<hostname>-pushcl.np.communication.playstation.net",
    keepAliveStatus: { clientKeepAliveInterval: 10000, clientKeepAliveTimeout: 40000,
                       serverKeepAliveTimeout: 30000, serverPresenceTimeout: 30000 },
    retryIntervalMin, retryIntervalMax }
```

Returns the specific push-front-end hostname the client should connect to, plus keepalive timing
(client pings ~every 10 s; ~30-40 s timeouts). The client then opens a persistent WebSocket to that host
on `/np/pushNotification` (the `pushNotification:webSocket.desktop.connect` scope). It carries the session's
events to the client, the console's signaling included (see "The push channel, STUN and `customData1`").

## The remote-play session manager (the core of "connect")

This is the cloud coordination point for a remote-play session. Base:
`https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions`.

### Create / join — `POST remotePlaySessions` → `201 Created`

Request body (structure):

```json
{ "remotePlaySessions": [ { "members": [ {
    "accountId": "me", "deviceUniqueId": "me", "platform": "me",
    "pushContexts": [ { "pushContextId": "<uuid>" } ]
} ] } ] }
```

The client adds **itself** (`"me"` placeholders resolve server-side from the bearer token) and
supplies a `pushContextId` tying this session to its push connection. The push WebSocket is connected first:
the vendor client opens it before this call `[W]`, and a session created before the upgrade answers `404` to
every `sessionMessage` POST `[X]` (`failure-signatures.md`). Response body:

```json
{ "remotePlaySessions": [ {
    "sessionId": "<uuid>",
    "members": [ { "accountId": "<accountId>", "platform": "REMOTE_PLAY",
                   "deviceUniqueId": "<clientDeviceId>" } ]
} ] }
```

The `POST` body does not name the console. The session is account-scoped, and the client is added as a
member. The console is targeted separately, by its `duid`, in the *wake command* and the *signaling
messages* documented below, both of which reference this session's `sessionId`. The console's connection
details (its candidates) are not published in the session readback; they arrive in the console's own
`OFFER`, a `sessionMessage` delivered over the push channel (see "Candidate exchange" below).

*Evidence:* `cap66`.

### Read — `GET remotePlaySessions` (and `?view=v1.0`) → `200 OK`

Returns the current session object(s) for the account: `sessionId`, `createdTimestamp`, and the
`members` array (accountId, onlineId, platform, deviceUniqueId, joinTimestamp). Without the
`X-PSN-SESSION-MANAGER-SESSION-IDS` header the call is a `400`, so PSN offers no way to list an account's
sessions (2026-09-03).

### Leave / disconnect — `DELETE remotePlaySessions/<sessionId>/members/me` → `204 No Content`

Removing yourself from the session is the disconnect. The request is bare: no body, no query parameters.
A session the client never left does not block a new one: PSN expires it (2026-09-03).

## The "put console to sleep on disconnect" choice is NOT a cloud call

A disconnect that puts the console into rest mode makes no cloud call for it: the only disconnect-related
request is the bare `DELETE .../members/me` above. The instruction is a frame on the direct control channel
(`ps5-local-discovery.md`, "LAN wake").

## Waking / triggering the console — `cloudAssistedNavigation/.../commands`

After creating the session, the client sends a command that reaches the selected console (targeted
by `duid`) and tells it to start a remote-play session:

```
POST https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/commands
{ "commandDetail": {
    "platform": "PS5", "duid": "<consoleDuid>", "commandType": "remotePlay",
    "parameters": { "initialParams": "<json string>" },
    "messageDestination": "SQS" },
  ... }
→ 202,  { "commandId": "<uuid>" }
```

`messageDestination: "SQS"` indicates the command is delivered to the console via an Amazon SQS
queue (PSN's server-side message fan-out to the console). The nested `initialParams` (a JSON string)
carries the fields that seed the *direct* session:

- `accountId`, `roomId` (0), `sessionId` (the `remotePlaySessions` id), `clientType` (`"Windows"`).
  `accountId` is a JSON *number*, not a string `[C]`: a bare 19-digit integer in our own captures, and
  the only field in this body whose *type* differs from the obvious serialization. Only these six fields
  appear (`accountId`, `roomId`, `sessionId`, `clientType`, `data1`, `data2`); `data3`, `supportCmd` and
  `protocolVer` are not in this call in the v1 (no-PIN pairing) captures. They are present in a `v2`
  session command; see "The v2 `remotePlay` command and `customData1`" below. This is a v1/v2 control-plane
  delta, not a contradiction.
- Every cloud REST call carries **`User-Agent: RpNetHttpUtilImpl`** `[C]`.
- `supportCmd` (`"120000"`) and `protocolVer` (`"1.0"`) — in the v2 command only. They are the same
  values the v2 path sends as `RP-SupportCmd` and `RP-Version` in the direct console handshake
  (`ps5-v2-control-plane.md`). `"130000"` appears only in the PS4 wake body (below, `[X]`).
- `data1`, `data2` and, in the v2 command, `data3` — base64 values, 16 bytes each. High-entropy; these read
  as nonces/seed material handed to the console. Values not reproduced (real crypto material); noted
  structurally.

  > **Not the direct-session seed.** The direct/LAN key agreement uses none of this. `data1`/`data2` are
  > the account/no-PIN registration seed-delivery key/material `[C]` (2026-08-31, "The no-PIN registration
  > seed" below). (`data3` is not in this command; the v2 section below gives its reading there.)

*Evidence:* `cap96`.

### The no-PIN registration seed — `data1`/`data2` + `customData1` `[C]`

The account ("web") registration route delivers its transport seed through the cloud, encrypted with the
field cipher (`ControlField` in `engine/ripcord-proto/src/halyard/control.rs`). Verified end-to-end against
the vendor client's own `session+0x10` (2026-08-31):

1. The client generates two ephemeral 16-byte values and sends them in the `commands` call as `data1`
   (the field-cipher key) and `data2` (the field-cipher material). These are per-connect and
   client-chosen: high-entropy, distinct every time.
2. The console generates the 16-byte registration seed, field-encrypts it with
   `key = data1, material = data2, counter = 0`, i.e.
   `IV = HMAC-SHA256(contextKey, data2 ‖ be64(0))[:16]`, AES-128-CFB, and returns the ciphertext as
   `customData1` (a double-base64 value: base64 of a base64 string) on the `rps:customData1:updated`
   push channel. `contextKey` is the bundle's PS5 `contextKey`, the same 16 bytes as its
   `contextKeys.selectorOne` (the engine's `build.rs` asserts the two are equal), so this document uses the
   one name.
3. The client base64-decodes `customData1` twice → the ciphertext, decrypts it with the same key, material
   and counter → the registration seed (`account_seed::recover_custom_data1` in
   `engine/ripcord-proto/src/halyard/account_seed.rs`).
3b. **Live-confirmed from a console 2026-09-03 `[V]`.** Two details: the ciphertext is 17 bytes for the
   16-byte seed in every captured and live value (take the first 16), and the client must leave its session
   when done (the vendor's final push frame is a `members:deleted` for itself).

4. That seed is the no-PIN analog of the PIN route's client nonce: `key' = seed XOR
   registrationTable[ requestContext[0x18d] & 0x1f ]` is the transport key that decrypts the `/sess/rgst`
   response (registkey + companion) — see `ps5-remoteplay-v1-spec.md` §2.0.

In the 5.5 control DLL the seed comes out of the field decrypt `FUN_101f8c20`, with the delivery key and
material at `conn+0xe38` and `conn+0xe28` (`cap105`, `cap107`, 2026-08-31). The DLL's managed host binds its
three registration entries by ordinal: the PIN entry takes the PIN, the account entry only the OAuth access
token, the LAN entry nothing (2026-08-24).

The seed is received, not derived, so it appears in no plaintext channel and matches no local KDF.

### The v2 `remotePlay` command and `customData1` — delivers the registration SEED (not the stream key) `[C]`

The `v2` `remotePlay` command carries three ephemerals and, unlike the v1 pairing command, `supportCmd`
and `protocolVer`. The console returns the registration seed in `customData1` (the same v1
account-seed-delivery value), which the client recovers with the v1 field cipher. This is not the stream
`handshakeKey` `X` (that is client-random; see the correction below). Captured end to end over three `v2`
sessions (2026-10-21/22; live values not reproduced here), cross-checked across the `remotePlay` POST, the
`remotePlaySessions` readback, the value passed to the native handshake-key setter (`FUN_11a160`), and Ghidra
decompilation:

1. The client mints three ephemeral 16-byte values and sends them in the `remotePlay` `commands` call as
   `data1`, `data2`, `data3` — plus `supportCmd` (`"120000"`) and `protocolVer` (`"1.0"`). `data1`/`data2` are
   the field-cipher key/material (from OpenSSL's random generator, `FUN_1d1da0`); what `data3` is, is open
   `[X]`: a third client ephemeral, read as a companion key and confirmed by no capture. Field order:
   `accountId, roomId, sessionId, clientType, data1, data2, supportCmd, protocolVer, data3` `[C]`.
2. The console joins as the `PROSPERO` member and sets `customData1` (double-base64 over a 17-byte
   ciphertext), readable from `GET remotePlaySessions` as well as the push channel.
3. The client recovers the 16-byte seed with the v1 field cipher (byte-exact confirmed, three sessions):
   `seed = AES-128-CFB-decrypt(key = data1, IV = HMAC-SHA256(contextKey, data2 ‖ be64(0))[:16], ct[:16])`
   (the same recovery as in the section above).
   The vendor's own decrypt (`FUN_1f5a70`, OpenSSL CFB128) produces the same bytes. The seed feeds registration/auth
   (`RP-Auth`), as in v1.

> **Correction (2026-10-22): the stream `handshakeKey` `X` is not in `customData1`.** Static RE of the
> vendor's launchSpec builder (`FUN_9ee50`) settled it: `X` is 16 client-random bytes (a no-input RNG
> callback, falling back to OpenSSL's random generator) base64-encoded into the launchSpec `handshakeKey`
> field and sent to the console, the unchanged v1 handshakeKey mechanism. It is not derived from
> `customData1`, the seed, or `data1/2/3`. The console
> holds `X` only because it received it in the launchSpec (and then signs its stream pubkey with it).
> `customData1 → seed` and `launchSpec.handshakeKey = random X` are two independent things.

**Ripcord does not send this form.** Its connect command is the two-ephemeral one above, for pairing and for
play; `HalyardCloudClient.SendRemotePlayCommandV2Async` builds the v2 form and nothing but its test calls it.

The `commands` call is what makes a *sleeping* console wake and connect (subject to
`wakeupEnabledPowerModes` from the console-list call) `[V]` — but it is not reliable, and one cause of
failure is known.

> **One cause, observed: a console signed out of the account service never receives the command `[V]`**
> (2026-09-24). Nothing a client can see says so: the console answers LAN `SRCH`, the console list still
> reports `enabledFeatures: [remotePlay]` and its `wakeupEnabledPowerModes`, and every `commands` POST is
> accepted with a `commandId`. It never wakes and never joins until someone signs in on it. The command is
> delivered to a console's own PSN session; the cloud's 202 means the command was queued, not that anything
> will read it. Reachable on the LAN and unreachable through the account points here.
>
> **A console left holding a session nobody is in** refuses every later cloud session with the same symptom
> until it is restarted: leaving `members/me` does not evict the console, and deleting the session is
> refused (405).
>
> **Not the PS4 wake endpoint.** `POST <profileBaseUrl>/v1/users/<onlineId>/remoteConsole/wakeUp?platform=PS4`
> exists and is a separate, dedicated wake call, reached after a `GET asm/v1/apps/me/baseUrls/userProfile`
> lookup (its answer is `<profileBaseUrl>`, which ends `/userProfile`). It is **PS4-only**: the format string in the vendor
> control library hard-codes `platform=PS4`, and no PS5 capture of ours contains the call. For PS5 the
> `commands` POST above is the wake. Recorded so the endpoint is not mistaken for a missing PS5 step.
>
> **Used for a PS4 since 2026-12-17**, from our own capture of the vendor client adding a PS4 found by
> search: the session is created as for a PS5, then this call replaces `commands`, with the body
> `{"dataTypeSuffix":"remotePlay","data":{"roomId": 0,"sessionId":…,"clientType": "Windows","data1":…,"data2":…}}`
> (the spaces as captured) and a `204` back. A later capture of the vendor client also carries `supportCmd`
> (`"130000"`) and `protocolVer` (`"10.0"`); Ripcord sends both `[X]`. It names no console; the PS4 joins about 18 s later as member
> `PS4`, and every message's `to` names it `PS4` with the id it joined with. The OFFER/RESULT/ACCEPT exchange that
> follows is step for step the PS5's. An account plays remotely only the PS4 activated as its primary (the
> vendor's public setup guidance; the owner's two-PS4 check agreed, 2026-12-22, no capture), so the unnamed
> wake has one console to reach, and a connect meant for a second PS4 wakes the primary instead. **Three wakes
> in 45 s, starting 20 s after the primary PS4 was asked to rest** (Ripcord's own run, 2026-12-28, from its
> trace, no capture): two were accepted and no console joined in 30 s, and one was refused, `404` with
> `{"error":{"code":2108419,"message":"Failed to send wake-up packet (device not bound)"}}`. What the code
> means, and why the same wake is accepted one time and refused the next, is `[X]`. Whether the push channel's
> join names a PS4 `PS4` is `[X]` (no capture holds that frame).

*Evidence:* `rp_aeskey`, `rp_cdd`.

### A console ignores a connect shortly after a session (observed 2026-12-17) `[X]`

Timing every connect command against the console's `members:created` (`PROSPERO`), in our own captures of the
vendor client and in Ripcord's own runs. The vendor client's commands were all joined, within about 1.5 s when the
console was awake and about 15 s from rest mode, and it never sent one twice for a connect; its quickest reconnect
in our captures came about 39 s after it left the last session. Ripcord's commands were ignored every time they
came 2 to 24 s after a session the console had joined (a stream or an account pairing), and joined every time at
38 s or more; a retry 4 s after an *ignored* command joined at once. So for somewhere between 24 and 38 s after a
session ends, the console does not answer a new connect command, though the command is accepted (`202`). The
push tier's `serverPresenceTimeout` of 30 s fits the window but is unconfirmed as its cause. **A counterexample
the same day:** a command 15 s after a stream ended was joined in 0.3 s, so the window is not unconditional;
what decides it is open. A pairing and the stream that follows it should therefore share one session: on
this route every session registers on its own association before `/sess/init`, which is what the captured
client does.

Separately, after about a dozen account-route attempts in quick succession the console stopped joining and
later refused TCP 9295 while still reporting awake; it recovered on its own after a few minutes `[X]`. A
console paired seconds after a cloud wake answered `TERMINATE, error=0` and never joined, where one left about
45 s joined (2026-09-03, four data points, correlation only) `[X]`.

## Candidate exchange / signaling — `remotePlaySessions/<id>/sessionMessage`

This is the ICE-style candidate negotiation, carried in cleartext over HTTPS (not raw STUN). The client
`POST`s signaling messages addressed to the console (`to: [{accountId, deviceUniqueId: <consoleDuid>,
platform: "PS5"}]`) on a named channel:

```
POST https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions/<sessionId>/sessionMessage
{ "channel": "remote_play:1",
  "payload": "ver=1.0, type=text, body=<json>",
  "to": [ { "accountId": "<accountId>", "deviceUniqueId": "<consoleDuid>", "platform": "PS5" } ] }
→ 202 Accepted
```

The `payload` `body` JSON carries an `action` and, for the offer, a `connRequest`:

```json
{ "action": "OFFER", "reqId": 1, "error": 0,
  "connRequest": {
    "sid": 1, "peerSid": 0, "skey": "<base64>", "natType": 2,
    "candidate": [
      { "type": "STATIC", "addr": "<reflexive/relay ip>", "mappedAddr": "0.0.0.0", "port": <p>, "mappedPort": 0 },
      { "type": "LOCAL",  "addr": "<client LAN ip>",      "mappedAddr": "0.0.0.0", "port": <p>, "mappedPort": 0 } ],
    "defaultRouteMacAddr": "", "localPeerAddr": { "accountId": "<accountId>", "platform": "REMOTE_PLAY" },
    "localHashedId": "<base64>" } }
```

Key points:
- The client advertises **both** a `LOCAL` candidate (its LAN address) and a `STATIC` candidate (its
  public address, on the same port).
- `natType` (`2` in the vendor client's OFFER and `0` in its ACCEPT `[W]`, and Ripcord sends the same; what
  the values mean is `[X]`), `skey` (a session key field: 16 zero bytes in the client's
  OFFER and not filled in later, Ripcord's ACCEPT carries zeros too; the console's own OFFER carries a
  populated one), `localHashedId` round out the connection request. The console's `skey` is the same across
  two sessions of one pairing and differs per client device, on a PS4 and after a re-registration `[X]`
  (`cap71`, `cap72`, `cap73`, `cap76`, 2026-08-20); it is not the companion (`RP-Key`) or a simple transform
  of it.
- The exchange is a short state machine, the same from each side: `OFFER (reqId 1)` → the peer's
  `RESULT (1)` → `ACCEPT (reqId 2)` → the peer's `RESULT (2)`, then the direct session takes over.
  The client's OFFER was observed retried while the console wakes/joins. A second connection in the same
  session repeats the pair with the client's reqIds 3 and 4 (`AccountRendezvous.swift`, `negotiateMedia`). A
  `RESULT` carries the reqId of the message it acknowledges. There is no `ANSWER`: the console's candidates
  arrive in its own `OFFER`, over the push/WebSocket side (see "The push channel, STUN and `customData1`").
- **The console offers first.** In the vendor client's connect the console's `OFFER` reached the push channel
  before the client's first `sessionMessage` POST `[W]`. Ripcord waits for the console's `OFFER` before posting
  its own, for account pairing and internet play alike: a client `OFFER` posted first is answered `TERMINATE`
  `[X]` (`failure-signatures.md`). The lab-only `HalyardWanRendezvous` posts its `OFFER` first and repeats it
  until the console's arrives.

  **Client-side detail, re-read 2026-08-07** (every HTTP request in the exchange is client→server):
  - In the requests this re-read covered, the client sends `OFFER` and `RESULT` only. The client does also
    answer the console's OFFER with an `ACCEPT` of its own: `HalyardCloudClient.SendAcceptAsync` builds one,
    shaped on a captured client's. Whether that capture is this one or a later one is `[X]` until checked
    against the capture. None of the console's messages appear in HTTP; the push channel carries its whole
    side.
  - A `RESULT` carries an empty `connRequest` (`{}`). It is a bare acknowledgement, not a candidate
    carrier.
  - Two `OFFER` field values that look like placeholders are real and were verified rather than assumed:
    `skey` is 16 zero bytes at this stage, and `mappedAddr` is the literal string `"0.0.0.0"` on both
    candidates. `defaultRouteMacAddr` is sent as an empty string rather than omitted.
  - An `ACCEPT`'s candidate is the selected pair, with the roles reversed from an `OFFER`'s: the sender puts
    the peer's endpoint in `addr`/`port` and its own in `mappedAddr`/`mappedPort`.

*Evidence:* `cap66`, `cap124`.

## Full observed ordering (one connect cycle)

0. *(First run only)* OAuth2 **authorization-code** flow with passkey/WebAuthn → initial tokens (see
   "Initial sign-in"). Subsequent runs skip straight to step 1.
1. `POST oauth/token` (refresh-token grant) → bearer token.
2. `GET km .../users/me/info` (account/region context).
3. `GET asm .../baseUrls/userProfile` + `GET .../profile` + avatar image (profile hydration).
4. `GET remoteplay.dl .../rp-version-win.json` (self-update check).
5. `GET cloudAssistedNavigation/v2/users/me/clients?platform=PS5` (console list — the picker).
6. `GET .../np/serveraddr` (push host) → open persistent push (WebSocket) connection.
7. `POST remotePlaySessions` (create/join, with pushContextId) → session created.
8. `POST cloudAssistedNavigation/v2/users/me/commands` (`commandType: remotePlay`, targets console
   by `duid`, carries `sessionId` + seed material, and in the v2 command `supportCmd`/`protocolVer`) →
   wakes/triggers the console via SQS.
9. Signaling: the console's `OFFER` (its candidates) arrives over the push channel first; the client then
   `POST`s its own `OFFER` (LAN+reflexive candidates, retried) and its `ACCEPT` to
   `remotePlaySessions/<id>/sessionMessage`, each message acknowledged by the peer's `RESULT`.
10. *(direct-console UDP/TCP session happens here — see the other specs; not visible to a TLS proxy)*
11. `DELETE remotePlaySessions/<id>/members/me` (disconnect).

Steps 1-4 also run when the app merely starts up and shows account info; steps 5-11 are specific to
listing and connecting to a console.

## What this changes for the plan

- Sign-in drives Sony's account web flow (the QR code is cross-device FIDO2) and catches the code at the
  `remoteplay/redirect` redirect_uri. There is no OAuth client credential of our own to register, so the
  app's is bundled; see [`NOTICE`](../../NOTICE), "Application OAuth credential".
- The `commands` seed material and the `sessionMessage` `skey` play no part in the direct-session key
  agreement. `data1`/`data2` deliver the no-PIN registration seed; what `skey` is remains `[X]`.

## The push channel, STUN and `customData1`

- **The push WebSocket [C]** (decoded 2026-08-07 from our own captures, one PS5 and one PS4). The endpoint is
  `GET /np/pushNotification` (Upgrade → `101`) on the `<n>-pushcl.np.communication.playstation.net`
  front-end, distinct from the `/np/serveraddr` lookup. The vendor client's connection bypasses the system
  HTTP proxy. `auth.np.ac.playstation.net` is certificate-pinned (the client's post-handshake certificate
  check, `FUN_101b6eca`), and a push channel whose auth fails closes with app code `4101`.

  **Frame structure [C].** Push frames are session-manager event notifications: `{version, method: 3001,
  dataType: "psn:sessionManager:sys:rps:<event>", to: {...}, body: {data: {...}}}`. Most are presence/
  membership (`members:created/deleted`, `remotePlaySession:created`) and are ignored. The signaling rides in
  `dataType` **`...rps:sessionMessage:created`**, where `body.data.sessionMessage.payload` is the string
  `"ver=1.0, type=text, body=<JSON>"` and the JSON is the same `connRequest` shape the client POSTs outbound.

  **The exchange is symmetric [C].** There is no `ANSWER`: each side sends its own `OFFER` carrying its
  own candidates, then `RESULT`/`ACCEPT` acknowledgements. The client POSTs its OFFER to `sessionMessage`; the
  console's OFFER arrives over the push channel, tagged `from.platform: "PROSPERO"` (PS5) or a PS4 tag
  (our own posts echo back tagged `REMOTE_PLAY` and must be filtered out). Observed order per console:
  `OFFER (reqId 1)` → `RESULT (1)` → `ACCEPT (reqId 2)` → `RESULT (2)`.

  **The console's candidates [C].** PS5 offered `STATIC` + `LOCAL` on port 9303; PS4 offered
  `STUN` + `STATIC` + `LOCAL` (STUN on an ephemeral port, STATIC/LOCAL on 9303). Unlike our own OFFER, the
  console's `connRequest` carries a populated `skey` (16 bytes) and `localHashedId` (20 bytes) rather
  than the zero placeholders; see the send-side note below.

  Parsed by `HalyardSignalingMessage.TryParse` (`Ripcord.Cloud.Halyard`), validated against the captured
  frames by `LiveSignalingVectorTests`.

- **STUN.** Ripcord gathers its reflexive endpoint from ordinary public STUN servers (RFC 5389;
  `engine/ripcord-proto/src/net/stun.rs`), on the socket that will carry the leg, because a NAT binding is
  only valid for the port it was made from. Its OFFER carries, in order, the reflexive endpoint as `STUN`,
  the reflexive address with the local port as `STATIC` when the NAT changed the port, and `LOCAL`
  (`ours` in `engine/ripcord-proto/src/net/candidates.rs`).

  > **The vendor's own STUN is authenticated, and we do not use it. [C]** The STUN exchange in our own
  > capture (on 3478/3479) is *classic* STUN (RFC 3489, no magic cookie, all-zero transaction id) and carries a `USERNAME` +
  > `MESSAGE-INTEGRITY` (HMAC-SHA1) on the request, with the response returning the reflexive address in the
  > legacy `0x8020` XOR-MAPPED-ADDRESS plus `SOURCE`/`CHANGED-ADDRESS`. So the vendor's STUN endpoints are part
  > of its authenticated relay tier, needing a credential we have not derived. **Ripcord does not need them for
  > reflexive gathering**: a NAT binding's public address is a property of the NAT, not the observer, so any
  > public STUN server answers.

- **Send-side gap [X].** `HalyardCloudClient.SendOfferAsync` sends `skey` as 16 zero bytes, and sends
  `localHashedId` only when the caller supplies one (a fresh random 20 bytes per connection,
  `HalyardLocalHashedId`); the console populates both (16 B / 20 B). Whether the console *requires* a
  non-zero `skey` from the client is untested by varying it. What the vendor's `localHashedId` is a digest
  **over** remains underived (20 bytes, SHA-1-shaped); do not send a plausible-looking derived value.

- **`customData1` `[C]`.** Each console pushes a `...rps:customData1:updated` carrying a **double-base64**
  value. During a first-time no-PIN pair it is the registration seed; see "The no-PIN registration seed"
  above and `ps5-remoteplay-v1-spec.md` §2.0.

*Evidence:* `cap64`, `cap66`, `cap67`.
