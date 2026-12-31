# Xbox Remote Play — the controller input message

The payload of the session's SCTP data channel (`mid:2` in [`xbox-remoteplay-transport.md`](xbox-remoteplay-transport.md)),
for controller input. The transport doc leaves this channel's payload open; this document fills the gamepad part,
derived from static analysis of our own installed copy of the Remote Play client's game-streaming module.

Scope and the independent-implementation discipline are as in
[`xbox-remoteplay-landscape.md`](xbox-remoteplay-landscape.md). Everything below is derived from our own static
analysis; nothing comes from any third-party implementation. Nothing here is legal advice, and Ripcord makes no
claim about how any law applies to it.

**Status.** Most findings are **`[C]`** (our own static analysis), the inbound rumble report included; its
body was also observed on our own wire (`[W]`, below). The outbound messages are still the client's serializer, not yet observed
packets: a live capture confirmed only that the hook points are right, because the streaming input rides the
queued path (below), not the per-state send. Nothing here is `[V]`. Vendor internals are cited by image-relative
RVA (`FUN_<rva>`); vendor symbol names are not reproduced. `[X]` marks a value still to pin.

## The source: a per-frame gamepad snapshot `[C]`

Input originates as the public `Windows.Gaming.Input` gamepad reading. The client holds it in a flat snapshot
struct — one `byte` per button (1 = pressed), six `float` axes, and a mode selector — and the per-state serializer
(`FUN_0x133650`) turns it into the data-channel message below. Snapshot layout:

| Offset | Size | Field |
|---|---|---|
| 0x00 | byte | DPadLeft |
| 0x01 | byte | DPadRight |
| 0x02 | byte | LeftShoulder |
| 0x03 | byte | RightShoulder |
| 0x04 | byte | A |
| 0x05 | byte | B |
| 0x06 | byte | Paddle1 |
| 0x07 | byte | Paddle2 |
| 0x08 | byte | LeftThumbstick (press) |
| 0x09 | byte | RightThumbstick (press) |
| 0x0a | byte | View |
| 0x0b | byte | unused in this message `[X]` |
| 0x0c | byte | X |
| 0x0d | byte | Y |
| 0x0e | byte | DPadUp |
| 0x0f | byte | DPadDown |
| 0x10 | f32 | left stick X |
| 0x14 | f32 | left stick Y |
| 0x18 | f32 | right stick X |
| 0x1c | f32 | right stick Y |
| 0x20 | f32 | left trigger |
| 0x24 | f32 | right trigger |
| 0x28 | byte | button-map mode (1 or 2, see below) |

The **Xbox/Nexus (guide) button is never sent as input.** No snapshot byte carries it, the public `Menu` flag
(`0x1`) is never mapped, and the client has no send path for it at all: the guide button is not surfaced by the
public gamepad API, and shell interactions ride a separate system-UI control channel, not this one. A backend
should not expect a guide button on the input channel.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## The gamepad message (40 bytes) `[C]`

`FUN_0x133650` assembles a fixed 40-byte little-endian message and hands it to the WebRTC data-channel send:

| Offset | Size | Field |
|---|---|---|
| 0x00 | u16 | controller index (0-based slot) |
| 0x02 | u16 | **button bitmap A** — the raw `GamepadButtons` flags (below) |
| 0x04 | f32 | left stick X |
| 0x08 | f32 | left stick Y, sign-flipped (`^ 0x80000000`) |
| 0x0c | f32 | right stick X |
| 0x10 | f32 | right stick Y, sign-flipped |
| 0x14 | f32 | left trigger, clamped to `[0,1]` |
| 0x18 | f32 | right trigger, clamped to `[0,1]` |
| 0x1c | u32 | **button bitmap B**, mode 1 (remapped; below). Populated iff mode == 1, else 0 |
| 0x20 | u32 | **button bitmap B**, mode 2 (remapped; below). Populated iff mode == 2, else 0 |
| 0x24 | u8 | mode flag: 1 iff snapshot mode == 2 |
| 0x25 | 3 | padding `[X]` |

There is **no opcode or length prefix** in this body; any type/multiplexing tag that marks it as input on the
shared data channel is added by the layer above and is `[X]`.

The two button bitmaps are redundant encodings of the same presses. **Bitmap A** (0x02) is the `GamepadButtons`
value unchanged. **Bitmap B** (0x1c / 0x20) remaps each flag through `FUN_0x1311f0` and adds axis-active bits; the
`mode` byte (snapshot 0x28) selects which 32-bit slot receives it.

**Button → bitmap B bit** (`FUN_0x1311f0`, from the public `GamepadButtons` flags):

