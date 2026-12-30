# Xbox Remote Play — the session control (message) channel

The `mid:2` SCTP data transport ([`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md)) carries several
labelled WebRTC data channels. One is the binary input channel ([`xbox-remoteplay-input.md`](xbox-remoteplay-input.md));
another is the **message channel**, the session's control plane. This document derives the message channel from
static analysis of our own installed copy of the Remote Play client's game-streaming module.

Scope and the independent-implementation discipline are as in
[`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md). Everything below is derived from our own static
analysis; nothing comes from any third-party implementation. Nothing here is legal advice, and Ripcord makes no
claim about how any law applies to it.

**Status.** Findings are **`[C]`** (our own static analysis). **Nothing here is `[W]` or `[V]`:** the model and
routes are read from the client's serializer and dispatch, not yet an observed data-channel packet. Vendor
internals are cited by image-relative RVA (`FUN_<rva>`). `[X]` marks a value still to pin.

## Channel topology `[C]`

Within the one `mid:2` SCTP association the client opens several WebRTC data channels, each identified by a
string **label**. On a channel-state change the client matches the label and attaches the matching handler
(`FUN_0xa6d50`): the **input channel** gets the binary input handler (the input spec), and the **message
channel** gets the control dispatch below. Media is separate (RTP, the transport spec), not a data channel.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## The message model `[C]`

A message-channel message is a pair of strings — a **route** and a **payload**:

- The **route** is a path-like identifier, for example `/streaming/input/toggleKeyboardMode`.
- The **payload** is JSON (`application/json; charset=utf-8`) or empty.

Outbound, the client sends `(route, payload)`: `FUN_0x100570` builds a route string and hands it to the channel
send with an empty or JSON payload. A message that expects a reply uses a request/response transaction
(`FUN_0x101bd0`) instead of a bare send. Inbound, the client registers a handler per route and JSON-parses the
payload; an unhandled route is logged and dropped.

The exact on-wire serialization of the `(route, payload)` pair on the SCTP stream is **`[X]`** — a live
data-channel capture is needed, as for the input channel's queued framing.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## The route vocabulary `[C]`

Control routes live under the `/streaming/*` namespace. The groups a Remote Play receiver meets:

| Group | Example routes | Role |
|---|---|---|
| Session lifetime | `/streaming/sessionLifetimeManagement/serverInitiatedDisconnect` | console → client, ends the session |
| Client characteristics | `/streaming/characteristics/clientdevicecapabilities`, `.../dimensionschanged`, `.../orientationchanged` | client → console, describes the client |
| Input modes | `/streaming/input/toggleKeyboardMode`, `.../toggleMouseMode`, `.../queryVMKBCapabilities` | client → console; the query is request/response |
| Pointer | `/streaming/mouse/cursor`, `/streaming/mouse/clientAbsoluteMouseCapable`, `/streaming/touchcontrols` | cursor state and touch |
| Title / properties | `/streaming/properties/titleinfo`, `/streaming/title/isQuickResumeCapable`, `.../constrain` | running-title state |
| System UI | `/streaming/systemUi/messages/*` (`Show*` / `Block*`) | invokes the console shell (account picker, achievements, virtual keyboard, ...); the guide button is handled here, not on input |

The namespace is shared with Microsoft's cloud streaming service and is broader than Remote Play uses; its
social and commerce routes are cloud-gaming, out of scope here. The per-route payload shapes are **`[X]`**.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).
