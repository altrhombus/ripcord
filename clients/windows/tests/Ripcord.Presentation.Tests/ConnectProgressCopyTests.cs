using Ripcord.Presentation.Resources;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// The account route's progress, in plain words. The lines here are the route's own, as written to the pairing
/// trace on hardware (2026-12-17, with addresses and ids replaced), so a change of wording there that breaks a
/// match fails here.
/// </summary>
public class ConnectProgressCopyTests
{
    public static TheoryData<string, string> Milestones => new()
    {
        { "connect command sent (data1/data2)", Strings.ConnectProgress_Asked },
        { "console joined the session", Strings.ConnectProgress_Answered },
        { "the console never joined the session", Strings.ConnectProgress_NoAnswer },
        { "negotiation answered (OFFER, ACCEPT peerSid=1); every console message is acked as it arrives", Strings.ConnectProgress_Securing },
        { "registered on the session's association", Strings.ConnectProgress_ConsoleGettingReady },
        { "media connection negotiated (peerSid=1, console 192.0.2.10:9297)", Strings.ConnectProgress_StartingStream },
    };

    [Theory]
    [MemberData(nameof(Milestones))]
    public void AnAccountConnectsMilestones_AreSaidInPlainWords(string line, string expected)
        => Assert.Equal(expected, ConnectProgressCopy.ForPlayer(line));

    [Theory]
    [InlineData("account route entered")]
    [InlineData("control association opened (after our OFFER, before our ACCEPT)")]
    [InlineData("acked the console's ACCEPT (reqId 4)")]
    [InlineData("push frame sessionMessage:created: OUR session")]
    [InlineData("acked the console's OFFER (reqId 1)")]
    [InlineData("session created: <id:1>")]
    [InlineData("our reflexive address is 192.0.2.1:3414 (for local port 54446), and the NAT maps consistently")]
    public void TheProtocolsOwnNarration_StaysOffTheScreen(string line)
        => Assert.Null(ConnectProgressCopy.ForPlayer(line));

    [Fact]
    public void ALineAlreadyWrittenForAPerson_IsShownAsItIs()
        => Assert.Equal(Strings.Session_FinishingPairing, ConnectProgressCopy.ForPlayer(Strings.Session_FinishingPairing));
}
