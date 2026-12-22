using System.Buffers.Binary;
using System.Text;
using Ripcord.Protocol.Halyard.Common.Control;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The control association's state machine. It has no I/O, so every test is synchronous, and the random
/// source is an injected counter, so the emitted bytes are predictable.
/// </summary>
public class HalyardControlAssociationTests
{
    private static readonly byte[] OurId = [.. Enumerable.Range(1, 20).Select(i => (byte)i)];
    private static readonly byte[] PeerId = [.. Enumerable.Range(101, 20).Select(i => (byte)i)];

    /// <summary>Deterministic "random": a counter.</summary>
    private static Func<int, byte[]> Counter()
    {
        byte next = 0x40;
        return count => [.. Enumerable.Range(0, count).Select(_ => next++)];
    }

    /// <summary>The console endpoint these tests pretend to be talking to.</summary>
    private static readonly byte[] PeerAddress = [192, 0, 2, 104];
    private const ushort PeerPort = 9303;

    private static HalyardControlAssociation New()
        => new(OurId, PeerId, PeerAddress, PeerPort, Counter());

    private static HalyardControlPrelude ParsePrelude(byte[] datagram)
    {
        Assert.True(HalyardControlPrelude.TryParse(datagram, out HalyardControlPrelude prelude));
        return prelude;
    }

    private static HalyardControlChunk ParseChunk(byte[] datagram)
        => Assert.Single(HalyardControlChunkCodec.ReadAll(datagram));

    private static byte[] PeerInit(uint tagPair, uint token)
        => new HalyardControlPrelude(
            HalyardControlPrelude.Init, PeerId, OurId, tagPair, RequestWord: 0x19, Token: token,
            Tail: ReadOnlyMemory<byte>.Empty).Serialize();

    private static byte[] PeerEcho(uint tagPair, uint token)
        => new HalyardControlPrelude(
            HalyardControlPrelude.CookieEcho, PeerId, OurId, tagPair, RequestWord: 0, Token: token,
            Tail: ReadOnlyMemory<byte>.Empty).Serialize();

    // ---- the prelude, as initiator --------------------------------------------------------------

    [Fact]
    public void Open_AnnouncesUsWithTheInitiatorsRequestWord()
    {
        HalyardControlAssociation association = New();

        HalyardControlPrelude init = ParsePrelude(Assert.Single(association.Open().Send));

        Assert.Equal(HalyardControlPrelude.Init, init.Type);
        Assert.Equal(OurId, init.SenderId.ToArray());
        Assert.Equal(PeerId, init.PeerId.ToArray());
        // 0x40 is what a same-LAN vendor client sends; a WAN one sends 0x19 and what selects it is [X].
        Assert.Equal(0x40u, init.RequestWord);
        Assert.NotEqual(0u, init.Token);
        Assert.Equal(HalyardControlPhase.Handshaking, association.Phase);
    }

    [Fact]
    public void AsInitiator_TheAnswerToOurInitIsEchoed_AndTheHandshakeSettlesOnTheirEcho()
    {
        HalyardControlAssociation association = New();
        HalyardControlPrelude ours = ParsePrelude(Assert.Single(association.Open().Send));

        // The peer answers ours: same tag pair, halves exchanged.
        HalyardControlAction answered = association.OnDatagram(
            PeerInit(SwapHalves(ours.TagPair), token: 0xAABBCCDD));

        HalyardControlPrelude echo = ParsePrelude(Assert.Single(answered.Send));
        Assert.Equal(HalyardControlPrelude.CookieEcho, echo.Type);
        Assert.Equal(0xAABBCCDDu, echo.Token);          // their token, returned
        Assert.Empty(answered.Events);                   // not established until they echo too

        HalyardControlAction settled = association.OnDatagram(PeerEcho(ours.TagPair, ours.Token));

        Assert.IsType<HalyardControlEvent.PreludeEstablished>(Assert.Single(settled.Events));
        Assert.Equal(HalyardControlPhase.Established, association.Phase);
    }

    // ---- the prelude, as responder --------------------------------------------------------------