| Button | Flag | B bit | Button | Flag | B bit |
|---|---|---|---|---|---|
| DPadLeft | 0x0100 | 0 | A | 0x0004 | 4 |
| DPadRight | 0x0200 | 1 | B | 0x0008 | 5 |
| LeftShoulder | 0x0400 | 2 | Paddle1 | 0x4000 | 6 |
| RightShoulder | 0x0800 | 3 | Paddle2 | 0x8000 | 7 |
| LeftThumbstick | 0x1000 | 8 | View | 0x0002 | 10 |
| RightThumbstick | 0x2000 | 9 | X | 0x0010 | 12 |
| DPadUp | 0x0040 | 14 | Y | 0x0020 | 13 |
| DPadDown | 0x0080 | 15 | | | |

Bit 11 is unassigned; `Menu` has no bit (as above). The upper bits of bitmap B are **axis-active flags**, OR'd in
when an axis leaves its deadzone: left stick → bits 18-19 (`0xc0000`), right stick → bits 20-21 (`0x300000`), left
trigger > 0 → bit 16, right trigger > 0 → bit 17. The stick deadzone radius is a configured value (`[X]` its
source and default).

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## Send paths `[C]`

- **Per-state (`FUN_0x133650`)** builds and sends one message as above. In a live capture it fired once (at
  connect), not per input.
- **Queued/batched (`FUN_0x134570`)** is the streaming path: it runs at ~60 Hz and flushes an internally queued
  input to the channel. It takes no buffer argument — the data is staged in the context by an enqueue step. Whether
  the queued bytes are this same 40-byte message (batched) or a different frame, and the enqueue/batch framing,
  are **`[X]`** (to derive next).
- A mouse-button send (`FUN_0x134030`) carries pointer buttons; it and the inbound handler are decoded below.
- The same context sends further input kinds (flight stick, keyboard key, mouse motion and wheel, touch); only
  the gamepad and mouse-button messages are decoded here. The send surface is complete, and none of it is a
  guide/Nexus button.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## The mouse-button message `[C]`

`FUN_0x134030` sends pointer-button state, not motion. It takes a button index and a state (`1` = press, else
release), keeps a cumulative button byte in the context, and sends the whole current bitmap on each change. Each
index maps to a wire bit, swapping 1 and 2 into the usual left/middle/right order:

| Index | Bit | Conventional button `[X]` |
|---|---|---|
| 0 | 0 | left |
| 1 | 2 | right |
| 2 | 1 | middle |
| 3 | 3 | X1 (back) |
| 4 | 4 | X2 (forward) |

The message reuses the gamepad envelope: the same `mode` selector (1 or 2), with the stream's session id attached
in mode 2. As with the gamepad message this is the serializer's struct, not an observed packet.

*Evidence:* the `rp-input-static` row in [`../protocol-research-log.md`](../protocol-research-log.md).

## The channel framing and inbound messages `[C]`

Every message on the data channel is framed little-endian as a **`[u16 type]`** followed by a body. The inbound
dispatcher (`FUN_0x131950`) reads the type with a u16 reader (`FUN_0x12cbe0`), then parses the body by type with
u8 (`FUN_0x12cb60`), u16 and u32 (`FUN_0x12cc60`) field readers. It recognises two console-to-client types and
logs any other as unknown:

| Type | Message | Body |
|---|---|---|
| `0x10` | server-to-client metadata | 8 bytes: two u32, cached on the stream context (purpose `[X]`) |
| `0x80` | rumble report `[C]` | 11 bytes: a u8 gate (0), a u8 target device id, four u8 actuator amplitudes (a percent, `value/100`), then two u16 and a trailing u8 of pulse timing. Fields below. |

The dispatcher parses the body (`FUN_0x132990`), fans it out to registered handlers (`FUN_0x12e270`), and a
handler scales it onto the platform vibration API. The fields map onto the standard gamepad actuators, confirmed
against the public `Windows.Gaming.Input` `GamepadVibration` (`LeftMotor`, `RightMotor`, `LeftTrigger`,
`RightTrigger`) and `XINPUT_VIBRATION` layouts (`FUN_0x148250`, `FUN_0x155000`):

| Byte | Field |
|---|---|
| off0 | gate (must be 0) |
| off1 | target device id |
| off2 | low-frequency motor amplitude |
| off3 | high-frequency motor amplitude |
| off4 | left trigger amplitude |
| off5 | right trigger amplitude |
| off6:7 | u16 pulse duration |
| off8:9 | u16 pulse delay/period |
| off10 | repeat count |

Amplitudes are a percent (`0..100`, taken `value/100`); a live capture saw the four ramp with the felt rumble.
The three timing fields drive a pulse schedule on the XInput path, their units `[X]`; the `Windows.Gaming.Input`
path consumes only the amplitudes.

The gamepad message above carries no in-band type in its serializer, so either a `u16` type prefixes it on this
shared channel the way inbound messages do, or input rides a dedicated channel. Which of the two is `[X]`. The
inbound `[u16 type][body]` framing is itself `[W]`: the rumble report arrived as `0x0080` + its 11-byte body.

*Evidence:* the `rp-input-static` and `rp-input-live` rows in [`../protocol-research-log.md`](../protocol-research-log.md).
