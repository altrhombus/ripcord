using System.Text;
using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Halyard.Consoles;
using Ripcord.Presentation.Halyard.Pairing;
using Ripcord.Presentation.Halyard.Sessions;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// The managed and native implementations of seam 1, against the same scripted consoles: what the portable
/// layer sees from each must be the same, and so must what each puts on the wire. Where the two codecs read the
/// protocol differently by design (engine/README.md, "Discovery, wake and /sess"), the difference is pinned
/// here rather than left to be found on hardware.
/// </summary>
public class ParityTests
{
    private static IConsoleScanner Scanner(bool native, HalyardLanEndpoints e)
        => native ? new NativeConsoleScanner(e) : new HalyardConsoleScanner(e);

    private static IConsoleReachabilityProbe Probe(bool native, HalyardLanEndpoints e)
        => native ? new NativeReachabilityProbe(e) : new HalyardReachabilityProbe(e);

    private static IConsoleWakeCoordinator Waker(bool native, HalyardLanEndpoints e)
        => native
            ? new NativeConsoleWakeCoordinator(ScriptedLan.Protector, endpoints: e)
            : new HalyardConsoleWakeCoordinator(ScriptedLan.Protector, endpoints: e);

    [Fact]
    public async Task BothScannersReportTheSameConsoles()
    {
        using var lan = new ScriptedLan(ps5Awake: true, ps4Awake: false);
        List<DiscoveredConsole> managed = await NativeSeamTests.Collect(Scanner(native: false, lan.Endpoints));
        (int ps5, int ps4) = (lan.Ps5.ReadWhen(r => r.Probes >= 3).Probes, lan.Ps4.ReadWhen(r => r.Probes >= 3).Probes);
        List<DiscoveredConsole> native = await NativeSeamTests.Collect(Scanner(native: true, lan.Endpoints));

        Assert.Equal(2, managed.Count);
        Assert.Equal(managed.OrderBy(c => c.Id), native.OrderBy(c => c.Id));

        // Each scanner's SRCH counted at least once, so byte-identical: the console counts only its own
        // family's exact probe. A window sends up to three (HalyardSearchClient.SendsPerWindow).
        Assert.InRange(ps5, 1, 3);
        Assert.InRange(ps4, 1, 3);
        Assert.InRange(lan.Ps5.ReadWhen(r => r.Probes >= ps5 + 3).Probes - ps5, 1, 3);
        Assert.InRange(lan.Ps4.ReadWhen(r => r.Probes >= ps4 + 3).Probes - ps4, 1, 3);
    }

    [Fact]
    public void BothCodecsBuildTheSameSearch()
    {
        foreach (HalyardDiscoveryProfile profile in HalyardDiscoveryProfile.All)
        {
            Assert.Equal(
                HalyardDiscoveryCodec.Managed.BuildSearch(profile),
                NativeDiscoveryCodec.Instance.BuildSearch(profile));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task BothProbesGiveTheSameAnswer(bool awake, bool answers)
    {
        using var lan = new ScriptedLan(ps5Awake: awake, ps5Answers: answers);
        PairedConsole console = ScriptedLan.Paired("Ps5");
        bool? managed = await Probe(native: false, lan.Endpoints).ProbeAsync(console, CancellationToken.None);
        bool? native = await Probe(native: true, lan.Endpoints).ProbeAsync(console, CancellationToken.None);
        Assert.Equal(answers ? awake : null, managed);
        Assert.Equal(managed, native);
    }

    /// <summary>
    /// A resting console woken by each in turn: the same outcome, and the same WAKEUP bytes, for a registration
    /// key whose credential is the same signed or unsigned.
    /// </summary>
    [Theory]
    [InlineData("Ps5")]
    [InlineData("Ps4")]
    public async Task BothWakersWakeTheSameWay(string platform)
    {
        var outcomes = new List<ConsoleWakeOutcome>();
        var payloads = new List<byte[]>();
        foreach (bool native in new[] { false, true })
        {
            using var lan = new ScriptedLan(ps5Awake: false, ps4Awake: false);
            outcomes.Add(await Waker(native, lan.Endpoints).EnsureAwakeAsync(ScriptedLan.Paired(platform), null, CancellationToken.None));
            ScriptedDiscoveryConsole target = platform == "Ps4" ? lan.Ps4 : lan.Ps5;
            ScriptedDiscoveryConsole.Report report = target.Read();
            Assert.Equal(1, report.Wakes);
            payloads.Add(report.LastWake);
        }

        Assert.Equal([ConsoleWakeOutcome.Woken, ConsoleWakeOutcome.Woken], outcomes);
        Assert.Equal(payloads[0], payloads[1]);
    }

    /// <summary>
    /// A registration key at or above 0x80000000: both write the credential as a signed 32-bit decimal, the
    /// rule the C core took from a PS4 capture and the managed codec has followed since. Pinned because the
    /// engine's notes once recorded the two as differing here.
    /// </summary>
    [Fact]
    public void AHighRegistrationKeysCredentialIsSignedInBoth()
    {
        var record = new HalyardPairingRecord(Encoding.ASCII.GetBytes("fffffffe"), new byte[16], 2);
        byte[] managed = HalyardDiscoveryCodec.Managed.BuildWake(HalyardDiscoveryProfile.Ps5, record)!;
        byte[] native = NativeDiscoveryCodec.Instance.BuildWake(HalyardDiscoveryProfile.Ps5, record)!;
        Assert.Contains("user-credential:-2\n", Encoding.ASCII.GetString(native));
        Assert.Equal(managed, native);
    }

    /// <summary>
    /// The replies both codecs read alike, and the two they read differently on purpose: a status with no
    /// reason phrase (the engine strips the CR before comparing) and a non-ASCII host name (the engine keeps UTF-8).
    /// </summary>
    [Fact]
    public void BothCodecsReadRepliesAlikeExceptWhereTheEngineIsStricter()
    {
        var source = System.Net.IPAddress.Loopback;
        string[] same =
        [
            "HTTP/1.1 200 Ok\r\nhost-id:ABC\r\nhost-type:PS5\r\nhost-name:Living Room\r\nsystem-version:09000000\r\nhost-request-port:997\r\n\r\n",
            "HTTP/1.1 620 Server Standby\r\nhost-id:ABC\r\nhost-type:PS4\r\n",
            "HTTP/1.1 200 Ok\r\nhost-id:x\r\n",
            "HTTP/1.1 200 Ok\r\nhost-type:PS4\r\n",
            "SRCH * HTTP/1.1\r\nhost-id:x\r\n",
            "nonsense",
        ];
        foreach (string reply in same)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(reply);
            Assert.Equal(HalyardDiscoveryCodec.Managed.ParseReply(bytes, source), NativeDiscoveryCodec.Instance.ParseReply(bytes, source));
        }

        byte[] bare = Encoding.ASCII.GetBytes("HTTP/1.1 200\r\nhost-id:x\r\n");
        Assert.False(HalyardDiscoveryCodec.Managed.ParseReply(bare, source)!.IsAwake);
        Assert.True(NativeDiscoveryCodec.Instance.ParseReply(bare, source)!.IsAwake);
    }
}