    [Fact]
    public void AsResponder_WeAnswerWithTheTagPairExchangedAndAZeroRequestWord()
    {
        // The two roles differ in exactly these two fields. A wrongly-shaped answer is ignored, not refused.
        HalyardControlAssociation association = New();

        HalyardControlAction action = association.OnDatagram(PeerInit(0x00017777, token: 0x11223344));

        Assert.Equal(2, action.Send.Count);

        HalyardControlPrelude answer = ParsePrelude(action.Send[0]);
        Assert.Equal(HalyardControlPrelude.Init, answer.Type);
        Assert.Equal(0x77770001u, answer.TagPair);
        Assert.Equal(0u, answer.RequestWord);
        Assert.Equal(OurId, answer.SenderId.ToArray());
    }

    [Fact]
    public void AsResponder_WeAlsoEchoTheirToken_BecauseBothSidesEcho()
    {
        // Answering with only an Init leaves the peer re-sending its own.
        HalyardControlAssociation association = New();

        HalyardControlAction action = association.OnDatagram(PeerInit(0x00017777, token: 0x11223344));

        HalyardControlPrelude echo = ParsePrelude(action.Send[1]);
        Assert.Equal(HalyardControlPrelude.CookieEcho, echo.Type);
        Assert.Equal(0x11223344u, echo.Token);
        Assert.Equal(0x77770001u, echo.TagPair);
    }

    [Fact]
    public void AsResponder_TheHandshakeSettlesWhenTheyEcho()
    {
        HalyardControlAssociation association = New();
        association.OnDatagram(PeerInit(0x00017777, token: 0x11223344));

        HalyardControlAction settled = association.OnDatagram(PeerEcho(0x00017777, token: 0));

        Assert.IsType<HalyardControlEvent.PreludeEstablished>(Assert.Single(settled.Events));
        Assert.Equal(HalyardControlPhase.Established, association.Phase);
    }

    [Fact]
    public void EitherRole_ReachesTheSamePlace()
    {
        // Which side opened is not a mode the type is built in.
        HalyardControlAssociation initiator = New();
        HalyardControlPrelude ours = ParsePrelude(Assert.Single(initiator.Open().Send));
        initiator.OnDatagram(PeerInit(SwapHalves(ours.TagPair), 0xAABBCCDD));
        initiator.OnDatagram(PeerEcho(ours.TagPair, ours.Token));

        HalyardControlAssociation responder = New();
        responder.OnDatagram(PeerInit(0x00017777, 0x11223344));
        responder.OnDatagram(PeerEcho(0x00017777, 0));

        Assert.Equal(HalyardControlPhase.Established, initiator.Phase);
        Assert.Equal(HalyardControlPhase.Established, responder.Phase);
    }

    [Fact]
    public void EveryPeerInit_IsEchoed_NotJustTheFirst()
    {
        // The peer probes every half second for as long as the association lives, each probe carrying a fresh
        // timestamp, and every one is answered. A console gives up after ten seconds on a client that echoes
        // once and goes quiet.
        HalyardControlAssociation association = New();
        association.OnDatagram(PeerInit(0x00017777, 0x11223344));

        HalyardControlAction again = association.OnDatagram(PeerInit(0x00017777, token: 0x11229999));

        HalyardControlPrelude echo = Assert.Single(
            again.Send.Select(ParsePrelude), p => p.Type == HalyardControlPrelude.CookieEcho);
        Assert.Equal(0x11229999u, echo.Token);   // the latest probe's timestamp, not the first
    }

    [Fact]
    public void AnEchoedProbe_DoesNotReopenTheAssociation()
    {
        // A probe is answered with an echo only, never a fresh Init.
        HalyardControlAssociation association = New();
        association.OnDatagram(PeerInit(0x00017777, 0x11223344));

        HalyardControlAction again = association.OnDatagram(PeerInit(0x00017777, 0x11229999));

        Assert.DoesNotContain(again.Send, d => ParsePrelude(d).Type == HalyardControlPrelude.Init);
    }

    // ---- the chunk layer -------------------------------------------------------------------------

    private static HalyardControlAssociation Established()
    {
        HalyardControlAssociation association = New();
        association.OnDatagram(PeerInit(0x00017777, 0x11223344));
        association.OnDatagram(PeerEcho(0x00017777, 0));
        return association;
    }

