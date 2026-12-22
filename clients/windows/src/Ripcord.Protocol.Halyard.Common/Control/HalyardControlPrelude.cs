using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Control;

/// <summary>
/// The 88-byte prelude that opens the account-route control transport, before any chunk traffic: an
/// <see cref="Init"/> both sides send and a <see cref="CookieEcho"/> in reply, each carrying both peers'
/// 20-byte <c>localHashedId</c> values from their signaling OFFERs. The candidate exchange must therefore
/// complete first. **[X] Whether a same-LAN client may skip the prelude is untested**; it is always sent.
/// See <c>docs/protocol/ps5-session-transport.md</c>.
/// </summary>
public readonly record struct HalyardControlPrelude
{
    /// <summary>Every prelude datagram is exactly this long, in both directions and both types.</summary>
    public const int Length = 88;

    /// <summary>A <c>localHashedId</c> is 20 bytes, as in the signaling OFFER.</summary>
    public const int HashedIdLength = 20;

    /// <summary>Opens the exchange; sent by both sides.</summary>
    public const uint Init = 6;

    /// <summary>The reply to an <see cref="Init"/>, returning the peer's token.</summary>
    public const uint CookieEcho = 7;

    private const int SenderIdOffset = 4;
    private const int PeerIdOffset = 36;
    private const int TagPairOffset = 68;
    private const int RequestWordOffset = 72;
    private const int TokenOffset = 76;
    private const int TailOffset = 80;

    /// <param name="Type"><see cref="Init"/> or <see cref="CookieEcho"/>. Little-endian on the wire; every
    /// other field is big-endian.</param>
    /// <param name="SenderId">The sender's own <c>localHashedId</c>, 20 bytes.</param>
    /// <param name="PeerId">The peer's <c>localHashedId</c>, 20 bytes, known from its OFFER.</param>
    /// <param name="TagPair">
    /// Two big-endian 16-bit values. The client sends <c>(1, X)</c> and the console answers with the pair
    /// swapped. **[X]** their meaning past that is unconfirmed; they read as session-id halves.
    /// </param>
    /// <param name="RequestWord">
    /// Present in the client's <see cref="Init"/> (observed <c>0x00000019</c>) and zero in the console's reply
    /// and in the <see cref="CookieEcho"/>. **[X] unexplained.**
    /// </param>
    /// <param name="Token">
    /// The connection token. In an <see cref="Init"/> it is the sender's own; in a <see cref="CookieEcho"/> it
    /// is the peer's, returned verbatim.
    /// </param>
    /// <param name="Tail">
    /// Eight trailing bytes: zero in an <see cref="Init"/>; in a <see cref="CookieEcho"/>, the result of
    /// <see cref="ReflectPeerEndpoint(ReadOnlySpan{byte}, ushort, uint)"/>.
    /// </param>
    public HalyardControlPrelude(
        uint Type,
        ReadOnlyMemory<byte> SenderId,
        ReadOnlyMemory<byte> PeerId,
        uint TagPair,
        uint RequestWord,
        uint Token,
        ReadOnlyMemory<byte> Tail)
    {
        if (SenderId.Length != HashedIdLength)
        {
            throw new ArgumentException($"SenderId must be {HashedIdLength} bytes.", nameof(SenderId));
        }

        if (PeerId.Length != HashedIdLength)
        {
            throw new ArgumentException($"PeerId must be {HashedIdLength} bytes.", nameof(PeerId));
        }

        if (Tail.Length > 8)
        {
            throw new ArgumentException("Tail is at most 8 bytes.", nameof(Tail));
        }

        this.Type = Type;
        this.SenderId = SenderId;
        this.PeerId = PeerId;
        this.TagPair = TagPair;
        this.RequestWord = RequestWord;
        this.Token = Token;
        this.Tail = Tail;
    }

    public uint Type { get; }

    public ReadOnlyMemory<byte> SenderId { get; }

    public ReadOnlyMemory<byte> PeerId { get; }

    public uint TagPair { get; }

    public uint RequestWord { get; }

    public uint Token { get; }

    public ReadOnlyMemory<byte> Tail { get; }

    /// <summary>The <see cref="TagPair"/> with its two halves exchanged: the form the peer answers with.</summary>
    public uint SwappedTagPair => (TagPair >> 16) | (TagPair << 16);

    /// <summary>The <see cref="Tail"/> length. Its first six bytes carry the reflected endpoint; the last two are zero.</summary>
    public const int TailLength = 8;

    /// <summary>
    /// Builds a <see cref="CookieEcho"/>'s tail: the peer's address and port as this side observed them, XORed
    /// with the tag pair carried in the same datagram. Confirmed against captured echoes in both directions.
    ///
    /// <code>
    /// tail[0..4] = peer IPv4 (network order) XOR tagPair (big-endian)
    /// tail[4..6] = peer port  (big-endian)   XOR the tag pair's high 16 bits
    /// tail[6..8] = zero
    /// </code>
    ///
    /// <para>
    /// A console sent a zero tail completes the prelude and then ignores every chunk.
    /// </para>
    /// </summary>
    /// <param name="peerAddress">The peer's IPv4 address, 4 bytes in network order.</param>
    /// <param name="peerPort">The UDP port the peer is reached on.</param>
    /// <param name="tagPair">The tag pair this datagram carries.</param>
    public static byte[] ReflectPeerEndpoint(
        ReadOnlySpan<byte> peerAddress, ushort peerPort, uint tagPair)
    {
        if (peerAddress.Length != 4)
        {
            throw new ArgumentException(
                $"The tail reflects an IPv4 address, so it is 4 bytes; got {peerAddress.Length}.",
                nameof(peerAddress));
        }

        byte[] tail = new byte[TailLength];
        Span<byte> key = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(key, tagPair);

        for (int i = 0; i < 4; i++)
        {
            tail[i] = (byte)(peerAddress[i] ^ key[i]);
        }

        BinaryPrimitives.WriteUInt16BigEndian(
            tail.AsSpan(4), (ushort)(peerPort ^ (ushort)(tagPair >> 16)));
        return tail;
    }

    /// <summary>Serializes to the 88 wire bytes. Every unlisted byte is zero.</summary>
    public byte[] Serialize()
    {
        byte[] datagram = new byte[Length];
        BinaryPrimitives.WriteUInt32LittleEndian(datagram, Type);
        SenderId.Span.CopyTo(datagram.AsSpan(SenderIdOffset));
        PeerId.Span.CopyTo(datagram.AsSpan(PeerIdOffset));
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(TagPairOffset), TagPair);
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(RequestWordOffset), RequestWord);
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(TokenOffset), Token);
        Tail.Span.CopyTo(datagram.AsSpan(TailOffset));
        return datagram;
    }

    /// <summary>
    /// Parses an 88-byte prelude datagram. False for the wrong length or an unknown type. The chunk layer
    /// shares the port: a prelude's leading <c>06 00</c> or <c>07 00</c> reads as a chunk word count of zero,
    /// which the chunk codec rejects.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> datagram, out HalyardControlPrelude prelude)
    {
        prelude = default;

        if (datagram.Length != Length)
        {
            return false;
        }

        uint type = BinaryPrimitives.ReadUInt32LittleEndian(datagram);
        if (type is not (Init or CookieEcho))
        {
            return false;
        }

        prelude = new HalyardControlPrelude(
            type,
            datagram.Slice(SenderIdOffset, HashedIdLength).ToArray(),
            datagram.Slice(PeerIdOffset, HashedIdLength).ToArray(),
            BinaryPrimitives.ReadUInt32BigEndian(datagram[TagPairOffset..]),
            BinaryPrimitives.ReadUInt32BigEndian(datagram[RequestWordOffset..]),
            BinaryPrimitives.ReadUInt32BigEndian(datagram[TokenOffset..]),
            datagram[TailOffset..Length].ToArray());
        return true;
    }
}
