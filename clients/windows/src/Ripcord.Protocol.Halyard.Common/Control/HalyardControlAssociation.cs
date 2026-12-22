using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Control;

/// <summary>Something the association observed that a caller may care about.</summary>
public abstract record HalyardControlEvent
{
    /// <summary>The prelude is complete in both directions; chunk traffic may begin.</summary>
    public sealed record PreludeEstablished : HalyardControlEvent;

    /// <summary>A chunk-layer connection is open, whichever side opened it.</summary>
    /// <param name="OpenedByPeer">True when the peer opened it and we answered.</param>
    public sealed record ConnectionOpened(bool OpenedByPeer) : HalyardControlEvent;

    /// <summary>Payload arrived on the open connection: HTTP text, or a binary control frame.</summary>
    public sealed record DataReceived(byte[] Payload) : HalyardControlEvent;

    /// <summary>The peer tore the connection down.</summary>
    public sealed record PeerClosed : HalyardControlEvent;

    /// <summary>A datagram the association could not handle, reported instead of dropped.</summary>
    public sealed record Unhandled(string Reason, byte[] Datagram) : HalyardControlEvent;
}

/// <summary>The result of feeding the association something: datagrams to send, and what happened.</summary>
public sealed record HalyardControlAction(
    IReadOnlyList<byte[]> Send,
    IReadOnlyList<HalyardControlEvent> Events)
{
    public static readonly HalyardControlAction None = new([], []);
}

/// <summary>How far the association has got.</summary>
public enum HalyardControlPhase
{
    /// <summary>Nothing sent or received yet.</summary>
    Idle,

    /// <summary>Prelude in progress: we have sent something and are waiting on the peer.</summary>
    Handshaking,

    /// <summary>Prelude complete in both directions.</summary>
    Established,

    /// <summary>A chunk-layer connection is open.</summary>
    Connected,

    /// <summary>The peer closed the connection.</summary>
    Closed,
}

/// <summary>
/// How a chunk we originate addresses the peer: the chunk header's word count. The receiver looks a connection
/// up by the last port word a chunk carries, or by the peer address record when it carries none.
/// </summary>
public enum HalyardControlAddressing
{
    /// <summary>Word count 3: a (source, destination) port pair, both the control port. The default.</summary>
    PortPair = 3,

    /// <summary>
    /// Word count 2: a single port word, which the receiver requires to equal both the local and the peer
    /// port of the connection it selects. Never observed on the wire.
    /// </summary>
    SinglePort = 2,

    /// <summary>
    /// Word count 1: no port words, so the receiver matches on the peer address record alone.
    /// <b>[X] Never observed on the wire.</b>
    /// </summary>
    PeerAddressOnly = 1,
}

/// <summary>
/// The account-route control transport as a peer association: a state machine with no I/O. Feed it a
/// datagram and it returns the datagrams to send and the events that occurred. Neither side has a fixed
/// role: either may open the prelude, both echo, and either may open a chunk connection. <c>rgst</c>,
/// <c>init</c>, <c>ctrl</c> and the persistent binary frames all run over it. Points marked <c>[X]</c> are
/// unconfirmed. See <c>docs/protocol/ps5-session-transport.md</c>.
/// </summary>
public sealed class HalyardControlAssociation
{
    /// <summary>The version/capability block every hello carries, constant in every observed connection.</summary>
    private static readonly byte[] CapabilityBlock = [0x0B, 0x01, 0x01, 0x00, 0x01, 0x00];

    /// <summary>
    /// 1410, where an MTU or receive window would sit; constant everywhere it was observed. <b>[X]</b> read as
    /// an MTU, unconfirmed.
    /// </summary>
    private const ushort WindowOrMtu = 0x0582;

    /// <summary>The flags byte on nearly every chunk. <c>0x2F</c> also occurs; what selects it is <b>[X]</b>.</summary>
    private const byte DefaultFlags = 0x30;

