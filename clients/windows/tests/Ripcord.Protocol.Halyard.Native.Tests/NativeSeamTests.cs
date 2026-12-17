using System.Net;
using System.Text;
using Ripcord.Core.Discovery;
using Ripcord.Core.Reactive;
using Ripcord.Presentation.Halyard;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// Seam 1 on the Rust engine (discovery, reachability, the LAN wake) against the engine's scripted consoles on
/// loopback. Nothing leaves the machine.
/// </summary>
public class NativeSeamTests
{
    [Fact]
    public void TheEngineLoadsAndAgreesWithTheBindings()
    {
        Assert.True(NativeEngine.IsAvailable(out string? reason), reason);
        Assert.Empty(NativeEngine.Mismatches());
        Assert.StartsWith($"the Rust engine, ABI {NativeEngine.ExpectedApiVersion}", NativeEngine.Describe());
    }

    /// <summary>The engine's ports are the vendor's, as the managed profiles carry them.</summary>
    [Fact]
    public void TheEnginesPortsAreTheProfiles()
    {
        foreach ((bool isPs5, HalyardDiscoveryProfile profile) in new[] { (true, HalyardDiscoveryProfile.Ps5), (false, HalyardDiscoveryProfile.Ps4) })
        {
            NativeDiscoveryCodec.Search(isPs5, out int searchPort);
            byte[]? wake = NativeDiscoveryCodec.Wake(isPs5, "1a2b3c4d"u8, out int wakePort, out int sourcePort);
            Assert.NotNull(wake);
            Assert.Equal(profile.DiscoveryPort, searchPort);
            Assert.Equal(profile.DiscoveryPort, wakePort);
            Assert.Equal(profile.WakeSourcePort, sourcePort);
        }
    }

    [Fact]
    public async Task TheScannerFindsEachFamilyAsItIs()
    {
        using var lan = new ScriptedLan(ps5Awake: true, ps4Awake: false);
        List<DiscoveredConsole> found = await Collect(new NativeConsoleScanner(lan.Endpoints));

        Assert.Equal(2, found.Count);
        DiscoveredConsole ps5 = found.Single(c => c.Platform == Core.ConsolePlatform.Halyard);
        DiscoveredConsole ps4 = found.Single(c => c.Platform == Core.ConsolePlatform.HalyardLegacy);
        Assert.Equal(("SCRIPTED-PS5", "Scripted PS5", true, "09000000"), (ps5.Id, ps5.DisplayName, ps5.IsAwake, ps5.SystemVersion));
        Assert.False(ps4.IsAwake);
        Assert.Equal(IPAddress.Loopback, ps5.IpAddress);
        Assert.Equal(DiscoveryTransport.LanBroadcast, ps5.DiscoveryTransport);
        // A window sends its SRCH up to three times (HalyardSearchClient.SendsPerWindow); any one may be lost.
        Assert.InRange(lan.Ps5.ReadWhen(r => r.Probes >= 3).Probes, 1, 3);
        Assert.InRange(lan.Ps4.ReadWhen(r => r.Probes >= 3).Probes, 1, 3);
    }

    [Fact]
    public async Task OneSilentFamilyStillLeavesTheOther()
    {
        using var lan = new ScriptedLan(ps4Answers: false);
        List<DiscoveredConsole> found = await Collect(new NativeConsoleScanner(lan.Endpoints));
        Assert.Equal("SCRIPTED-PS5", Assert.Single(found).Id);
    }

    [Fact]
    public async Task ReachabilityIsAwakeRestingOrSilent()
    {
        using var lan = new ScriptedLan(ps5Awake: true, ps4Awake: false);
        var probe = new NativeReachabilityProbe(lan.Endpoints);
        Assert.True(await probe.ProbeAsync(ScriptedLan.Paired("Ps5"), CancellationToken.None));
        Assert.False(await probe.ProbeAsync(ScriptedLan.Paired("Ps4"), CancellationToken.None));

        using var silent = new ScriptedLan(ps5Answers: false);
        Assert.Null(await new NativeReachabilityProbe(silent.Endpoints).ProbeAsync(ScriptedLan.Paired("Ps5"), CancellationToken.None));
        Assert.Null(await probe.ProbeAsync(ScriptedLan.Paired("Ps5") with { Host = "not an address" }, CancellationToken.None));
    }

