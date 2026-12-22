using System.Buffers.Binary;
using Ripcord.Core.Input;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Input;

/// <summary>
/// Serializes neutral <see cref="ControllerStateFrame"/> snapshots into up-direction controller-input
/// packets and seals them through the crypto seam. Two packet kinds (spec §6.3), both sharing a 12-byte
/// header <c>[type][seq u16 BE][0][keystreamOffset u32][gmac u32]</c> followed by an AES-CTR-encrypted payload:
///
/// <list type="bullet">
///   <item><description><b>Input state</b> (type 6): an analog snapshot every 15 ms: sticks, and (when
///   present) motion/orientation. Fixed 0x1c-byte payload.</description></item>
///   <item><description><b>Input events</b> (type 1): button/trigger transitions as a list of short events,
///   sent at once on a transition and repeated every 200 ms while unchanged. Recent events stay in later
///   history packets, since the channel is unreliable.</description></item>
/// </list>
///
/// <para>
/// Field positions, encodings and button codes follow spec §6.3 and are capture-derived. Values the capture
/// could not settle are marked unconfirmed; leave them marked.
/// </para>
///
/// All up-direction packets draw their keystream offset from one shared counter inside the crypto seam
/// (<see cref="IHalyardSessionCrypto.SealInputPacket"/>).
/// </summary>
public sealed class HalyardInputPacketWriter(IHalyardSessionCrypto crypto)
{
    private const byte TypeInputEvents = 0x01;
    private const byte TypeInputState = 0x06;

    /// <summary>
    /// Header before the payload: [type][seq u16 BE][0][keystreamOffset u32][gmac u32]. The keystream offset is
    /// a u32 at offset 4 and the payload begins at offset 12 (capture-verified). This is the v1 header, the
    /// only one this writer builds.
    /// </summary>
    private const int HeaderLength = 0xc;

    /// <summary>The input-state payload is a fixed 0x1c bytes.</summary>
    private const int StatePayloadLength = 0x1c;

    /// <summary>Lead byte of every state payload; 0xa0 in every captured state packet.</summary>
    private const byte StateLeadByte = 0xa0;

    /// <summary>
    /// Observed value of the state payload's final byte (0xca in 98% of captured packets; 0x00 in the rest).
    /// Its meaning is unknown. Do not change it without a capture that says otherwise.
    /// </summary>
    private const byte StateTailByte = 0xca;

    /// <summary>
    /// Resting value of the motion fields: the gyro axes of a stationary pad. Also sent for the accelerometer
    /// axes when no motion data is available.
    /// </summary>
    private const ushort SensorRest = 0x7fff;

    /// <summary>State packets go out every 15 ms, changed or not, as the vendor client sends them.</summary>
    private const long StateIntervalTicks = 15 * TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// An unchanged history packet is repeated every 200 ms, as the vendor client does; a transition sends a
    /// new one at once.
    /// </summary>
    private const long HistoryRepeatTicks = 200 * TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// History keeps the newest events that fit in this many payload bytes, the longest history payload
    /// observed; the oldest events drop. Re-sends are idempotent: events carry absolute state.
    /// </summary>
    private const int HistoryPayloadLimit = 100;

    private readonly IHalyardSessionCrypto _crypto = crypto;

    private ushort _stateSeq;
    private ushort _historySeq;

    // Previous frame, to diff button/trigger transitions.
    private bool _havePrev;
    private ControllerButtons _prevButtons;
    private byte _prevLeftTrigger;
    private byte _prevRightTrigger;
    private long _lastStateTicks;
    private long _lastHistoryTicks;

    // Recent history events, newest first, as on the wire: each new event is prepended.
    private readonly List<byte[]> _history = [];