    /// <summary>
    /// The leading bytes of a cookie's body that the echo must not return: 8 bytes, observed as
    /// <c>00 00 00 02 00 00 00 00</c>. A 42-byte cookie body is answered with its last 34 bytes; a console
    /// rejects an echo carrying all 42.
    /// </summary>
    private const int CookieHeaderLength = 8;

    /// <summary>
    /// The request word the opening side sends; the answering side sends zero, and an echo mirrors the Init
    /// it answers. <b>[X] Not a constant.</b> A WAN client sends <c>0x19</c> and a same-LAN one <c>0x40</c>;
    /// what selects it is unknown. <c>0x40</c> is the value a same-LAN console has been seen to accept.
    /// </summary>
    private const uint InitiatorRequestWord = 0x40;

    private readonly byte[] _localHashedId;
    private readonly byte[] _peerHashedId;
    private readonly Func<int, byte[]> _random;

    /// <summary>
    /// The peer's address and port as we send to them, which a <c>CookieEcho</c> reflects back. See
    /// <see cref="HalyardControlPrelude.ReflectPeerEndpoint"/>.
    /// </summary>
    private readonly byte[] _peerAddress;
    private readonly ushort _peerPort;

    private uint _tagPair;

    /// <summary>
    /// The value we put in the token field. The console's looks like a microsecond timestamp; ours is a fixed
    /// random value, which the peer only echoes back. <b>[X]</b>
    /// </summary>
    private uint _ourToken;
    private bool _weSentEcho;
    private bool _peerEchoed;

    private byte[]? _helloBody;

    /// <summary>
    /// How the connection we opened addresses the peer. A retransmission and the cookie echo repeat the
    /// hello's addressing.
    /// </summary>
    private HalyardControlAddressing _helloAddressing = HalyardControlAddressing.PortPair;
    private ushort _sequence;
    private ushort _peerSequence;

    /// <summary>
    /// Whether <see cref="_peerSequence"/> names a payload chunk we took. It starts as the console's initial
    /// sequence from the accept, one below the first payload, which must not read as already delivered.
    /// </summary>
    private bool _delivered;

    /// <summary>Every payload chunk opens with its sequence.</summary>
    private const int SequenceLength = 2;

    /// <summary>What a retransmission inserts after that sequence. See <see cref="OnData"/>.</summary>
    private const int RetransmitHeaderLength = 6;
    private readonly List<byte> _inbound = [];

    /// <param name="localHashedId">Our hashed id, <see cref="HalyardControlPrelude.HashedIdLength"/> bytes.</param>
    /// <param name="peerHashedId">The peer's hashed id, the same length.</param>
    /// <param name="peerAddress">
    /// The peer's IPv4 address, 4 bytes in network order: the address we send datagrams to. The echo
    /// reflects it.
    /// </param>
    /// <param name="peerPort">The peer's UDP port.</param>
    /// <param name="random">Source of the tag, token, sequence and connection tag; injectable for tests.</param>
    public HalyardControlAssociation(
        ReadOnlyMemory<byte> localHashedId,
        ReadOnlyMemory<byte> peerHashedId,
        ReadOnlyMemory<byte> peerAddress,
        ushort peerPort,
        Func<int, byte[]> random)
    {
        _localHashedId = Exactly(localHashedId, nameof(localHashedId));
        _peerHashedId = Exactly(peerHashedId, nameof(peerHashedId));

        if (peerAddress.Length != 4)
        {
            throw new ArgumentException(
                $"peerAddress is an IPv4 address, so 4 bytes; got {peerAddress.Length}.", nameof(peerAddress));
        }

        _peerAddress = peerAddress.ToArray();
        _peerPort = peerPort;
        _random = random ?? throw new ArgumentNullException(nameof(random));
    }

    private static byte[] Exactly(ReadOnlyMemory<byte> id, string name)
        => id.Length == HalyardControlPrelude.HashedIdLength
            ? id.ToArray()
            : throw new ArgumentException(
                $"A localHashedId is {HalyardControlPrelude.HashedIdLength} bytes; got {id.Length}.", name);

    public HalyardControlPhase Phase { get; private set; } = HalyardControlPhase.Idle;