    [Fact]
    public async Task ARestingConsoleIsWokenWithTheEnginesWakeup()
    {
        using var lan = new ScriptedLan(ps5Awake: false);
        var lines = new List<string>();
        ConsoleWakeOutcome outcome = await new NativeConsoleWakeCoordinator(ScriptedLan.Protector, endpoints: lan.Endpoints)
            .EnsureAwakeAsync(ScriptedLan.Paired("Ps5"), new SyncProgress(lines.Add), CancellationToken.None);

        Assert.Equal(ConsoleWakeOutcome.Woken, outcome);
        Assert.Equal(["Waking your console…"], lines);
        ScriptedDiscoveryConsole.Report report = lan.Ps5.Read();
        Assert.Equal(1, report.Wakes);
        string wake = Encoding.ASCII.GetString(report.LastWake);
        Assert.Equal(
            "WAKEUP * HTTP/1.1\nclient-type:vr\nauth-type:R\nmodel:w\napp-type:r\nuser-credential:439041101\n"
            + "device-discovery-protocol-version:00030010\n",
            wake);
    }

    [Fact]
    public async Task AnAwakeConsoleIsNotWokenAndAMissingCredentialIsUnknown()
    {
        using var lan = new ScriptedLan(ps5Awake: true);
        var waker = new NativeConsoleWakeCoordinator(ScriptedLan.Protector, endpoints: lan.Endpoints);
        Assert.Equal(ConsoleWakeOutcome.AlreadyAwake, await waker.EnsureAwakeAsync(ScriptedLan.Paired("Ps5"), null, CancellationToken.None));
        Assert.Equal(
            ConsoleWakeOutcome.Unknown,
            await waker.EnsureAwakeAsync(ScriptedLan.Paired("Ps5", registrationKey: "not hex!"), null, CancellationToken.None));
        Assert.Equal(0, lan.Ps5.Read().Wakes);

        using var silent = new ScriptedLan(ps5Answers: false);
        Assert.Equal(
            ConsoleWakeOutcome.Unknown,
            await new NativeConsoleWakeCoordinator(ScriptedLan.Protector, endpoints: silent.Endpoints)
                .EnsureAwakeAsync(ScriptedLan.Paired("Ps5"), null, CancellationToken.None));
        Assert.Equal(0, silent.Ps5.Read().Wakes);
    }

    [Theory]
    [InlineData("rust", true, true)]
    [InlineData("RUST", true, true)]
    [InlineData("native", true, true)]
    [InlineData("rust", false, false)]
    [InlineData(null, true, true)]
    [InlineData("", true, true)]
    [InlineData(null, false, false)]
    [InlineData("managed", true, false)]
    [InlineData("MANAGED", true, false)]
    [InlineData("rusty", true, true)]
    public void TheSwitchPicksTheEngineOnce(string? setting, bool available, bool expected)
    {
        var trace = new List<string>();
        int asked = 0;
        bool rust = HalyardEngineSwitch.UseRust(
            setting,
            () =>
            {
                asked++;
                return available ? null : "the library did not load";
            },
            trace.Add);
        Assert.Equal(expected, rust);
        Assert.True(asked <= 1);
        Assert.Contains(trace, line => line.StartsWith("engine: ", StringComparison.Ordinal));
        if (expected is false && available is false)
        {
            Assert.Contains(trace, line => line.Contains("the library did not load", StringComparison.Ordinal));
        }
    }

    internal static async Task<List<DiscoveredConsole>> Collect(Presentation.Pairing.IConsoleScanner scanner)
    {
        var found = new List<DiscoveredConsole>();
        var done = new TaskCompletionSource();
        using IDisposable subscription = scanner.Scan(TimeSpan.FromMilliseconds(500), CancellationToken.None).Subscribe(
            new AnonymousObserver<DiscoveredConsole>(
                console =>
                {
                    lock (found)
                    {
                        found.Add(console);
                    }
                },
                ex => done.TrySetException(ex),
                () => done.TrySetResult()));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return found;
    }

    internal sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
