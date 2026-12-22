using Ripcord.Cloud.Halyard;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Parsing the console's signaling out of the push channel, the inbound half of the WAN rendezvous.
///
/// <para>
/// The frames are synthetic and carry placeholder addresses; captured frames drive
/// <see cref="LiveSignalingVectorTests"/>. The envelope shape is as observed: push notification →
/// <c>sessionMessage.payload</c> → <c>ver=1.0, type=text, body=&lt;JSON&gt;</c> → <c>connRequest</c>.
/// </para>
/// </summary>
public class HalyardSignalingMessageTests
{
    private static string Frame(string fromPlatform, string innerBody, string dataType = "sessionMessage:created")
        => "{\"version\":\"2.1\",\"method\":3001,"
           + "\"dataType\":\"psn:sessionManager:sys:rps:" + dataType + "\","
           + "\"to\":{\"accountId\":1,\"onlineId\":\"tester\",\"platform\":[\"REMOTE_PLAY\"]},"
           + "\"body\":{\"data\":{"
           + "\"customProperties\":{\"from\":{\"accountId\":\"1\",\"platform\":\"" + fromPlatform + "\"}},"
           + "\"sessionId\":\"00000000-0000-0000-0000-000000000000\","
           + "\"sessionMessage\":{\"channel\":\"remote_play:1\","
           + "\"payload\":\"ver=1.0, type=text, body=" + innerBody + "\"}}}}";

    // Inner bodies are written with \" so the payload value, once the frame is parsed as JSON, contains a JSON
    // document: the double nesting the wire uses. Addresses are placeholders (TEST-NET / RFC 1918); the
    // skey/hashedId are arbitrary valid-length base64.
    private static string ConsoleOffer => Frame("PROSPERO",
        "{\\\"action\\\":\\\"OFFER\\\",\\\"reqId\\\":1,\\\"error\\\":0,\\\"connRequest\\\":{\\\"sid\\\":16531,\\\"peerSid\\\":0,"
        + "\\\"skey\\\":\\\"3DlNoSVIIrMt0LZJUsljaQ==\\\",\\\"natType\\\":2,\\\"candidate\\\":["
        + "{\\\"type\\\":\\\"STATIC\\\",\\\"addr\\\":\\\"203.0.113.7\\\",\\\"mappedAddr\\\":\\\"0.0.0.0\\\",\\\"port\\\":9303,\\\"mappedPort\\\":0},"
        + "{\\\"type\\\":\\\"LOCAL\\\",\\\"addr\\\":\\\"192.168.1.50\\\",\\\"mappedAddr\\\":\\\"0.0.0.0\\\",\\\"port\\\":9303,\\\"mappedPort\\\":0}],"
        + "\\\"defaultRouteMacAddr\\\":\\\"00:11:22:33:44:55\\\","
        + "\\\"localPeerAddr\\\":{\\\"accountId\\\":\\\"1\\\",\\\"platform\\\":\\\"PROSPERO\\\"},"
        + "\\\"localHashedId\\\":\\\"kZ4dwoBU+W1wDpBeejemC+lZ1Eo=\\\"}}");

    [Fact]
    public void ParsesTheConsolesOfferAndItsCandidates()
    {
        HalyardSignalingMessage? msg = HalyardSignalingMessage.TryParse(ConsoleOffer);

        Assert.NotNull(msg);
        Assert.Equal("OFFER", msg!.Action);
        Assert.Equal(1, msg.ReqId);
        Assert.Equal("PROSPERO", msg.FromPlatform);
        Assert.True(msg.IsConsoleOffer);

        Assert.Collection(msg.Candidates,
            c => { Assert.Equal("STATIC", c.Type); Assert.Equal("203.0.113.7", c.Address); Assert.Equal(9303, c.Port); },
            c => { Assert.Equal("LOCAL", c.Type); Assert.Equal("192.168.1.50", c.Address); Assert.Equal(9303, c.Port); });
    }

    [Fact]
    public void RecoversTheSkeyAndHashedId()
    {
        // These are populated in the console's OFFER (16B / 20B), unlike the zeros our own OFFER sends.
        HalyardSignalingMessage msg = HalyardSignalingMessage.TryParse(ConsoleOffer)!;

        Assert.NotNull(msg.SessionKey);
        Assert.Equal(16, msg.SessionKey!.Length);
        Assert.NotNull(msg.LocalHashedId);
        Assert.Equal(20, msg.LocalHashedId!.Length);
    }

    [Fact]
    public void OurOwnEchoedOfferIsNotMistakenForTheConsoles()
    {
        // The push channel notifies us of our own posted messages too. They are not the console's candidates.
        string ownOffer = ConsoleOffer.Replace("\"platform\":\"PROSPERO\"", "\"platform\":\"REMOTE_PLAY\"");

        HalyardSignalingMessage msg = HalyardSignalingMessage.TryParse(ownOffer)!;

        Assert.Equal("REMOTE_PLAY", msg.FromPlatform);
        Assert.False(msg.IsConsoleOffer);
    }

    [Fact]
    public void ResultAcknowledgementHasNoCandidates()
    {
        string result = Frame("PROSPERO",
            "{\\\"action\\\":\\\"RESULT\\\",\\\"reqId\\\":1,\\\"error\\\":0,\\\"connRequest\\\":{}}");

        HalyardSignalingMessage msg = HalyardSignalingMessage.TryParse(result)!;

        Assert.Equal("RESULT", msg.Action);
        Assert.Empty(msg.Candidates);
        Assert.False(msg.IsConsoleOffer);
    }