    /// <summary>
    /// Builds the input packets for a controller frame: a state packet on the first frame and then once per
    /// state interval, and a history packet when any button/trigger transitioned or the repeat period elapsed.
    /// Returns 0–2 sealed packets.
    /// </summary>
    public IReadOnlyList<byte[]> BuildPackets(in ControllerStateFrame frame)
    {
        var packets = new List<byte[]>(2);

        // The neutral frame has stick-up = +1; the wire has stick-up negative, so the Y axes are inverted
        // here (capture-confirmed). X is unchanged.
        short leftX = ToAxis(frame.LeftStickX);
        short leftY = ToAxis(-frame.LeftStickY);
        short rightX = ToAxis(frame.RightStickX);
        short rightY = ToAxis(-frame.RightStickY);
        byte leftTrigger = ToU8(frame.LeftTrigger);
        byte rightTrigger = ToU8(frame.RightTrigger);

        // One history event per button/trigger transition since the previous frame.
        bool transitioned = false;
        if (_havePrev)
        {
            ControllerButtons changed = _prevButtons ^ frame.Buttons;
            foreach ((ControllerButtons flag, byte code, bool stateInCode) in ButtonMap)
            {
                if ((changed & flag) == 0)
                {
                    continue;
                }

                bool pressed = (frame.Buttons & flag) != 0;
                PushHistory(BuildButtonEvent(code, stateInCode, pressed));
                transitioned = true;
            }

            if (leftTrigger != _prevLeftTrigger)
            {
                PushHistory(BuildAnalogEvent(L2Code, leftTrigger));
                transitioned = true;
            }

            if (rightTrigger != _prevRightTrigger)
            {
                PushHistory(BuildAnalogEvent(R2Code, rightTrigger));
                transitioned = true;
            }
        }

        if (transitioned
            || (_history.Count > 0 && frame.TimestampTicks - _lastHistoryTicks >= HistoryRepeatTicks))
        {
            packets.Add(BuildHistoryPacket());
            _lastHistoryTicks = frame.TimestampTicks;
        }

        if (!_havePrev || frame.TimestampTicks - _lastStateTicks >= StateIntervalTicks)
        {
            packets.Add(BuildStatePacket(frame, leftX, leftY, rightX, rightY));
            _lastStateTicks = frame.TimestampTicks;
        }

        _prevButtons = frame.Buttons;
        _prevLeftTrigger = leftTrigger;
        _prevRightTrigger = rightTrigger;
        _havePrev = true;
        return packets;
    }