    /// <summary>Opens the prelude ourselves. A no-op unless the phase is Idle.</summary>
    public HalyardControlAction Open()
    {
        if (Phase != HalyardControlPhase.Idle)
        {
            return HalyardControlAction.None;
        }

        _tagPair = 0x00010000u | BinaryPrimitives.ReadUInt16BigEndian(_random(2));
        _ourToken = BinaryPrimitives.ReadUInt32BigEndian(_random(4));
        Phase = HalyardControlPhase.Handshaking;

        return Datagrams(Prelude(HalyardControlPrelude.Init, InitiatorRequestWord, _ourToken));
    }

    /// <summary>Re-sends whatever the current phase is waiting on. The prelude is lossy, so a pump calls this
    /// on a timer.</summary>
    public HalyardControlAction Retry()
        => Phase switch
        {
            HalyardControlPhase.Handshaking when _weSentEcho => HalyardControlAction.None,
            HalyardControlPhase.Handshaking => Datagrams(
                Prelude(HalyardControlPrelude.Init, InitiatorRequestWord, _ourToken)),
            _ => HalyardControlAction.None,
        };

    /// <summary>Opens a chunk-layer connection. A no-op until the prelude is established.</summary>
    /// <param name="addressing">How the hello addresses the peer.</param>
    public HalyardControlAction OpenConnection(
        HalyardControlAddressing addressing = HalyardControlAddressing.PortPair)
    {
        // The console closes each chunk connection once it has answered (`rgst`, `init` and `ctrl` are three
        // connections over one prelude), so reopening is the normal path. It must work from Connected as
        // well as Closed: the peer's teardown of the previous connection may still be in flight.
        if (Phase is HalyardControlPhase.Connected or HalyardControlPhase.Closed)
        {
            Phase = HalyardControlPhase.Established;
            _peerSequence = 0;
            _delivered = false;
            _helloBody = null;
            _inbound.Clear();
        }

        if (Phase != HalyardControlPhase.Established)
        {
            return HalyardControlAction.None;
        }

        _helloAddressing = addressing;
        _sequence = BinaryPrimitives.ReadUInt16BigEndian(_random(2));
        _helloBody = HelloBody(_sequence, _random(4));
        return Datagrams(HalyardControlChunkCodec.Encode(
            HalyardControlChunkType.Hello, DefaultFlags, _helloBody, (byte)_helloAddressing));
    }

    /// <summary>Re-sends the hello for a connection we have already tried to open, byte for byte.</summary>
    public HalyardControlAction ReopenConnection()
    {
        // The peer's teardown of the previous connection can arrive after our next hello, leaving the phase
        // Closed with a hello outstanding. Re-send anyway.
        if (Phase == HalyardControlPhase.Closed && _helloBody is not null)
        {
            Phase = HalyardControlPhase.Established;
        }

        return Phase == HalyardControlPhase.Established && _helloBody is not null
            ? Datagrams(HalyardControlChunkCodec.Encode(
                HalyardControlChunkType.Hello, DefaultFlags, _helloBody, (byte)_helloAddressing))
            : HalyardControlAction.None;
    }

    /// <summary>
    /// Ends the open connection with a <c>Close</c> chunk: four zero bytes then the connection tag. <b>[X]</b>
    /// ours carries the tag we offered in the hello; the console's carries its own. Must be sent explicitly:
    /// without it the console keeps the session live and refuses further sessions.
    /// </summary>
    public HalyardControlAction CloseConnection()
    {
        if (Phase != HalyardControlPhase.Connected || _helloBody is null)
        {
            return HalyardControlAction.None;
        }

        // The hello body is seq(2) | capability(6) | connection tag(4) | window(2).
        byte[] body = new byte[8];
        _helloBody.AsSpan(2 + CapabilityBlock.Length, 4).CopyTo(body.AsSpan(4));

        Phase = HalyardControlPhase.Closed;
        return Datagrams(HalyardControlChunkCodec.Encode(
            HalyardControlChunkType.Close, 0x00, body, (byte)_helloAddressing));
    }