    [Fact]
    public void OpenConnection_SendsAHelloCarryingTheCapabilityBlockAndWindow()
    {
        HalyardControlAssociation association = Established();

        HalyardControlChunk hello = ParseChunk(Assert.Single(association.OpenConnection().Send));

        Assert.Equal(HalyardControlChunkType.Hello, hello.Type);
        Assert.Equal(new byte[] { 0x0B, 0x01, 0x01, 0x00, 0x01, 0x00 }, hello.Body[2..8].ToArray());
        Assert.Equal(0x0582, BinaryPrimitives.ReadUInt16BigEndian(hello.Body.Span[^2..]));
    }

    [Fact]
    public void OpenConnection_BeforeThePreludeIsEstablished_DoesNothing()
    {
        HalyardControlAssociation association = New();

        Assert.Empty(association.OpenConnection().Send);
    }

    [Fact]
    public void AsConnectionInitiator_TheCookiesEchoableRegionComesBackAppendedToTheHello()
    {
        HalyardControlAssociation association = Established();
        HalyardControlChunk hello = ParseChunk(Assert.Single(association.OpenConnection().Send));

        byte[] cookieBody = [.. Enumerable.Range(0, 42).Select(i => (byte)(0xE0 + i))];
        HalyardControlAction action = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Cookie, 0x00, cookieBody));

        HalyardControlChunk echo = ParseChunk(Assert.Single(action.Send));
        Assert.Equal(HalyardControlChunkType.HelloEcho, echo.Type);
        Assert.Equal(hello.Body.ToArray(), echo.Body[..hello.Body.Length].ToArray());
        // The cookie's first 8 bytes are a fixed header that is not returned: a 42-byte cookie body is
        // answered with 34 bytes, and a console rejects an echo that returns all 42.
        Assert.Equal(cookieBody[8..], echo.Body[hello.Body.Length..].ToArray());
    }

    [Fact]
    public void AsConnectionInitiator_AnAcceptOpensTheConnection()
    {
        HalyardControlAssociation association = Established();
        association.OpenConnection();

        byte[] accept = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(accept, 0xA65E);          // the peer's sequence
        BinaryPrimitives.WriteUInt16BigEndian(accept.AsSpan(2), 0x2BFA); // acking ours
        HalyardControlAction action = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Accept, 0x30, accept));

        var opened = Assert.IsType<HalyardControlEvent.ConnectionOpened>(Assert.Single(action.Events));
        Assert.False(opened.OpenedByPeer);
        Assert.Equal(HalyardControlPhase.Connected, association.Phase);
    }

    [Fact]
    public void AsConnectionResponder_AHelloIsAnsweredWithACookie_AndAnEchoOpensTheConnection()
    {
        // No capture shows this side of the chunk handshake, so this pins the shape we send without claiming
        // it is confirmed. See the [X] in the association.
        HalyardControlAssociation association = Established();

        byte[] peerHello = new byte[14];
        BinaryPrimitives.WriteUInt16BigEndian(peerHello, 0x1234);
        HalyardControlAction cookie = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Hello, 0x30, peerHello));

        Assert.Equal(HalyardControlChunkType.Cookie, ParseChunk(Assert.Single(cookie.Send)).Type);

        HalyardControlAction opened = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.HelloEcho, 0x30, peerHello));

        Assert.Equal(HalyardControlChunkType.Accept, ParseChunk(Assert.Single(opened.Send)).Type);
        var connection = Assert.IsType<HalyardControlEvent.ConnectionOpened>(Assert.Single(opened.Events));
        Assert.True(connection.OpenedByPeer);
        Assert.Equal(HalyardControlPhase.Connected, association.Phase);
    }

    [Fact]
    public void Send_PutsAnAcknowledgementInFrontOfTheDataInOneDatagram()
    {
        HalyardControlAssociation association = Connected();

        byte[] datagram = Assert.Single(association.Send("POST /x HTTP/1.1\r\n\r\n"u8.ToArray()).Send);

        List<HalyardControlChunk> chunks = HalyardControlChunkCodec.ReadAll(datagram);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(HalyardControlChunkType.Ack, chunks[0].Type);
        Assert.Equal(HalyardControlChunkType.Data, chunks[1].Type);
        Assert.Equal("POST /x HTTP/1.1\r\n\r\n", Encoding.ASCII.GetString(chunks[1].Body[2..].Span));
    }

    [Fact]
    public void Send_BeforeAConnectionIsOpen_DoesNothing()
    {
        Assert.Empty(Established().Send("POST /x"u8.ToArray()).Send);
    }

    [Fact]
    public void Data_AccumulatesAcrossChunks()
    {
        // A datagram boundary is not a message boundary.
        HalyardControlAssociation association = Connected();

        association.OnDatagram(DataChunk(1, "HTTP/1.1 200 OK\r\n"));
        HalyardControlAction second = association.OnDatagram(DataChunk(2, "Content-Length: 0\r\n\r\n"));

        var data = Assert.IsType<HalyardControlEvent.DataReceived>(Assert.Single(second.Events));
        Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", Encoding.ASCII.GetString(data.Payload));
    }

    [Fact]
    public void Close_EndsTheAssociation()
    {
        HalyardControlAssociation association = Connected();

        HalyardControlAction action = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Close, 0x00, new byte[8]));

        Assert.IsType<HalyardControlEvent.PeerClosed>(Assert.Single(action.Events));
        Assert.Equal(HalyardControlPhase.Closed, association.Phase);
    }

    [Fact]
    public void Acknowledgements_AreAcceptedSilently()
    {
        HalyardControlAssociation association = Connected();

        HalyardControlAction action = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Ack, 0x30, new byte[4]));

        Assert.Empty(action.Send);
        Assert.Empty(action.Events);
    }

    // ---- the diagnostic property -----------------------------------------------------------------

    [Fact]
    public void Rubbish_IsReportedRatherThanDropped()
    {
        // The event reports what the console sent, not only that nothing usable arrived.
        HalyardControlAssociation association = Established();

        HalyardControlAction action = association.OnDatagram([1, 2, 3, 4]);

        var unhandled = Assert.IsType<HalyardControlEvent.Unhandled>(Assert.Single(action.Events));
        Assert.Contains("neither a prelude nor", unhandled.Reason);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, unhandled.Datagram);
    }

    [Fact]
    public void ACookieForAConnectionWeNeverOpened_IsReported()
    {
        HalyardControlAssociation association = Established();

        HalyardControlAction action = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Cookie, 0x00, new byte[42]));

        var unhandled = Assert.IsType<HalyardControlEvent.Unhandled>(Assert.Single(action.Events));
        Assert.Contains("never opened", unhandled.Reason);
    }

    [Fact]
    public void OpenConnection_AddressedByPeerAddressOnly_SendsAHelloWithNoPortWords()
    {
        HalyardControlAssociation association = Established();

        byte[] wire = Assert.Single(
            association.OpenConnection(HalyardControlAddressing.PeerAddressOnly).Send);

        HalyardControlChunk hello = ParseChunk(wire);
        Assert.Equal(1, hello.WordCount);
        Assert.Equal(HalyardControlChunkType.Hello, hello.Type);

        // Only the addressing changes: the body is the same size as the paired shape's, and the chunk is
        // exactly the two dropped port words shorter.
        byte[] pairedWire = Assert.Single(
            Established().OpenConnection(HalyardControlAddressing.PortPair).Send);
        Assert.Equal(ParseChunk(pairedWire).Body.Length, hello.Body.Length);
        Assert.Equal(pairedWire.Length - 4, wire.Length);
    }

    [Fact]
    public void ReopenConnection_RepeatsTheAddressingOfTheHelloItRetransmits()
    {
        // A retransmission is addressed the same way as the hello it repeats.
        HalyardControlAssociation association = Established();
        byte[] first = Assert.Single(
            association.OpenConnection(HalyardControlAddressing.PeerAddressOnly).Send);

        byte[] again = Assert.Single(association.ReopenConnection().Send);

        Assert.Equal(first, again);
    }

    [Fact]
    public void AsConnectionInitiator_TheCookieEchoRepeatsTheHellosAddressing()
    {
        HalyardControlAssociation association = Established();
        association.OpenConnection(HalyardControlAddressing.PeerAddressOnly);

        HalyardControlAction action = association.OnDatagram(
            HalyardControlChunkCodec.Encode(HalyardControlChunkType.Cookie, 0x00, new byte[42]));

        HalyardControlChunk echo = ParseChunk(Assert.Single(action.Send));
        Assert.Equal(HalyardControlChunkType.HelloEcho, echo.Type);
        Assert.Equal(1, echo.WordCount);
    }

    [Fact]
    public void AsConnectionResponder_RepliesMirrorHowThePeerAddressedUs()
    {
        // The reply uses the shape the peer's hello arrived in.
        HalyardControlAssociation association = Established();

        HalyardControlAction action = association.OnDatagram(HalyardControlChunkCodec.Encode(
            HalyardControlChunkType.Hello, 0x30, new byte[14], wordCount: 1));

        HalyardControlChunk cookie = ParseChunk(Assert.Single(action.Send));
        Assert.Equal(HalyardControlChunkType.Cookie, cookie.Type);
        Assert.Equal(1, cookie.WordCount);
    }

    [Fact]
    public void OurEcho_ReflectsThePeersOwnEndpoint_RatherThanAZeroTail()
    {
        // The console validates the path from the echo: it learns which address it is reachable on. With
        // zeroes here the prelude still completes, and then every chunk sent is ignored.
        HalyardControlAssociation association = New();

        HalyardControlAction action = association.OnDatagram(PeerInit(0x00017777, 0x11223344));

        HalyardControlPrelude echo = Assert.Single(
            action.Send.Select(ParsePrelude), p => p.Type == HalyardControlPrelude.CookieEcho);

        Assert.Equal(
            HalyardControlPrelude.ReflectPeerEndpoint(PeerAddress, PeerPort, echo.TagPair),
            echo.Tail.ToArray());
        Assert.False(echo.Tail.ToArray().All(b => b == 0));
    }

    [Fact]
    public void OurInit_CarriesNoReflectedEndpoint()
    {
        // Only the echo reflects. An Init is sent before anything has been observed.
        HalyardControlAssociation association = New();

        HalyardControlPrelude init = ParsePrelude(Assert.Single(association.Open().Send));

        Assert.Equal(HalyardControlPrelude.Init, init.Type);
        Assert.True(init.Tail.ToArray().All(b => b == 0));
    }

    [Fact]
    public void APeerAddressThatIsNotIPv4_IsRefusedAtConstruction()
    {
        Assert.Throws<ArgumentException>(() => new HalyardControlAssociation(
            OurId, PeerId, new byte[16], PeerPort, Counter()));
    }

    // ---- helpers ---------------------------------------------------------------------------------

    [Fact]
    public void EachPayload_GetsItsOwnSequence()
    {
        // Each chunk on a connection must advance the sequence. If every chunk carries the sequence from the
        // console's accept, the console takes the first payload and discards the rest as duplicates:
        // request/response still works, and the persistent control channel silently vanishes.
        HalyardControlAssociation association = Connected();

        ushort SequenceOfPayload(HalyardControlAction action)
        {
            // The datagram is an acknowledgement chunk followed by the payload chunk.
            HalyardControlChunk data = HalyardControlChunkCodec.ReadAll(action.Send[0])
                .Single(c => c.Type == HalyardControlChunkType.Data);
            return BinaryPrimitives.ReadUInt16BigEndian(data.Body.Span);
        }

        ushort first = SequenceOfPayload(association.Send(new byte[] { 1 }));
        ushort second = SequenceOfPayload(association.Send(new byte[] { 2 }));
        ushort third = SequenceOfPayload(association.Send(new byte[] { 3 }));

        Assert.Equal((ushort)(first + 1), second);
        Assert.Equal((ushort)(first + 2), third);
    }

    private static HalyardControlAssociation Connected()
    {
        HalyardControlAssociation association = Established();
        association.OpenConnection();

        byte[] accept = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(accept, 0xA65E);
        BinaryPrimitives.WriteUInt16BigEndian(accept.AsSpan(2), 0x2BFA);
        association.OnDatagram(HalyardControlChunkCodec.Encode(HalyardControlChunkType.Accept, 0x30, accept));
        return association;
    }

    private static byte[] DataChunk(ushort sequence, string text)
    {
        byte[] body = new byte[2 + text.Length];
        BinaryPrimitives.WriteUInt16BigEndian(body, sequence);
        Encoding.ASCII.GetBytes(text).CopyTo(body, 2);
        return HalyardControlChunkCodec.Encode(HalyardControlChunkType.Data, 0x30, body);
    }

    private static uint SwapHalves(uint value) => (value >> 16) | (value << 16);
}
