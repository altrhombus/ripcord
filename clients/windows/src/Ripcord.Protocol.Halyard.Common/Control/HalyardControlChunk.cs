using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Control;

/// <summary>
/// Chunk types on the account-route control transport (UDP 9303), wire-observed. The handshake is a cookie
/// exchange: hello, cookie, hello echo, accept. See <c>docs/protocol/ps5-session-transport.md</c>, "The
/// account-route control transport".
///
/// <para>
/// <b>[X] These are observed combinations of a flags bitmap, not an enumeration.</b> <c>0x02</c> carries
/// data, <c>0x20</c> an acknowledgement, <c>0x04</c> the extra 16-bit field (so only <c>0x24</c> has a
/// trailing field), <c>0x80</c> is connection control and <c>0x10</c> carries a cookie. The bits are not
/// modelled; an unobserved combination reads as an unknown type.
/// </para>
/// </summary>
public enum HalyardControlChunkType : byte
{
    /// <summary>Carries a payload: HTTP/1.1 text, or a binary control frame once <c>ctrl</c> has completed.</summary>
    Data = 0x02,

    /// <summary>
    /// The console repeating a <see cref="Data"/> chunk it has not seen acknowledged: same sequence and
    /// payload, with six extra bytes of header between them.
    /// </summary>
    DataRetransmit = 0x12,

    /// <summary>A bare sequence acknowledgement, usually prepended to a data chunk in the same datagram.</summary>
    Ack = 0x20,

    /// <summary>
    /// An acknowledgement with two trailing bytes whose meaning is <b>[X] unexplained</b> (observed 0x21–0xD2).
    /// Only appears after <c>ctrl</c>.
    /// </summary>
    AckExtended = 0x24,

    /// <summary>Client → console: opens the connection, offering a random connection tag.</summary>
    Hello = 0x80,

    /// <summary>Client → console: <see cref="Hello"/> again with the console's cookie echoed back.</summary>
    HelloEcho = 0x90,

    /// <summary>Console → client: the connection is open; carries the console's own initial sequence.</summary>
    Accept = 0xA0,

    /// <summary>Console → client: teardown, after the response has been delivered.</summary>
    Close = 0xC0,

    /// <summary>Console → client: the cookie the client must echo.</summary>
    Cookie = 0xD0,
}

/// <summary>One chunk as it sits on the wire, with the fields common to every type.</summary>
/// <param name="Type">The chunk type byte.</param>
/// <param name="Flags">The flags byte.</param>
/// <param name="Body">
/// Everything after the header, its port words, and the type and flags bytes. Its layout is type-specific.
/// </param>
/// <param name="SourcePort">
/// The first port word, present when <see cref="WordCount"/> is 3. Which of the pair is "source" is
/// <b>[X]</b>: both are 9295 wherever observed, and only the second is matched against a connection.
/// </param>
/// <param name="DestinationPort">
/// The last port word present, which the receiver demultiplexes on. At <see cref="WordCount"/> 2 it is the
/// single word, which must equal both the local and the peer port of the connection. At 1 there is no port
/// word and this field defaults to <see cref="HalyardControlChunkCodec.ControlPort"/> with no wire meaning.
/// </param>
/// <param name="WordCount">
/// The 2-bit count in the top of the header word, including the header word itself: 1, 2 or 3, with
/// <c>WordCount - 1</c> port words after the header. Zero is malformed. Every observed chunk carries 3.
/// </param>
public readonly record struct HalyardControlChunk(
    HalyardControlChunkType Type,
    byte Flags,
    ReadOnlyMemory<byte> Body,
    ushort SourcePort = HalyardControlChunkCodec.ControlPort,
    ushort DestinationPort = HalyardControlChunkCodec.ControlPort,
    byte WordCount = HalyardControlChunkCodec.PairedWordCount);

/// <summary>
/// The chunk framing of the account ("web"/no-PIN) route's control transport, which carries <c>rgst</c>,
/// <c>init</c> and <c>ctrl</c>. It is separate from Takion and shares no bytes with it.
///
/// <code>
/// u16 big-endian: bits 15..14 = word count (1-3, counting this word)
///                 bits 13..11 = reserved, masked away by the receiver
///                 bits 10..0  = total chunk length, including this word
/// (count - 1) x u16 big-endian port words
/// u8 type, u8 flags, payload...
/// </code>
///
/// <para>
/// The port words are the control port, 9295: the 9303 datagram layer tunnels a logical 9295 control stream.
/// Several chunks may be concatenated in one datagram with no padding. See
/// <c>docs/protocol/ps5-session-transport.md</c>.
/// </para>
/// </summary>
public static class HalyardControlChunkCodec
{
    /// <summary>The service port carried in the port words. A required on-wire value.</summary>
    public const ushort ControlPort = 0x244F;

    /// <summary>
    /// The word count every observed chunk carries: the header plus a (source, destination) port pair.
    /// </summary>
    public const byte PairedWordCount = 3;

    /// <summary>The header word plus the two port words a <see cref="PairedWordCount"/> chunk carries.</summary>
    public const int PairedPrefixLength = PairedWordCount * 2;

