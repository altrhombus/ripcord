using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Takion;

/// <summary>
/// The senkusha echo (ping) packet. Layout <b>[W]</b>, observed on the wire (senkusha is keyless, so the
/// exchange is in the clear); the console returns each ping byte-identically:
/// <list type="bullet">
///   <item><description>548-byte payload: 556 as a UDP datagram, 576 as an IP datagram (see
///   <see cref="SenkushaEchoProbe.PayloadLength"/>).</description></item>
///   <item><description>Byte 0: base type <c>0x03</c>.</description></item>
///   <item><description>Byte 5: sequence, 0..9 across the ten pings.</description></item>
///   <item><description>Bytes 6 and 9: <c>0xFF</c>, constant across every ping and both sizes observed.</description></item>
///   <item><description>Bytes 22-26: the client's microsecond send timestamp.</description></item>
///   <item><description>Everything else: zero.</description></item>
/// </list>
/// The timestamp is the client's own and only the client reads it back, so any monotonic value will do.
/// </summary>
internal static class SenkushaEchoProbe
{
    /// <summary>
    /// Payload size the vendor uses for the RTT pings: 548 payload, 556 as a UDP datagram (548 + 8), 576 as an
    /// IP datagram (548 + <see cref="IpAndUdpOverhead"/>). 576 is RFC 791's minimum reassembly buffer, and
    /// matches <c>LinkMetrics.MinimumMtu</c>.
    /// </summary>
    public const int PayloadLength = 548;

    /// <summary>
    /// Bytes between an <c>mtuReq</c> value and the UDP payload that realises it: IPv4 header 20 + UDP header 8.
    /// So <c>mtuReq</c> denotes the whole IP datagram, not the payload (a request of 1454 carries 1426 bytes,
    /// and 1254 carries 1226).
    /// </summary>
    public const int IpAndUdpOverhead = 28;

    /// <summary>The payload length that realises an <c>mtuReq</c> of <paramref name="mtu"/>.</summary>
    public static int PayloadForMtu(int mtu) => mtu - IpAndUdpOverhead;

    /// <summary>
    /// Byte the vendor pads the MTU-test packet with, from <see cref="PaddingOffset"/> to the end. Not zero,
    /// unlike the RTT ping's tail: a zero-filled payload is compressible, and a compressing link could pass a
    /// size the path cannot carry.
    /// </summary>
    public const byte MtuPaddingByte = 0x47;

    /// <summary>First byte of the payload tail, after the header fields and the timestamp.</summary>
    public const int PaddingOffset = 27;

    /// <summary>Pings the vendor sends before turning echo back off (spec §6.4).</summary>
    public const int PingCount = 10;

    private const int SequenceOffset = 5;
    private const int FirstMarkerOffset = 6;
    private const int SecondMarkerOffset = 9;
    private const int TimestampOffset = 22;
    private const byte Marker = 0xFF;

    /// <summary>
    /// Builds one ping. <paramref name="microseconds"/> goes into the timestamp field; any monotonic value works.
    /// </summary>
    /// <param name="padding">
    /// Fill for the payload tail: zero for the RTT ping, <see cref="MtuPaddingByte"/> for the MTU test.
    /// </param>
    public static byte[] Build(
        byte sequence, long microseconds, int payloadLength = PayloadLength, byte padding = 0x00)
    {
        // The upstream MTU test reuses this format at a different size, with the same header.
        var packet = new byte[payloadLength];
        if (padding != 0x00 && payloadLength > PaddingOffset)
        {
            packet.AsSpan(PaddingOffset).Fill(padding);
        }

        packet[0] = TakionMessageHeader.BaseTypeSenkushaEcho;
        packet[SequenceOffset] = sequence;
        packet[FirstMarkerOffset] = Marker;
        packet[SecondMarkerOffset] = Marker;

        // Five bytes, the observed width.
        long value = microseconds & 0xFF_FFFF_FFFFL;
        packet[TimestampOffset] = (byte)(value >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(TimestampOffset + 1), (uint)value);
        return packet;
    }

    /// <summary>
    /// Whether a received datagram is an echo of one of our pings, and if so which sequence it carries. Matched
    /// on the base type and markers, not the whole packet.
    /// </summary>
    public static bool TryReadEcho(ReadOnlySpan<byte> datagram, out byte sequence)
    {
        sequence = 0;
        if (datagram.Length < TimestampOffset + 5
            || datagram[0] != TakionMessageHeader.BaseTypeSenkushaEcho
            || datagram[FirstMarkerOffset] != Marker
            || datagram[SecondMarkerOffset] != Marker)
        {
            return false;
        }

        sequence = datagram[SequenceOffset];
        return true;
    }
}
