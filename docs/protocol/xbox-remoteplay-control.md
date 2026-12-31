# Xbox Remote Play — the session control channels

The `mid:2` SCTP data transport ([`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md)) carries several
labelled WebRTC data channels. One is the binary input channel ([`xbox-remoteplay-input.md`](xbox-remoteplay-input.md));
the others are the session's control plane: a **control channel** and a **message channel**, both carrying JSON.
This document derives them from static analysis of our own installed copy of the Remote Play client's
game-streaming module.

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
(`FUN_0xa6d50`). Besides the binary **input channel** (the input spec) the client opens a **control channel** and
a **message channel** (both JSON, below), a **QoS channel** and a **chat channel**. Media is separate (RTP, the
transport spec), not a data channel.

The JSON channels send their messages as **text** data-channel messages; the input channel sends **binary**. A
single data-channel message is capped at 16 KiB (the send path `FUN_0xb7480` rejects a larger one), behind an
outbound-queue cap of 8 MiB.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## The message model `[C]`

A message-channel message pairs a **route** and a **payload**:

- The **route** is a path-like identifier, for example `/streaming/input/toggleKeyboardMode`.
- The **payload** is JSON or empty.

Both travel inside one **compact UTF-8 JSON** message. The client builds a JSON document (`FUN_0x561d0` builds its
nodes over a standard value model: object, array, string, boolean, number, binary) and serializes it compact,
with no indentation, through a JSON serializer (`FUN_0x57350`). Outbound, the client sends `(route, payload)`
(`FUN_0x100570`); a message that expects a reply uses a request/response transaction (`FUN_0x101bd0`). Inbound, it
reads the message's fields (the route among them), looks the route up in a per-route handler table, and passes the
payload to the handler; an unhandled route is logged and dropped.

What remains `[X]` is the JSON envelope's exact field layout (how the route and payload sit within the message)
and the per-route payload shapes.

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

## The control channel `[C]`

The **control channel** is the second JSON channel. The client uses it to tell the console which input devices
are attached, as compact JSON objects (built and serialized like the message channel). Two are derived:

- Gamepad connect/disconnect (`FUN_0xa1cb0`): `{"message": "gamepadChanged", "gamepadIndex": N, "wasAdded": bool}`.
- Flight-stick connect/disconnect (`FUN_0xa2040`):
  `{"message": "flightStickChanged", "flightStickIndex": N, "vendorId": V, "productId": P, "wasAdded": bool}`.

The `message` field names the event, the index gives the controller slot, and `wasAdded` distinguishes a connect
from a disconnect. Other control-channel messages are present but not yet read.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).