    /// <summary>
    /// Sends a payload on the open connection: an HTTP request, or a binary control frame. A bare
    /// acknowledgement precedes it in the same datagram.
    /// </summary>
    public HalyardControlAction Send(ReadOnlyMemory<byte> payload)
    {
        if (Phase != HalyardControlPhase.Connected)
        {
            return HalyardControlAction.None;
        }

        byte[] ack = HalyardControlChunkCodec.Encode(
            HalyardControlChunkType.Ack, DefaultFlags, SequencePair(_sequence, (ushort)(_peerSequence + 1)));
        byte[] data = HalyardControlChunkCodec.Encode(
            HalyardControlChunkType.Data, DefaultFlags, WithSequence(_sequence, payload.Span));

        // Each payload gets its own sequence: the console discards a repeated sequence as a duplicate.
        _sequence++;

        return Datagrams(Concat(ack, data));
    }

    /// <summary>Feeds one datagram and returns the reaction.</summary>
    public HalyardControlAction OnDatagram(ReadOnlySpan<byte> datagram)
    {
        if (HalyardControlPrelude.TryParse(datagram, out HalyardControlPrelude prelude))
        {
            return OnPrelude(prelude);
        }

        List<HalyardControlChunk> chunks = HalyardControlChunkCodec.ReadAll(datagram);
        if (chunks.Count == 0)
        {
            return Event(new HalyardControlEvent.Unhandled(
                "neither a prelude nor a well-formed chunk", datagram.ToArray()));
        }

        var send = new List<byte[]>();
        var events = new List<HalyardControlEvent>();
        foreach (HalyardControlChunk chunk in chunks)
        {
            HalyardControlAction action = OnChunk(chunk, datagram);
            send.AddRange(action.Send);
            events.AddRange(action.Events);
        }

        return new HalyardControlAction(send, events);
    }

    // ---- the prelude ---------------------------------------------------------------------------

    private HalyardControlAction OnPrelude(HalyardControlPrelude peer)
    {
        if (peer.Type == HalyardControlPrelude.CookieEcho)
        {
            _peerEchoed = true;
            return SettleIfEstablished();
        }

        // An Init: either it answers ours, or the peer is opening the association. They differ only in whose
        // tag pair it carries.
        var send = new List<byte[]>();

        if (Phase == HalyardControlPhase.Idle || peer.TagPair != SwapHalves(_tagPair))
        {
            // The peer opened it. Adopt its tag pair, halves swapped, and answer as the responder: a zero
            // request word, our own token.
            _tagPair = SwapHalves(peer.TagPair);
            if (_ourToken == 0)
            {
                _ourToken = BinaryPrimitives.ReadUInt32BigEndian(_random(4));
            }

            Phase = HalyardControlPhase.Handshaking;
            send.Add(Prelude(HalyardControlPrelude.Init, requestWord: 0, token: _ourToken));
        }

        // Echo the peer's token for every Init, not just the first. The peer keeps probing for the life of
        // the association and gives up if the echoes stop.
        send.Add(Prelude(
            HalyardControlPrelude.CookieEcho,
            requestWord: 0,
            token: peer.Token,
            tail: HalyardControlPrelude.ReflectPeerEndpoint(_peerAddress, _peerPort, _tagPair)));
        _weSentEcho = true;

        HalyardControlAction settled = SettleIfEstablished();
        return new HalyardControlAction([.. send, .. settled.Send], settled.Events);
    }

    private HalyardControlAction SettleIfEstablished()
    {
        if (Phase == HalyardControlPhase.Established || Phase == HalyardControlPhase.Connected)
        {
            return HalyardControlAction.None;
        }

        if (!_weSentEcho || !_peerEchoed)
        {
            return HalyardControlAction.None;
        }

        Phase = HalyardControlPhase.Established;
        return Event(new HalyardControlEvent.PreludeEstablished());
    }

    // ---- the chunk layer -----------------------------------------------------------------------