    /// <summary>
    /// The 0x1c-byte state payload (spec §6.3): <c>[0x00]</c> lead, <c>[0x01..0x0c]</c> six u16 LE motion
    /// fields (three gyro then three accelerometer), <c>[0x0d..0x10]</c> packed orientation,
    /// <c>[0x11..0x18]</c> four s16 BE stick axes, <c>[0x19]</c>/<c>[0x1a]</c> zero, <c>[0x1b]</c> tail.
    /// </summary>
    private byte[] BuildStatePacket(in ControllerStateFrame frame, short leftX, short leftY, short rightX, short rightY)
    {
        byte[] packet = new byte[HeaderLength + StatePayloadLength];
        packet[0] = TypeInputState;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), _stateSeq++);
        // packet[3] = 0; keystreamOffset@4 + gmac@8 written by the crypto seal.

        Span<byte> p = packet.AsSpan(HeaderLength);
        p[0x0] = StateLeadByte;
        WriteSensor(p[0x1..], frame.Gyro?.X);
        WriteSensor(p[0x3..], frame.Gyro?.Y);
        WriteSensor(p[0x5..], frame.Gyro?.Z);
        WriteSensor(p[0x7..], frame.Accel?.X);
        WriteSensor(p[0x9..], frame.Accel?.Y);
        WriteSensor(p[0xb..], frame.Accel?.Z);
        BinaryPrimitives.WriteUInt32LittleEndian(p[0xd..], RestingOrientation);
        BinaryPrimitives.WriteInt16BigEndian(p[0x11..], leftX);
        BinaryPrimitives.WriteInt16BigEndian(p[0x13..], leftY);
        BinaryPrimitives.WriteInt16BigEndian(p[0x15..], rightX);
        BinaryPrimitives.WriteInt16BigEndian(p[0x17..], rightY);
        // [0x19] and [0x1a] stay zero, as in every captured packet.
        p[0x1b] = StateTailByte;

        _crypto.SealInputPacket(packet, HeaderLength);
        return packet;
    }

    private byte[] BuildHistoryPacket()
    {
        int payloadLength = 0;
        int kept = 0;
        foreach (byte[] e in _history) // newest-first
        {
            if (payloadLength + e.Length > HistoryPayloadLimit)
            {
                break;
            }

            payloadLength += e.Length;
            kept++;
        }

        _history.RemoveRange(kept, _history.Count - kept);

        byte[] packet = new byte[HeaderLength + payloadLength];
        packet[0] = TypeInputEvents;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), _historySeq++);

        int offset = HeaderLength;
        foreach (byte[] e in _history) // newest-first
        {
            e.CopyTo(packet.AsSpan(offset));
            offset += e.Length;
        }

        _crypto.SealInputPacket(packet, HeaderLength);
        return packet;
    }

    private void PushHistory(byte[] evt) => _history.Insert(0, evt);

    // ---- history event encoders (spec §6.3, capture-observed forms) ----

    private const byte L2Code = 0x86;
    private const byte R2Code = 0x87;

    /// <summary>Codes at or below this use the 3-byte form; above it, the 2-byte form.</summary>
    private const byte LastThreeByteCode = 0x8b;

    /// <summary>Added to a 2-byte-form code to signal "pressed" (observed as the pair 0x8e ↔ 0xae).</summary>
    private const byte PressedCodeBias = 0x20;

    private static byte[] BuildButtonEvent(byte code, bool stateInCode, bool pressed)
    {
        if (stateInCode)
        {
            // Press/release folded into the code itself; no trailing state byte.
            return [0x80, (byte)(pressed ? code + PressedCodeBias : code)];
        }

        return [0x80, code, pressed ? (byte)0xff : (byte)0x00];
    }

    /// <summary>
    /// L2/R2 carry a 0–255 level in the third byte, where every other 3-byte code carries 0x00 or 0xff
    /// (capture-confirmed).
    /// </summary>
    private static byte[] BuildAnalogEvent(byte code, byte state) => [0x80, code, state];

    /// <summary>
    /// Neutral button → input-events code (spec §6.3, capture-derived). Codes 0x80–0x8b use the 3-byte form
    /// (trailing 0xff/0x00 state byte); 0x8c and above use the 2-byte form with the press bit folded into the
    /// code.
    /// </summary>
    private static readonly (ControllerButtons Flag, byte Code, bool StateInCode)[] ButtonMap =
    [
        (ControllerButtons.South, 0x88, false),         // cross
        (ControllerButtons.East, 0x89, false),          // circle
        (ControllerButtons.West, 0x8a, false),          // square
        (ControllerButtons.North, 0x8b, false),         // triangle
        // D-pad up/down: spec §6.3, note 1.
        (ControllerButtons.DPadUp, 0x80, false),
        (ControllerButtons.DPadDown, 0x81, false),
        (ControllerButtons.DPadLeft, 0x82, false),
        (ControllerButtons.DPadRight, 0x83, false),
        (ControllerButtons.LeftShoulder, 0x84, false),  // L1
        (ControllerButtons.RightShoulder, 0x85, false), // R1
        (ControllerButtons.LeftStick, 0x8f, true),      // L3
        (ControllerButtons.RightStick, 0x90, true),     // R3
        (ControllerButtons.Start, 0x8c, true),          // options
        (ControllerButtons.Select, 0x8d, true),         // share/create
        (ControllerButtons.Guide, 0x8e, true),          // PS
        // Touchpad click: spec §6.3, note 2.
        (ControllerButtons.TouchpadClick, 0x91, true),
    ];

    // ---- analog encoders ----

    /// <summary>
    /// Writes one motion axis. A null reading sends the resting encoding.
    ///
    /// <para>
    /// <b>The full-scale range is <c>[X]</c>.</b> The capture gives the field positions, their u16 LE encoding
    /// and their resting value, but not the physical scale. A non-null reading is treated as a [-1,1] fraction
    /// of full scale, so real sensor data goes out at an unknown magnitude.
    /// </para>
    /// </summary>
    private static void WriteSensor(Span<byte> dest, float? normalized)
    {
        ushort value = normalized is null
            ? SensorRest
            : (ushort)Math.Clamp(
                SensorRest + (int)MathF.Round(Math.Clamp(normalized.Value, -1f, 1f) * SensorRest),
                ushort.MinValue,
                ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(dest, value);
    }

    /// <summary>
    /// The orientation sent in every state packet. The field is a packed quaternion about 30 bits wide; its
    /// packing and its resting value are not derived, so zero is sent.
    /// </summary>
    private const uint RestingOrientation = 0u;

    /// <summary>Maps a [-1,1] stick axis to the signed 16-bit wire range (±32767 observed).</summary>
    private static short ToAxis(float axis)
        => (short)Math.Clamp((int)MathF.Round(Math.Clamp(axis, -1f, 1f) * 32767f), short.MinValue, short.MaxValue);

    /// <summary>Maps a [0,1] trigger to 0..255.</summary>
    private static byte ToU8(float value) => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);
}
