using Ripcord.Core;
using Ripcord.Core.Discovery;
using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using AccountConsole = Ripcord.Presentation.Accounts.CloudConsole;
using Ripcord.Presentation.Threading;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>Reachability probing and the rest-settle watch, against a fake probe and recorded delays.</summary>
public class ConsoleReachabilityMonitorTests
{
    private static PairedConsole Console(string host, string platform = "Ps5") =>
        new(Id: host, Name: "PlayStation 5", Host: host, Platform: platform, CredentialBlob: "");

    private static PairedConsole CloudConsole(string host, string cloudId) =>
        Console(host) with { CloudDeviceId = cloudId };

    /// <summary>The account's console list: each id remote-play enabled, under a name nobody's console reports.</summary>
    private static Task<IReadOnlyList<AccountConsole>> Listed(params string[] ids) =>
        Task.FromResult<IReadOnlyList<AccountConsole>>(
            [.. ids.Select(id => new AccountConsole(id, "listed-" + id, RemotePlayEnabled: true, CanWakeRemotely: true))]);

    // ---- a console whose DHCP lease moved it -------------------------------------------------------
    //
    // The address stored at pairing is a lease, not an identity.

    private static DiscoveredConsole Discovered(string hostId, string ip, bool awake = true) =>
        new(hostId, "PS5-8A2F", ConsolePlatform.Halyard, IPAddress.Parse(ip), awake, DiscoveryTransport.LanBroadcast);

    private static PairedConsole WithHostId(string host, string hostId) =>
        Console(host) with { HostId = hostId };

    // ---- silence is not an answer ------------------------------------------------------------------
    //
    // One lost probe datagram must not report a powered-on console as unreachable.

    [Fact]
    public async Task AProbeThatIsLostOnce_DoesNotCondemnAConsoleThatIsThere()
    {
        // The first ask is lost, and the console is awake.
        var probe = new FakeProbe().Answers("10.0.0.5", null, true);
        var card = new ConsoleCardViewModel(Console("10.0.0.5"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(probe);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);
    }

    [Fact]
    public async Task AConsoleThatAnswers_IsNotAskedTwice()
    {
        // An answer of either kind is final, so the common case costs one datagram per console.
        var probe = new FakeProbe().Answers("10.0.0.5", true);
        var card = new ConsoleCardViewModel(Console("10.0.0.5"), new ImmediateUiDispatcher());

        await new ConsoleReachabilityMonitor(probe)
            .RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Single(probe.Probed);
    }

    [Fact]
    public async Task SustainedSilence_StillLandsOnOffline_AndIsBounded()
    {
        // The retry must not turn a genuinely absent console into an unbounded wait.
        var probe = new FakeProbe().Answers("10.0.0.5", (bool?)null);
        var card = new ConsoleCardViewModel(Console("10.0.0.5"), new ImmediateUiDispatcher());

        await new ConsoleReachabilityMonitor(probe)
            .RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
        Assert.Equal(ConsoleReachabilityMonitor.DefaultSilenceRetries + 1, probe.Probed.Count);
    }

    [Fact]
    public async Task AnUnreachableConsole_IsDimmedButStillOfferedToTheUser()
    {
        // Silence may dim the action. It may not take the action away.
        var card = new ConsoleCardViewModel(Console("10.0.0.5"), new ImmediateUiDispatcher());

        await new ConsoleReachabilityMonitor(new FakeProbe().Answers("10.0.0.5", (bool?)null))
            .RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
        Assert.False(card.State.IsReachable);
        Assert.Equal(ActionGlyph.Play, card.State.ActionGlyph);
    }

    // ---- a console paired from another network: no host id until discovery sees it ----------------

    private static PairedConsole PairedFromAway(string? homeAddress = "") =>
        new(Id: "duid-lr", Name: "PlayStation 5", Host: homeAddress ?? "", Platform: "Ps5", CredentialBlob: "")
        {
            ReportedName = "PS5-8A2F",
            CloudDeviceId = "duid-lr",
        };

    [Fact]
    public async Task AConsolePairedFromAway_LearnsItsHostIdTheFirstTimeDiscoverySeesItByName()
    {
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(PairedFromAway("10.0.0.5"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                [Discovered("host-abc", "10.0.0.7")]),
            addressChanged: moved => saved = moved);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);
        Assert.Equal("host-abc", saved?.HostId);
        Assert.Equal("10.0.0.7", saved?.Host);
        Assert.Equal("duid-lr", saved?.Id);
    }