    private HalyardControlAction OnChunk(HalyardControlChunk chunk, ReadOnlySpan<byte> datagram)
    {
        switch (chunk.Type)
        {
            case HalyardControlChunkType.Cookie:
                // We opened the connection and the peer wants its cookie back: our hello body, then the cookie
                // body without its first 8 bytes.
                if (_helloBody is null)
                {
                    return Event(new HalyardControlEvent.Unhandled(
                        "a cookie arrived for a connection we never opened", datagram.ToArray()));
                }

                if (chunk.Body.Length < CookieHeaderLength)
                {
                    return Event(new HalyardControlEvent.Unhandled(
                        $"a cookie whose body is {chunk.Body.Length} bytes, too short to carry the "
                            + $"{CookieHeaderLength}-byte header the echo skips",
                        datagram.ToArray()));
                }

                return Datagrams(HalyardControlChunkCodec.Encode(
                    HalyardControlChunkType.HelloEcho,
                    DefaultFlags,
                    Concat(_helloBody, chunk.Body.Span[CookieHeaderLength..]),
                    (byte)_helloAddressing));

            case HalyardControlChunkType.Accept:
                if (chunk.Body.Length < 4)
                {
                    return Event(new HalyardControlEvent.Unhandled(
                        "an accept too short to carry a sequence and an acknowledgement", datagram.ToArray()));
                }

                _peerSequence = BinaryPrimitives.ReadUInt16BigEndian(chunk.Body.Span);
                _delivered = false;
                _sequence = BinaryPrimitives.ReadUInt16BigEndian(chunk.Body.Span[2..]);
                Phase = HalyardControlPhase.Connected;
                return Event(new HalyardControlEvent.ConnectionOpened(OpenedByPeer: false));

            case HalyardControlChunkType.Hello:
                // The peer is opening a connection. **[X]** Never observed: the cookie we send back mirrors the
                // console's own shape with fresh bytes where its cookie sat.
                _peerSequence = chunk.Body.Length >= 2
                    ? BinaryPrimitives.ReadUInt16BigEndian(chunk.Body.Span)
                    : (ushort)0;
                _delivered = false;
                return Datagrams(HalyardControlChunkCodec.Encode(
                    HalyardControlChunkType.Cookie, 0x00, PeerCookieBody(), chunk.WordCount));

            case HalyardControlChunkType.HelloEcho:
                // It returned our cookie; the connection is open with us as the responder.
                _sequence = BinaryPrimitives.ReadUInt16BigEndian(_random(2));
                Phase = HalyardControlPhase.Connected;
                return new HalyardControlAction(
                    [HalyardControlChunkCodec.Encode(
                        HalyardControlChunkType.Accept,
                        DefaultFlags,
                        Concat(SequencePair(_sequence, (ushort)(_peerSequence + 1)), CapabilityTail()),
                        chunk.WordCount)],
                    [new HalyardControlEvent.ConnectionOpened(OpenedByPeer: true)]);

            case HalyardControlChunkType.Data:
            case HalyardControlChunkType.DataRetransmit:
                return OnData(chunk);

            case HalyardControlChunkType.Ack:
            case HalyardControlChunkType.AckExtended:
                // This layer retransmits no data chunk, so an acknowledgement is only information.
                return HalyardControlAction.None;

            case HalyardControlChunkType.Close:
                Phase = HalyardControlPhase.Closed;
                return Event(new HalyardControlEvent.PeerClosed());

            default:
                return Event(new HalyardControlEvent.Unhandled(
                    $"chunk type {(byte)chunk.Type:X2}", datagram.ToArray()));
        }
    }