    /// <summary>Type and flags, which sit after the header and its port words in every chunk.</summary>
    public const int TypeAndFlagsLength = 2;

    /// <summary>
    /// The largest total chunk length: the length field is 11 bits. A sender must fragment above this.
    /// </summary>
    public const int MaxChunkLength = 0x7FF;

    /// <summary>How far to shift the 2-bit word count within the header word.</summary>
    private const int WordCountShift = 14;

    /// <summary>The length occupies the low 11 bits of the header word.</summary>
    private const ushort LengthMask = 0x07FF;

    /// <summary>
    /// How many bytes <paramref name="bodyLength"/> needs on the wire at the given word count.
    /// </summary>
    public static int ChunkLength(int bodyLength, byte wordCount = PairedWordCount)
        => (wordCount * 2) + TypeAndFlagsLength + bodyLength;

    /// <summary>
    /// Writes one chunk and returns the number of bytes written. <paramref name="wordCount"/> selects the
    /// shape, 1 to <see cref="PairedWordCount"/>.
    /// </summary>
    public static int Write(
        Span<byte> destination,
        HalyardControlChunkType type,
        byte flags,
        ReadOnlySpan<byte> body,
        byte wordCount = PairedWordCount)
    {
        if (wordCount is < 1 or > PairedWordCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(wordCount),
                wordCount,
                $"The word count is a 2-bit field and zero is malformed, so it is 1 to {PairedWordCount}.");
        }

        int total = ChunkLength(body.Length, wordCount);
        if (total > MaxChunkLength)
        {
            throw new ArgumentException(
                $"A chunk may be at most {MaxChunkLength} bytes including its header; this one would be "
                    + $"{total}. The receiver's length field is 11 bits, so a longer body must be fragmented.",
                nameof(body));
        }

        if (destination.Length < total)
        {
            throw new ArgumentException(
                $"Destination is {destination.Length} bytes; this chunk needs {total}.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt16BigEndian(
            destination, (ushort)((wordCount << WordCountShift) | (ushort)total));

        // One port word per prefix word after the header.
        int offset = 2;
        for (int word = 1; word < wordCount; word++, offset += 2)
        {
            BinaryPrimitives.WriteUInt16BigEndian(destination[offset..], ControlPort);
        }

        destination[offset] = (byte)type;
        destination[offset + 1] = flags;
        body.CopyTo(destination[(offset + TypeAndFlagsLength)..]);
        return total;
    }

    /// <summary>Allocates and writes one chunk.</summary>
    public static byte[] Encode(
        HalyardControlChunkType type,
        byte flags,
        ReadOnlySpan<byte> body,
        byte wordCount = PairedWordCount)
    {
        byte[] buffer = new byte[ChunkLength(body.Length, wordCount)];
        Write(buffer, type, flags, body, wordCount);
        return buffer;
    }

    /// <summary>
    /// Reads the chunk at the start of <paramref name="datagram"/>; <paramref name="consumed"/> is the bytes
    /// it occupied.
    /// </summary>
    /// <returns>
    /// False when malformed: too short, a zero word count, a length that cannot hold the prefix it claims, or
    /// a length that overruns the datagram.
    /// </returns>
    public static bool TryRead(ReadOnlySpan<byte> datagram, out HalyardControlChunk chunk, out int consumed)
    {
        chunk = default;
        consumed = 0;

        if (datagram.Length < 2)
        {
            return false;
        }

        ushort header = BinaryPrimitives.ReadUInt16BigEndian(datagram);
        byte words = (byte)(header >> WordCountShift);
        int total = header & LengthMask;

        // Bits 13..11 are not examined: the receiver masks them away.
        if (words == 0 || total > datagram.Length)
        {
            return false;
        }

        int prefix = words * 2;
        if (total < prefix + TypeAndFlagsLength)
        {
            return false;
        }

        // The words after the header are ports; a count of 1 carries none.
        ushort source = ControlPort;
        ushort destination = ControlPort;
        if (words == PairedWordCount)
        {
            source = BinaryPrimitives.ReadUInt16BigEndian(datagram[2..]);
            destination = BinaryPrimitives.ReadUInt16BigEndian(datagram[4..]);
        }
        else if (words == 2)
        {
            destination = BinaryPrimitives.ReadUInt16BigEndian(datagram[2..]);
            source = destination;
        }

        chunk = new HalyardControlChunk(
            (HalyardControlChunkType)datagram[prefix],
            datagram[prefix + 1],
            datagram[(prefix + TypeAndFlagsLength)..total].ToArray(),
            source,
            destination,
            words);
        consumed = total;
        return true;
    }

    /// <summary>
    /// Reads every chunk in one datagram, in order. Stops at the first malformed chunk and keeps the ones
    /// before it.
    /// </summary>
    public static List<HalyardControlChunk> ReadAll(ReadOnlySpan<byte> datagram)
    {
        var chunks = new List<HalyardControlChunk>();
        int offset = 0;

        while (offset < datagram.Length)
        {
            if (!TryRead(datagram[offset..], out HalyardControlChunk chunk, out int consumed))
            {
                break;
            }

            chunks.Add(chunk);
            offset += consumed;
        }

        return chunks;
    }
}