    [Theory]
    [InlineData("members:created")]
    [InlineData("customData1:updated")]
    [InlineData("remotePlaySession:created")]
    public void NonSignalingNotificationsAreNotSignalingMessages(string dataType)
    {
        // Most push frames are presence/membership notifications. They parse to null without throwing.
        string frame = Frame("PROSPERO", "{}", dataType);

        Assert.Null(HalyardSignalingMessage.TryParse(frame));
    }

    [Fact]
    public void StunCandidateFromPs4IsParsed()
    {
        // The PS4 OFFER also advertises a STUN candidate; an unfamiliar or extra type comes through.
        string ps4 = Frame("PS4",
            "{\\\"action\\\":\\\"OFFER\\\",\\\"reqId\\\":1,\\\"error\\\":0,\\\"connRequest\\\":{\\\"sid\\\":1,\\\"peerSid\\\":0,"
            + "\\\"skey\\\":\\\"3DlNoSVIIrMt0LZJUsljaQ==\\\",\\\"natType\\\":2,\\\"candidate\\\":["
            + "{\\\"type\\\":\\\"STUN\\\",\\\"addr\\\":\\\"203.0.113.9\\\",\\\"mappedAddr\\\":\\\"0.0.0.0\\\",\\\"port\\\":1029,\\\"mappedPort\\\":0}],"
            + "\\\"localHashedId\\\":\\\"kZ4dwoBU+W1wDpBeejemC+lZ1Eo=\\\"}}");

        HalyardSignalingMessage msg = HalyardSignalingMessage.TryParse(ps4)!;

        HalyardSignalingCandidate stun = Assert.Single(msg.Candidates);
        Assert.Equal("STUN", stun.Type);
        Assert.Equal(1029, stun.Port);
    }

    [Fact]
    public void ConsoleAccept_WithTheVendorsMalformedLocalPeerAddr_IsStillParsed()
    {
        // The console's ACCEPT carries `"localPeerAddr":,`, a key with no value, which is not valid JSON. It
        // must still parse: a discarded ACCEPT is never acknowledged, and the console ends the pairing with a
        // TERMINATE. Ripcord writes the same malformation when it sends an ACCEPT.
        string accept = Frame("PROSPERO",
            "{\\\"action\\\":\\\"ACCEPT\\\",\\\"reqId\\\":14,\\\"error\\\":0,\\\"connRequest\\\":{\\\"sid\\\":24043,"
            + "\\\"peerSid\\\":1,\\\"skey\\\":\\\"3DlNoSVIIrMt0LZJUsljaQ==\\\",\\\"natType\\\":0,\\\"candidate\\\":["
            + "{\\\"type\\\":\\\"LOCAL\\\",\\\"addr\\\":\\\"198.51.100.7\\\",\\\"mappedAddr\\\":\\\"198.51.100.9\\\","
            + "\\\"port\\\":60473,\\\"mappedPort\\\":9303}],\\\"defaultRouteMacAddr\\\":\\\"\\\","
            + "\\\"localPeerAddr\\\":,\\\"localHashedId\\\":\\\"\\\"}}");

        HalyardSignalingMessage msg = HalyardSignalingMessage.TryParse(accept)!;

        Assert.NotNull(msg);
        Assert.Equal("ACCEPT", msg.Action);
        Assert.Equal(14, msg.ReqId);
        Assert.Equal(24043, msg.Sid);
        Assert.Equal(1, msg.PeerSid);
        Assert.Equal(60473, Assert.Single(msg.Candidates).Port);
    }

    [Fact]
    public void ConsoleAccept_ExpectsAResult_AndAnAckDoesNot()
    {
        // The vendor client acknowledges the console's ACCEPT every time, and never a RESULT.
        string accept = Frame("PROSPERO",
            "{\\\"action\\\":\\\"ACCEPT\\\",\\\"reqId\\\":14,\\\"error\\\":0,\\\"connRequest\\\":{\\\"sid\\\":24043,"
            + "\\\"peerSid\\\":1,\\\"localPeerAddr\\\":,\\\"localHashedId\\\":\\\"\\\"}}");
        string result = Frame("PROSPERO",
            "{\\\"action\\\":\\\"RESULT\\\",\\\"reqId\\\":2,\\\"error\\\":0,\\\"connRequest\\\":{}}");
        string ourOwn = Frame("REMOTE_PLAY",
            "{\\\"action\\\":\\\"ACCEPT\\\",\\\"reqId\\\":2,\\\"error\\\":0,\\\"connRequest\\\":{}}");

        Assert.True(HalyardSignalingMessage.TryParse(accept)!.ExpectsResult);
        Assert.False(HalyardSignalingMessage.TryParse(result)!.ExpectsResult);
        Assert.False(HalyardSignalingMessage.TryParse(ourOwn)!.ExpectsResult);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"dataType\":\"psn:sessionManager:sys:rps:sessionMessage:created\"}")]
    // Well-formed JSON with an element of the wrong kind: TryParse returns null and does not throw.
    [InlineData("[1,2,3]")]
    [InlineData("{\"dataType\":\"psn:sessionManager:sys:rps:sessionMessage:created\",\"body\":[]}")]
    [InlineData("{\"dataType\":\"psn:sessionManager:sys:rps:sessionMessage:created\",\"body\":{\"data\":{\"sessionMessage\":{\"channel\":\"remote_play:1\",\"payload\":42}}}}")]
    public void MalformedOrIncompleteFramesReturnNull(string frame)
        => Assert.Null(HalyardSignalingMessage.TryParse(frame));
}