    [Fact]
    public async Task AConsolePairedFromAway_LearnsItsHostIdWhenItAnswersAtItsHomeAddress()
    {
        // The away record holds the console's home address, so at home it answers there with no relocation.
        PairedConsole? saved = null;
        int broadcasts = 0;
        var card = new ConsoleCardViewModel(PairedFromAway("10.0.0.5"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", true, true),
            rediscover: _ =>
            {
                broadcasts++;
                return Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>([Discovered("host-abc", "10.0.0.5")]);
            },
            addressChanged: learned => saved = learned);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);
        Assert.Equal("host-abc", card.Console.HostId);
        Assert.Equal("host-abc", saved?.HostId);
        Assert.Equal("10.0.0.5", saved?.Host);

        // Once learned, an answer costs no broadcast.
        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);
        Assert.Equal(1, broadcasts);
    }

    [Fact]
    public async Task AnAnsweringConsole_TakesNoHostIdFromAConsoleOfItsNameElsewhere()
    {
        // The name match is only trusted at the address that just answered.
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(PairedFromAway("10.0.0.5"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", true),
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>([Discovered("host-abc", "10.0.0.9")]),
            addressChanged: learned => saved = learned);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);
        Assert.Null(card.Console.HostId);
        Assert.Null(saved);
    }

    [Fact]
    public async Task AConsoleWithAHostId_CostsNoBroadcastWhenItAnswers()
    {
        int broadcasts = 0;
        var card = new ConsoleCardViewModel(WithHostId("10.0.0.5", "host-abc"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", true),
            rediscover: _ =>
            {
                broadcasts++;
                return Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>([]);
            });

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(0, broadcasts);
    }

    [Fact]
    public async Task TwoConsolesOfThatName_TeachItNothing()
    {
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(PairedFromAway("10.0.0.5"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                [Discovered("host-abc", "10.0.0.7"), Discovered("host-def", "10.0.0.8")]),
            addressChanged: moved => saved = moved);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Null(saved);
        Assert.Null(card.Console.HostId);
    }

    [Fact]
    public async Task AConsoleThatMoved_IsFoundByHostIdAndFollowed()
    {
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(WithHostId("10.0.0.5", "host-abc"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                [Discovered("host-abc", "10.0.0.99")]),
            addressChanged: moved => saved = moved);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);

        // Followed in the card and persisted, so later connects do not use the stale address.
        Assert.Equal("10.0.0.99", card.Console.Host);
        Assert.Equal("10.0.0.99", saved?.Host);
        Assert.Equal("host-abc", saved?.HostId);
    }

    [Fact]
    public async Task AMovedConsoleInStandby_IsFollowedAndStillReadsAsResting()
    {
        var card = new ConsoleCardViewModel(WithHostId("10.0.0.5", "host-abc"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                [Discovered("host-abc", "10.0.0.99", awake: false)]));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Resting, card.Reachability);
        Assert.Equal("10.0.0.99", card.Console.Host);
    }

    [Fact]
    public async Task ADifferentConsoleAnsweringTheBroadcast_IsNotMistakenForOurs()
    {
        // Matched on host-id only: adopting a stranger's address would point our credential at another console.
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(WithHostId("10.0.0.5", "host-abc"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                [Discovered("host-somebody-else", "10.0.0.99")]),
            addressChanged: moved => saved = moved);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
        Assert.Equal("10.0.0.5", card.Console.Host);
        Assert.Null(saved);
    }

    [Fact]
    public async Task AConsolePairedByTypedAddress_CannotBeFollowed()
    {
        // No host-id, so there is nothing to match on.
        var asked = false;
        var card = Card("10.0.0.5");
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            rediscover: _ =>
            {
                asked = true;
                return Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>([]);
            });

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
        Assert.False(asked);
    }

    [Fact]
    public async Task RelocationIsTriedBeforeTheAccount_SoALocalConsoleStaysLocal()
    {
        // A console that merely moved is still on this network and must not be routed through the cloud.
        var askedAccount = false;
        var card = new ConsoleCardViewModel(
            WithHostId("10.0.0.5", "host-abc") with { CloudDeviceId = "duid-1" },
            new ImmediateUiDispatcher());

        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ =>
            {
                askedAccount = true;
                return Listed("duid-1");
            },
            rediscover: _ => Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                [Discovered("host-abc", "10.0.0.99")]));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);
        Assert.False(askedAccount);
    }

    [Fact]
    public async Task SeveralSilentConsoles_ShareOneBroadcast()
    {
        var sweeps = 0;
        var first = new ConsoleCardViewModel(WithHostId("10.0.0.5", "host-a"), new ImmediateUiDispatcher());
        var second = new ConsoleCardViewModel(WithHostId("10.0.0.6", "host-b"), new ImmediateUiDispatcher());

        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null).Answers("10.0.0.6", (bool?)null),
            rediscover: _ =>
            {
                Interlocked.Increment(ref sweeps);
                return Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>(
                    [Discovered("host-a", "10.0.0.98"), Discovered("host-b", "10.0.0.99")]);
            });

        await monitor.RefreshAsync([first, second], restRequestedId: null, CancellationToken.None);

        Assert.Equal("10.0.0.98", first.Console.Host);
        Assert.Equal("10.0.0.99", second.Console.Host);
        Assert.Equal(1, sweeps);
    }

    // ---- silence means "offline" only on this network ---------------------------------------------

    [Fact]
    public async Task AConsoleThatIsSilentButListedByTheAccount_IsAwayNotOffline()
    {
        // A discovery probe cannot leave the subnet, so silence from a console elsewhere says nothing about it.
        var card = new ConsoleCardViewModel(CloudConsole("10.0.0.5", "duid-1"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Listed("duid-1"));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Away, card.Reachability);
        Assert.True(card.State.IsReachable);
    }

    [Fact]
    public async Task AConsoleTheAccountDoesNotList_StaysOffline()
    {
        // Listed for the account but not this console: it really is unreachable.
        var card = new ConsoleCardViewModel(CloudConsole("10.0.0.5", "duid-1"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Listed("duid-other"));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
        Assert.False(card.State.IsReachable);
    }

    // ---- linking a console to the account, and home-only (docs/console-flow.md) -------------------

    private static PairedConsole Reporting(string host, string reportedName) =>
        Console(host) with { ReportedName = reportedName };

    [Fact]
    public async Task ACodePairedConsoleTheAccountListsByName_IsLinkedSavedAndAway()
    {
        // Silent, it is matched to the account's list by the name it reports, and the link is kept.
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(Reporting("10.0.0.5", "Living room"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Task.FromResult<IReadOnlyList<AccountConsole>>(
                [new AccountConsole("duid-9", "Living room", RemotePlayEnabled: true, CanWakeRemotely: true)]),
            linked: c => saved = c);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Away, card.Reachability);
        Assert.Equal("duid-9", card.Console.CloudDeviceId);
        Assert.Equal("duid-9", saved?.CloudDeviceId);
    }

    [Fact]
    public async Task TwoListedConsolesWithItsName_LinkNothing()
    {
        // An ambiguous name links nothing: a wrong link would send this console's connect to another.
        PairedConsole? saved = null;
        var card = new ConsoleCardViewModel(Reporting("10.0.0.5", "PS5"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Task.FromResult<IReadOnlyList<AccountConsole>>(
            [
                new AccountConsole("duid-1", "PS5", RemotePlayEnabled: true, CanWakeRemotely: true),
                new AccountConsole("duid-2", "PS5", RemotePlayEnabled: true, CanWakeRemotely: true),
            ]),
            linked: c => saved = c);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
        Assert.Null(card.Console.CloudDeviceId);
        Assert.Null(saved);
    }

    [Fact]
    public async Task AListedConsoleWithRemotePlayOff_IsNotAway()
    {
        var card = new ConsoleCardViewModel(CloudConsole("10.0.0.5", "duid-1"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Task.FromResult<IReadOnlyList<AccountConsole>>(
                [new AccountConsole("duid-1", "listed", RemotePlayEnabled: false, CanWakeRemotely: true)]));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
    }

    [Theory]
    // Signed in: a PS4 is never on the account's list, and the account route is still tried for it.
    [InlineData("Ps4", null, true, ConsoleReachability.Away)]
    [InlineData("Ps5", null, true, ConsoleReachability.HomeOnly)]
    [InlineData("Ps5", "duid-9", true, ConsoleReachability.HomeOnly)]
    // Signed out: what the account could reach says so; a console paired by code does not.
    [InlineData("Ps4", null, false, ConsoleReachability.NeedsSignIn)]
    [InlineData("Ps5", "duid-9", false, ConsoleReachability.NeedsSignIn)]
    [InlineData("Ps5", null, false, ConsoleReachability.HomeOnly)]
    public async Task AwayFromItsNetwork_TheCardSaysWhatSigningInWouldChange(
        string platform, string? cloudId, bool signedIn, ConsoleReachability expected)
    {
        var card = new ConsoleCardViewModel(
            Console("10.0.0.5", platform) with { CloudDeviceId = cloudId }, new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Listed(),
            isOnThisNetwork: _ => false,
            signedIn: () => signedIn);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(expected, card.Reachability);
        if (expected == ConsoleReachability.NeedsSignIn)
        {
            Assert.Equal(Ripcord.Presentation.Resources.Strings.Console_NeedsSignIn, card.State.StatusLabel);
            Assert.False(card.State.IsReachable);
        }
    }

    [Fact]
    public async Task AwayFromItsNetwork_APs4TheAccountCannotWake_IsHomeOnly()
    {
        var card = new ConsoleCardViewModel(
            Console("10.0.0.5", "Ps4") with { AccountCannotWake = true }, new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Listed(),
            isOnThisNetwork: _ => false,
            signedIn: () => true);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.HomeOnly, card.Reachability);
    }

    [Fact]
    public async Task AwayFromItsNetwork_AConsoleNothingReaches_IsHomeOnly()
    {
        // Not "Offline": this PC isn't on the console's network, so its silence says nothing about its power.
        var card = Card("10.0.0.5");
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Listed(),
            isOnThisNetwork: _ => false);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.HomeOnly, card.Reachability);
        Assert.False(card.State.IsReachable);
        Assert.Equal(StatusTone.Neutral, card.State.StatusTone);
    }

    [Fact]
    public async Task OnItsNetwork_SilenceIsStillOffline()
    {
        var card = Card("10.0.0.5");
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            isOnThisNetwork: _ => true);

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
    }

    [Fact]
    public async Task AConsoleThatAnswersLocally_NeverCostsAnAccountCall()
    {
        // Everything on this network answers, so the list is never fetched.
        var asked = 0;
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", true).Answers("10.0.0.6", false),
            accountConsoles: _ =>
            {
                asked++;
                return Listed();
            });

        await monitor.RefreshAsync(
            [Card("10.0.0.5"), Card("10.0.0.6")], restRequestedId: null, CancellationToken.None);

        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task SeveralSilentConsoles_ShareOneAccountCall()
    {
        // One call for the list, not one per card.
        var asked = 0;
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null).Answers("10.0.0.6", (bool?)null),
            accountConsoles: _ =>
            {
                Interlocked.Increment(ref asked);
                return Listed("duid-1", "duid-2");
            });

        var first = new ConsoleCardViewModel(CloudConsole("10.0.0.5", "duid-1"), new ImmediateUiDispatcher());
        var second = new ConsoleCardViewModel(CloudConsole("10.0.0.6", "duid-2"), new ImmediateUiDispatcher());

        await monitor.RefreshAsync([first, second], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Away, first.Reachability);
        Assert.Equal(ConsoleReachability.Away, second.Reachability);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task WhenAskingTheAccountFails_TheConsoleIsOfflineRatherThanAnError()
    {
        // A status dot is not worth surfacing an error over.
        var card = new ConsoleCardViewModel(CloudConsole("10.0.0.5", "duid-1"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            new FakeProbe().Answers("10.0.0.5", (bool?)null),
            accountConsoles: _ => Task.FromException<IReadOnlyList<AccountConsole>>(
                new InvalidOperationException("the account service is unreachable")));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
    }

    [Fact]
    public async Task WithNoAccountTier_SilenceIsOfflineExactlyAsBefore()
    {
        var card = new ConsoleCardViewModel(CloudConsole("10.0.0.5", "duid-1"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(new FakeProbe().Answers("10.0.0.5", (bool?)null));

        await monitor.RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Offline, card.Reachability);
    }

    private static ConsoleCardViewModel Card(string host, string platform = "Ps5")
        => new(Console(host, platform), new ImmediateUiDispatcher());

    /// <summary>A probe with a scripted answer per host, and optional gates to control ordering.</summary>
    private sealed class FakeProbe : IConsoleReachabilityProbe
    {
        private readonly Dictionary<string, Queue<bool?>> _answers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TaskCompletionSource> _gates = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Probed { get; } = [];

        public Func<PairedConsole, Exception?>? Throws { get; set; }

        /// <summary>Queue the answers this host will give, in order. The last one repeats.</summary>
        public FakeProbe Answers(string host, params bool?[] answers)
        {
            // Fail loudly rather than binding a bare null to the array and silently scripting nothing.
            ArgumentNullException.ThrowIfNull(answers);
            _answers[host] = new Queue<bool?>(answers);
            return this;
        }

        /// <summary>Make this host's probe block until <see cref="Release"/>.</summary>
        public FakeProbe Gate(string host)
        {
            _gates[host] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return this;
        }

        public void Release(string host) => _gates[host].TrySetResult();

        public async Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken)
        {
            lock (Probed)
            {
                Probed.Add(console.Host);
            }

            if (Throws?.Invoke(console) is { } ex)
            {
                throw ex;
            }

            if (_gates.TryGetValue(console.Host, out TaskCompletionSource? gate))
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!_answers.TryGetValue(console.Host, out Queue<bool?>? queue) || queue.Count == 0)
            {
                return null;
            }

            return queue.Count == 1 ? queue.Peek() : queue.Dequeue();
        }
    }

    /// <summary>Records the delays asked for and completes them instantly, so the budget is testable in microseconds.</summary>
    private sealed class RecordingDelay
    {
        public List<TimeSpan> Requested { get; } = [];

        public Task Delay(TimeSpan span, CancellationToken cancellationToken)
        {
            Requested.Add(span);
            return cancellationToken.IsCancellationRequested
                ? Task.FromCanceled(cancellationToken)
                : Task.CompletedTask;
        }
    }

    private static ConsoleReachabilityMonitor NewMonitor(
        FakeProbe probe, RecordingDelay? delay = null, int? maxChecks = null)
        => new(probe, (delay ?? new RecordingDelay()).Delay, restSettleMaxChecks: maxChecks);

    // ---- single probe classification -------------------------------------------------------------

    [Theory]
    [InlineData(true, ConsoleReachability.Online)]
    [InlineData(false, ConsoleReachability.Resting)]
    [InlineData(null, ConsoleReachability.Offline)]
    public async Task Probe_ClassifiesTheAnswer(bool? awake, ConsoleReachability expected)
    {
        var probe = new FakeProbe().Answers("10.0.0.7", awake);
        var card = Card("10.0.0.7");

        await NewMonitor(probe).RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(expected, card.Reachability);
    }

    [Fact]
    public async Task Probe_ThatThrows_LeavesTheCardCheckingRatherThanClaimingOffline()
    {
        // A probe that threw has told us nothing.
        var probe = new FakeProbe { Throws = _ => new OperationCanceledException() };
        var card = Card("10.0.0.7");

        await NewMonitor(probe).RefreshAsync([card], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Checking, card.Reachability);
    }

    [Fact]
    public async Task Probe_UsesTheConsolesOwnRecord_SoFamilyIsPreserved()
    {
        // A PS4 answers on a different port and version, so the probe needs the record, not just an address.
        var probe = new FakeProbe().Answers("10.0.0.9", true);
        var ps4 = Card("10.0.0.9", platform: "Ps4");

        await NewMonitor(probe).RefreshAsync([ps4], restRequestedId: null, CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, ps4.Reachability);
    }

    // ---- concurrency ----------------------------------------------------------------------------

    [Fact]
    public async Task Probes_RunConcurrently_SoOneSlowConsoleDoesNotDelayTheOthers()
    {
        // (bool?)null, not a bare null: a bare null binds to the params array, not to one element.
        var probe = new FakeProbe().Answers("slow", (bool?)null).Answers("fast", true).Gate("slow");
        var slow = Card("slow");
        var fast = Card("fast");

        Task refresh = NewMonitor(probe).RefreshAsync([slow, fast], null, CancellationToken.None);

        // The fast console has already resolved while the slow one is still outstanding.
        Assert.Equal(ConsoleReachability.Online, fast.Reachability);
        Assert.Equal(ConsoleReachability.Checking, slow.Reachability);
        Assert.False(refresh.IsCompleted);

        probe.Release("slow");
        await refresh;

        Assert.Equal(ConsoleReachability.Offline, slow.Reachability);
    }

    [Fact]
    public async Task Cancellation_LeavesRowsAlone_RatherThanResolvingOntoARebuiltList()
    {
        var probe = new FakeProbe().Answers("10.0.0.7", true).Gate("10.0.0.7");
        var card = Card("10.0.0.7");
        using var cts = new CancellationTokenSource();

        Task refresh = NewMonitor(probe).RefreshAsync([card], null, cts.Token);
        cts.Cancel();
        probe.Release("10.0.0.7");
        await refresh;

        Assert.Equal(ConsoleReachability.Checking, card.Reachability);
    }

    // ---- the rest-settle watch ------------------------------------------------------------------

    [Fact]
    public async Task RestWatch_FollowsTheConsoleById_NotEveryConsoleWithoutAnAddress()
    {
        // Two consoles added from away: neither has an address, so only the id tells them apart.
        var probe = new FakeProbe().Answers(string.Empty, false, false);
        var rested = new ConsoleCardViewModel(Console(string.Empty) with { Id = "duid-1" }, new ImmediateUiDispatcher());
        var other = new ConsoleCardViewModel(Console(string.Empty) with { Id = "duid-2" }, new ImmediateUiDispatcher());
        var delay = new RecordingDelay();

        await NewMonitor(probe, delay).RefreshAsync([rested, other], "DUID-1", CancellationToken.None);

        // One watch, one wait: the other card was probed once, at once.
        Assert.Single(delay.Requested);
        Assert.Equal(ConsoleReachability.Resting, rested.Reachability);
    }

    [Fact]
    public async Task RestWatch_ShowsTheTransitionImmediately()
    {
        // Before any delay elapses: the user has just asked for rest and the card must say so at once.
        var probe = new FakeProbe().Answers("10.0.0.7", true).Gate("10.0.0.7");
        var card = Card("10.0.0.7");

        Task refresh = NewMonitor(probe).RefreshAsync([card], "10.0.0.7", CancellationToken.None);
        Assert.Equal(ConsoleReachability.PreparingForRest, card.Reachability);

        probe.Release("10.0.0.7");
        await refresh;
    }

    [Fact]
    public async Task RestWatch_SettlesEarlyAndStopsProbing_OnTheFirstStandbyAnswer()
    {
        var probe = new FakeProbe().Answers("10.0.0.7", false);
        var delay = new RecordingDelay();
        var card = Card("10.0.0.7");

        await NewMonitor(probe, delay).RefreshAsync([card], "10.0.0.7", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Resting, card.Reachability);
        Assert.Single(probe.Probed);          // stopped early rather than burning the budget
        Assert.Single(delay.Requested);
    }

    [Fact]
    public async Task RestWatch_KeepsWaitingWhileTheConsoleStillAnswersAwake()
    {
        // Online mid-transition means it has not gone down yet, not that rest failed.
        var probe = new FakeProbe().Answers("10.0.0.7", true, true, false);
        var card = Card("10.0.0.7");

        await NewMonitor(probe).RefreshAsync([card], "10.0.0.7", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Resting, card.Reachability);
        Assert.Equal(3, probe.Probed.Count);
    }

    [Fact]
    public async Task RestWatch_TreatsATransientNoReplyAsStillSettling()
    {
        // A bare no-reply can be a momentary gap mid-transition, so it must not end the watch with "Offline".
        var probe = new FakeProbe().Answers("10.0.0.7", null, false);
        var card = Card("10.0.0.7");

        await NewMonitor(probe).RefreshAsync([card], "10.0.0.7", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Resting, card.Reachability);
    }

    [Fact]
    public async Task RestWatch_BudgetExhausted_ReportsTheLastThingItActuallySaw()
    {
        // The console never rested, so the last observed state wins.
        var probe = new FakeProbe().Answers("10.0.0.7", true);
        var delay = new RecordingDelay();
        var card = Card("10.0.0.7");

        await NewMonitor(probe, delay).RefreshAsync([card], "10.0.0.7", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Online, card.Reachability);
        Assert.Equal(ConsoleReachabilityMonitor.DefaultRestSettleMaxChecks, probe.Probed.Count);
        Assert.All(delay.Requested, d => Assert.Equal(ConsoleReachabilityMonitor.DefaultRestSettleInterval, d));
    }

    [Fact]
    public async Task RestWatch_OfAConsoleReachedThroughTheAccount_EndsAsAway_NotOffline()
    {
        // It never answers here: it is on another network. The account still lists it.
        var probe = new FakeProbe();
        var card = new ConsoleCardViewModel(CloudConsole("10.0.0.7", "duid-1"), new ImmediateUiDispatcher());
        var monitor = new ConsoleReachabilityMonitor(
            probe, new RecordingDelay().Delay, accountConsoles: _ => Listed("duid-1"), restSettleMaxChecks: 2);

        await monitor.RefreshAsync([card], "10.0.0.7", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Away, card.Reachability);
    }

    [Fact]
    public async Task RestWatch_IsBounded_SoItCanNeverBecomeABackgroundPoll()
    {
        var probe = new FakeProbe().Answers("10.0.0.7", true);
        var delay = new RecordingDelay();

        await NewMonitor(probe, delay, maxChecks: 3)
            .RefreshAsync([Card("10.0.0.7")], "10.0.0.7", CancellationToken.None);

        Assert.Equal(3, delay.Requested.Count);
    }

    [Fact]
    public async Task RestWatch_AppliesOnlyToTheRestRequestedConsole()
    {
        var probe = new FakeProbe().Answers("rested", false).Answers("other", true);
        var delay = new RecordingDelay();
        var rested = Card("rested");
        var other = Card("other");

        await NewMonitor(probe, delay).RefreshAsync([rested, other], "rested", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Resting, rested.Reachability);
        Assert.Equal(ConsoleReachability.Online, other.Reachability);

        // Exactly one delay: the watched console's. The other took the single-probe path.
        Assert.Single(delay.Requested);
    }

    [Fact]
    public async Task RestWatch_MatchesTheHostCaseInsensitively()
    {
        var probe = new FakeProbe().Answers("Console.Local", false);
        var card = Card("Console.Local");

        await NewMonitor(probe).RefreshAsync([card], "console.local", CancellationToken.None);

        Assert.Equal(ConsoleReachability.Resting, card.Reachability);
    }

    [Fact]
    public async Task Refresh_WithNoConsoles_IsANoOp()
    {
        var probe = new FakeProbe();
        await NewMonitor(probe).RefreshAsync([], null, CancellationToken.None);
        Assert.Empty(probe.Probed);
    }

    [Fact]
    public void Constructor_RejectsANullProbe()
        => Assert.Throws<ArgumentNullException>(() => new ConsoleReachabilityMonitor(null!));
}