    /// <summary>
    /// Delivers a payload chunk and acknowledges it. Every payload chunk is acknowledged, since the console
    /// retransmits until it is; each sequence is delivered once.
    /// </summary>
    private HalyardControlAction OnData(HalyardControlChunk chunk)
    {
        // A retransmission carries a six-byte header between the sequence and the payload. **[X]** The bytes
        // are unexplained (the first two are constant, 0x8a04; the rest vary with the attempt); the length
        // is [W].
        int headerLength = chunk.Type == HalyardControlChunkType.DataRetransmit
            ? SequenceLength + RetransmitHeaderLength
            : SequenceLength;

        if (chunk.Body.Length <= headerLength)
        {
            return HalyardControlAction.None;
        }

        ushort sequence = BinaryPrimitives.ReadUInt16BigEndian(chunk.Body.Span);

        // Signed difference, so the comparison holds across the 16-bit wrap.
        bool alreadyDelivered = _delivered && (short)(sequence - _peerSequence) <= 0;

        byte[] ack = HalyardControlChunkCodec.Encode(
            HalyardControlChunkType.Ack,
            DefaultFlags,
            SequencePair(_sequence, (ushort)((alreadyDelivered ? _peerSequence : sequence) + 1)),
            chunk.WordCount);

        if (alreadyDelivered)
        {
            return Datagrams(ack);
        }

        _peerSequence = sequence;
        _delivered = true;
        _inbound.AddRange(chunk.Body[headerLength..].ToArray());

        return new HalyardControlAction([ack], [new HalyardControlEvent.DataReceived([.. _inbound])]);
    }

    /// <summary>Discards the accumulated payload. Each <c>DataReceived</c> carries everything since the last
    /// call, so call this after taking a whole message.</summary>
    public void ClearInbound() => _inbound.Clear();

    // ---- wire helpers --------------------------------------------------------------------------

    // `tail` is empty for an Init (a zero tail on the wire); a CookieEcho passes the reflected peer endpoint.
    private byte[] Prelude(uint type, uint requestWord, uint token, ReadOnlyMemory<byte> tail = default)
        => new HalyardControlPrelude(
            type, _localHashedId, _peerHashedId, _tagPair, requestWord, token, tail).Serialize();

    private byte[] HelloBody(ushort sequence, ReadOnlySpan<byte> connectionTag)
    {
        byte[] body = new byte[2 + CapabilityBlock.Length + 4 + 2];
        BinaryPrimitives.WriteUInt16BigEndian(body, sequence);
        CapabilityBlock.CopyTo(body.AsSpan(2));
        connectionTag.CopyTo(body.AsSpan(2 + CapabilityBlock.Length));
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(2 + CapabilityBlock.Length + 4), WindowOrMtu);
        return body;
    }

    /// <summary>The capability block and window an accept carries after its sequence pair.</summary>
    private byte[] CapabilityTail() => [.. CapabilityBlock, .. _random(4), .. WindowBytes()];

    private static byte[] WindowBytes()
    {
        byte[] window = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(window, WindowOrMtu);
        return window;
    }

    /// <summary>
    /// The cookie we offer when the peer opens a connection, mirroring the console's own 42-byte shape: the
    /// fixed words it sends, then 24 bytes of ours to be handed back. <b>[X]</b>, see the Hello case.
    /// </summary>
    private byte[] PeerCookieBody()
        => [0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x81, 0x20, 0x00, 0x96,
            0x84, 0xD0, 0x00, 0x00, 0x00, 0x00, .. _random(24)];

    private static uint SwapHalves(uint value) => (value >> 16) | (value << 16);

    private static byte[] SequencePair(ushort sequence, ushort acknowledgement)
    {
        byte[] pair = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(pair, sequence);
        BinaryPrimitives.WriteUInt16BigEndian(pair.AsSpan(2), acknowledgement);
        return pair;
    }

    private static byte[] WithSequence(ushort sequence, ReadOnlySpan<byte> payload)
    {
        byte[] body = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(body, sequence);
        payload.CopyTo(body.AsSpan(2));
        return body;
    }

    private static byte[] Concat(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        byte[] joined = new byte[first.Length + second.Length];
        first.CopyTo(joined);
        second.CopyTo(joined.AsSpan(first.Length));
        return joined;
    }

    private static HalyardControlAction Datagrams(params byte[][] datagrams) => new(datagrams, []);

    private static HalyardControlAction Event(HalyardControlEvent raised) => new([], [raised]);
}
