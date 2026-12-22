using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Control;

/// <summary>
/// One message on the persistent binary control channel that follows the <c>/sess/ctrl</c> HTTP
/// handshake on the same TCP connection. Wire-confirmed framing, all big-endian:
///
/// <code>
///   offset 0: u32  payload length (bytes after the 8-byte header)
///   offset 4: u16  message type
///   offset 6: u16  reserved (always 0)
///   offset 8: payload (length bytes; control-plane-encrypted when non-empty)
/// </code>
///
/// The console sends <see cref="TypeHeartbeatReq"/> every few seconds and drops the session unless the client
/// answers with <see cref="TypeHeartbeatRep"/> (both empty). This type frames the message and leaves the
/// payload as the caller gives it.
/// </summary>
public readonly struct HalyardCtrlMessage
{
    public const int HeaderLength = 8;

    /// <summary>
    /// Console → client: the account is locked and a login passcode is required. Empty payload. Until it is
    /// answered with <see cref="TypeLoginSubmit"/> the console silently drops every Takion <c>INIT</c>.
    /// </summary>
    public const ushort TypeLoginPrompt = 0x0004;

    /// <summary>
    /// Client → console: the login passcode, as the 4 ASCII digits encrypted with the §2.1 control-field
    /// cipher at <see cref="Control.HalyardSessCtrlFields.CounterLoginPin"/>. The high bit of the type
    /// (0x8000) marks it as the answer to <see cref="TypeLoginPrompt"/>.
    /// </summary>
    public const ushort TypeLoginSubmit = 0x8004;

    /// <summary>Console → client: the login result, one byte. The payload decrypts to <c>0x00</c> on the
    /// unlocked path. Informational; the signal that the stream may start is <see cref="TypeSessionId"/>.</summary>
    public const ushort TypeLogin = 0x0005;

    /// <summary>
    /// <see cref="TypeLogin"/>'s payload: the passcode was accepted. **[C]** against hardware: the right
    /// passcode drew <c>0x00</c> and a wrong one <see cref="LoginRejected"/>. Compare only after decryption.
    /// Other values are unseen.
    /// </summary>
    public const byte LoginAccepted = 0x00;

    /// <summary><see cref="TypeLogin"/>'s payload: the passcode was wrong.</summary>
    public const byte LoginRejected = 0x01;

    /// <summary>
    /// Console → client: session-ready. After a login it gates the Takion bring-up. Its payload decrypts to a
    /// length-prefixed ASCII session id: <c>0x10</c> followed by <c>"InvalidSessionId"</c>, the same literal
    /// the <c>SESSION_REQUEST</c> carries. See <c>docs/protocol/ps5-session-transport.md</c>.
    /// </summary>
    public const ushort TypeSessionId = 0x0033;

    /// <summary>
    /// Client → console: the report sent a second or two after the bandwidth probe, on both routes. The
    /// console answers <see cref="TypeProbeReportAck"/>, and on the rendezvous route then sends
    /// <see cref="TypeStreamReady"/>.
    ///
    /// <para>
    /// The payload is four <c>uint32</c> in network byte order (builder <c>FUN_1020c1c0</c>), not sent until
    /// every slot has been measured. **[X]** which measurement each slot carries: the slots are three
    /// independent measurements (the first, the second, and the last two as a pair), the fourth is a time in
    /// milliseconds, and the quantities in play are bandwidth, loss, mtu, upMtu and rtt. See
    /// <c>docs/protocol/ps5-session-transport.md</c>.
    /// </para>
    /// </summary>
    public const ushort TypeProbeReport = 0x000d;

    /// <summary>Console → client: the 8-byte answer to <see cref="TypeProbeReport"/>. **[X]** contents.</summary>
    public const ushort TypeProbeReportAck = 0x0010;

    /// <summary>
    /// Client → console, 4 bytes, answered by <see cref="TypeEchoProbeAck"/> (the high bit of the type marks
    /// the answer). **[X]** contents. The one client frame with a guaranteed reply.
    /// </summary>
    public const ushort TypeEchoProbe = 0x0910;

    /// <summary>Console → client: the 4-byte answer to <see cref="TypeEchoProbe"/>.</summary>
    public const ushort TypeEchoProbeAck = 0x8910;

    /// <summary>
    /// Console → client. Exactly 2 bytes, read as one 16-bit value (<c>FUN_102089b0</c>, case <c>0x16</c>).
    /// Observed payload <c>01 FF</c>. **[X]** what the value means, and its byte order.
    /// </summary>
    public const ushort TypeUnknown0016 = 0x0016;

    /// <summary>
    /// Console → client. A counted list: one count byte, then <c>count</c> four-byte entries, each two
    /// big-endian <c>uint16</c>. The length must be exactly <c>count * 4 + 1</c> (<c>FUN_102089b0</c>, case
    /// <c>0x17</c>). Observed payload <c>02 | 0004 0224 | 0055 1234</c>: count 2, pairs (4, 548) and
    /// (85, 4660). **[X]** what the pairs are.
    /// </summary>
    public const ushort TypeUnknown0017 = 0x0017;

    /// <summary>
    /// Console → client. Exactly 8 bytes, uninterpreted at this layer (<c>FUN_102089b0</c>, case
    /// <c>0x41</c>). Observed payload <c>00 00 00 00 02 01 00 00</c>. **[X]** contents. Arrives on the LAN
    /// route after the stream is up; not seen on the rendezvous route.
    /// </summary>
    public const ushort TypeUnknown0041 = 0x0041;

    /// <summary>
    /// Console → client: the stream service is ready for its Takion association. Empty payload. On the
    /// rendezvous route the console sends it after the client has probed the A/V leg and reported back; a LAN
    /// console answers the SESSION_REQUEST without it. **[X]** what the console requires before sending it.
    /// </summary>
    public const ushort TypeStreamReady = 0x0034;

    /// <summary>
    /// Client → console: put the console into rest mode on this disconnect. Empty payload. Send it before
    /// tearing the session down; omit it to leave the console awake. The console answers
    /// <see cref="TypeRestModeAck"/>.
    /// </summary>
    public const ushort TypeRestMode = 0x0050;

    /// <summary>Console → client: acknowledges <see cref="TypeRestMode"/> (carries an opaque token we ignore).</summary>
    public const ushort TypeRestModeAck = 0x8050;

    public const ushort TypeHeartbeatReq = 0x00fe;
    public const ushort TypeHeartbeatRep = 0x01fe;

    public HalyardCtrlMessage(ushort type, ReadOnlyMemory<byte> payload = default)
    {
        Type = type;
        Payload = payload;
    }

    public ushort Type { get; }
    public ReadOnlyMemory<byte> Payload { get; }

    public int TotalLength => HeaderLength + Payload.Length;

    /// <summary>Serializes this message into <paramref name="destination"/>; returns bytes written.</summary>
    public int WriteTo(Span<byte> destination)
    {
        if (destination.Length < TotalLength)
        {
            throw new ArgumentException("Destination too small for ctrl message.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)Payload.Length);
        BinaryPrimitives.WriteUInt16BigEndian(destination[4..], Type);
        BinaryPrimitives.WriteUInt16BigEndian(destination[6..], 0);
        Payload.Span.CopyTo(destination[HeaderLength..]);
        return TotalLength;
    }

    public byte[] Serialize()
    {
        var buffer = new byte[TotalLength];
        WriteTo(buffer);
        return buffer;
    }

    /// <summary>
    /// Parses one ctrl message from the front of <paramref name="buffer"/>. On success
    /// <paramref name="consumed"/> is the whole message length. False when the message is incomplete.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> buffer, out HalyardCtrlMessage message, out int consumed)
    {
        message = default;
        consumed = 0;

        if (buffer.Length < HeaderLength)
        {
            return false;
        }

        int payloadLength = (int)BinaryPrimitives.ReadUInt32BigEndian(buffer);
        if (payloadLength < 0)
        {
            return false;
        }

        int total = HeaderLength + payloadLength;
        if (buffer.Length < total)
        {
            return false;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(buffer[4..]);
        message = new HalyardCtrlMessage(type, buffer.Slice(HeaderLength, payloadLength).ToArray());
        consumed = total;
        return true;
    }
}
