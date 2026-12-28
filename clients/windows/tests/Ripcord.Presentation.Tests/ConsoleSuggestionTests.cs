using System.Net;
using Ripcord.Core;
using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Threading;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// Suggesting the account's consoles, and adding one with a press (docs/console-flow.md, "Your consoles appear
/// without asking"): which consoles are offered, how Add finds and pairs one, and what the suggestion shows.
/// </summary>
public class ConsoleSuggestionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 22, 0, 0, TimeSpan.Zero);

    private static CloudConsole Listed(string id, string name, string? platform = "PS5") =>
        new(id, name, RemotePlayEnabled: true, CanWakeRemotely: true, Platform: platform);

    private static PairedConsole Paired(string host, string? reportedName = null, string? cloudId = null) =>
        new(Id: host, Name: "PlayStation 5", Host: host, Platform: "Ps5", CredentialBlob: "")
        {
            ReportedName = reportedName,
            CloudDeviceId = cloudId,
        };

    private static DiscoveredConsole OnTheNetwork(string name, string ip, ConsolePlatform platform = ConsolePlatform.Halyard) =>
        new("host-" + name, name, platform, IPAddress.Parse(ip), IsAwake: true, DiscoveryTransport.LanBroadcast, "14.0");

    // ---- which consoles are suggested -------------------------------------------------------------

    [Fact]
    public void AConsoleTheAccountListsAndRipcordDoesNotHave_IsSuggested()
    {
        IReadOnlyList<CloudConsole> offered = ConsoleSuggestions.For(
            [Paired("10.0.0.5", "Den", "duid-den")], [Listed("duid-den", "Den"), Listed("duid-lr", "Living room")], []);

        Assert.Equal(["duid-lr"], offered.Select(c => c.Id));
    }

    [Fact]
    public void AConsoleAddedByCode_IsNotSuggestedBeforeItIsLinked()
    {
        // No account link yet, but it reports the listed name: the monitor links it the first time it's silent.
        IReadOnlyList<CloudConsole> offered = ConsoleSuggestions.For(
            [Paired("10.0.0.5", reportedName: "living ROOM")], [Listed("duid-lr", "Living room")], []);

        Assert.Empty(offered);
    }

    [Fact]
    public void ADismissedConsole_IsNotSuggested()
        => Assert.Empty(ConsoleSuggestions.For([], [Listed("duid-lr", "Living room")], ["DUID-LR"]));

    [Theory]
    [InlineData(null)]
    [InlineData("PS3")]
    public void AConsoleOfAFamilyRipcordDoesNotKnow_IsNotSuggested(string? platform)
        => Assert.Empty(ConsoleSuggestions.For([], [Listed("duid-x", "Other", platform)], []));

    [Fact]
    public void AConsolePairedFromAway_IsRecordedByItsAccountId_AtTheAddressItGaveForHome()
    {
        PairedConsole record = NewPairing.FromAccount(
            Listed("duid-lr", "Living room"), "192.168.1.20", ConsoleFamily.Ps5, "blob", Now);

        Assert.Equal("duid-lr", record.Id);
        Assert.Equal("duid-lr", record.CloudDeviceId);
        Assert.Equal("192.168.1.20", record.Host);
        Assert.Equal("Living room", record.ReportedName);
        Assert.Null(record.HostId);
        Assert.Equal(ConsoleFamily.Ps5.Key, record.Platform);
        Assert.Equal(Now, record.PairedUtc);
        Assert.Equal(string.Empty, NewPairing.FromAccount(Listed("d", "x"), null, ConsoleFamily.Ps5, "b", Now).Host);
    }

    // ---- adding one with a press -------------------------------------------------------------------

    private sealed class Scanner(params DiscoveredConsole[] found) : IConsoleScanner
    {
        public int Scans { get; private set; }

        public IObservable<DiscoveredConsole> Scan(TimeSpan window, CancellationToken cancellationToken)
        {
            Scans++;
            return new Replay(found);
        }

        private sealed class Replay(DiscoveredConsole[] found) : IObservable<DiscoveredConsole>
        {
            public IDisposable Subscribe(IObserver<DiscoveredConsole> observer)
            {
                foreach (DiscoveredConsole console in found)
                {
                    observer.OnNext(console);
                }

                observer.OnCompleted();
                return new Nothing();
            }
        }

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class Pairing : IAccountConsolePairing
    {
        public bool Available { get; init; } = true;

        public ConsoleRegistrationResult Result { get; init; } = new(true, null, [1, 2, 3, 4]);

        public AccountPairingRequest? Asked { get; private set; }

        public AccountPairingAvailability CheckAvailability(ConsoleFamily family)
            => new(Available, Available ? string.Empty : "This build can't pair through an account.");

        public Task<ConsoleRegistrationResult> PairAsync(AccountPairingRequest request, CancellationToken cancellationToken)
        {
            Asked = request;
            return Task.FromResult(Result);
        }
    }

    private static FakeAccountSession SignedIn() => new() { Current = new AccountIdentity("acct-1", "player", "GB") };

    private static AccountConsoleAdder Adder(
        IConsoleScanner scanner, IAccountConsolePairing pairing, IAccountSession account, IPairedConsoleStore store)
        => new(scanner, pairing, account, store, () => Now, scanWindow: TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task AddFindsTheConsoleOnThisNetwork_PairsItThroughTheAccount_AndStoresItWhole()
    {
        var pairing = new Pairing();
        var store = new InMemoryPairedConsoleStore();
        AccountConsoleAdder adder = Adder(new Scanner(OnTheNetwork("Living room", "10.0.0.7")), pairing, SignedIn(), store);

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        Assert.Equal(AccountAddResult.Added, outcome.Result);
        Assert.Equal(new AccountPairingRequest("10.0.0.7", "acct-1", "duid-lr", ConsoleFamily.Ps5), pairing.Asked);
        PairedConsole stored = Assert.Single(store.Load());
        Assert.Equal("host-Living room", stored.Id);
        Assert.Equal("10.0.0.7", stored.Host);
        Assert.Equal("Living room", stored.ReportedName);
        Assert.Equal("duid-lr", stored.CloudDeviceId);
        Assert.Equal(Now, stored.PairedUtc);
        Assert.Equal(stored, outcome.Console);
    }

    [Fact]
    public async Task AConsoleNotOnThisNetwork_IsAddedFromTheAccount_AndPairedByItsFirstPlay()
    {
        // docs/console-flow.md, step 4: pairing here would cost a session of its own, so nothing is sent. The card
        // is the account's entry, unpaired, and its first connect pairs and streams in one session.
        var pairing = new Pairing();
        var store = new InMemoryPairedConsoleStore();
        AccountConsoleAdder adder = Adder(new Scanner(OnTheNetwork("Den", "10.0.0.8")), pairing, SignedIn(), store);

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        Assert.Equal(AccountAddResult.Added, outcome.Result);
        Assert.Null(pairing.Asked);
        PairedConsole stored = Assert.Single(store.Load());
        Assert.Equal("duid-lr", stored.Id);
        Assert.Equal("duid-lr", stored.CloudDeviceId);
        Assert.Equal("Living room", stored.ReportedName);
        Assert.Equal(string.Empty, stored.Host);
        Assert.Equal(string.Empty, stored.StoredBlob);
        Assert.Null(stored.HostId);
        Assert.Equal(stored, outcome.Console);
    }

    [Fact]
    public async Task AddingFromAwayAConsoleAlreadyStored_KeepsItsCredentialAndNickname()
    {
        var existing = new PairedConsole("host-lr", "PlayStation 5", "10.0.0.7", "Ps5", "kept-blob")
        {
            HostId = "host-lr",
            CloudDeviceId = "duid-lr",
            Nickname = "Lounge",
        };
        var store = new InMemoryPairedConsoleStore([existing]);
        AccountConsoleAdder adder = Adder(new Scanner(), new Pairing(), SignedIn(), store);

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        Assert.Equal(AccountAddResult.Added, outcome.Result);
        PairedConsole stored = Assert.Single(store.Load());
        Assert.Equal("host-lr", stored.Id);
        Assert.Equal("kept-blob", stored.StoredBlob);
        Assert.Equal("Lounge", stored.Nickname);
        Assert.Equal(stored, outcome.Console);
    }

    [Fact]
    public async Task AddingOnThisNetworkAConsoleAlreadyStored_PairsItAgain_AndKeepsItsCard()
    {
        // A record from before the reported name was stored matches no account entry by name, so it is suggested.
        var existing = new PairedConsole("host-Living room", "PlayStation 5", "10.0.0.3", "Ps5", "old-blob")
        {
            Nickname = "Lounge",
            LastConnectedUtc = DateTimeOffset.UnixEpoch,
        };
        var store = new InMemoryPairedConsoleStore([existing]);
        AccountConsoleAdder adder = Adder(new Scanner(OnTheNetwork("Living room", "10.0.0.7")), new Pairing(), SignedIn(), store);

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        PairedConsole stored = Assert.Single(store.Load());
        Assert.Equal("Lounge", stored.Nickname);
        Assert.Equal(DateTimeOffset.UnixEpoch, stored.LastConnectedUtc);
        Assert.Equal("10.0.0.7", stored.Host);
        Assert.Equal("duid-lr", stored.CloudDeviceId);
        Assert.NotEqual("old-blob", stored.StoredBlob);
        Assert.Equal(stored, outcome.Console);
    }

    [Fact]
    public async Task ANameOnTheNetworkOfAnotherFamily_IsNotThisConsole()
    {
        var pairing = new Pairing();
        AccountConsoleAdder adder = Adder(
            new Scanner(OnTheNetwork("Living room", "10.0.0.7", ConsolePlatform.HalyardLegacy)),
            pairing, SignedIn(), new InMemoryPairedConsoleStore());

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        // Not this console on this network, so it is paired from away rather than at the other one's address.
        Assert.Equal(AccountAddResult.Added, outcome.Result);
        Assert.Null(pairing.Asked);
    }

    [Fact]
    public async Task SignedOut_ItAsksForASignInAndScansNothing()
    {
        var scanner = new Scanner(OnTheNetwork("Living room", "10.0.0.7"));
        AccountConsoleAdder adder = Adder(scanner, new Pairing(), new FakeAccountSession(), new InMemoryPairedConsoleStore());

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        Assert.Equal(AccountAddResult.NotSignedIn, outcome.Result);
        Assert.Equal(0, scanner.Scans);
    }

    [Fact]
    public async Task ABuildThatCannotPairThroughAnAccount_SaysWhy()
    {
        AccountConsoleAdder adder = Adder(
            new Scanner(), new Pairing { Available = false }, SignedIn(), new InMemoryPairedConsoleStore());

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        Assert.Equal(AccountAddResult.Unavailable, outcome.Result);
        Assert.Contains("can't pair", outcome.Message);
    }

    [Fact]
    public async Task APairingThatFails_StoresNothing()
    {
        var store = new InMemoryPairedConsoleStore();
        AccountConsoleAdder adder = Adder(
            new Scanner(OnTheNetwork("Living room", "10.0.0.7")),
            new Pairing { Result = new ConsoleRegistrationResult(false, "the console said no", null) },
            SignedIn(), store);

        AccountAddOutcome outcome = await adder.AddAsync(Listed("duid-lr", "Living room"), CancellationToken.None);

        Assert.Equal(AccountAddResult.Failed, outcome.Result);
        Assert.NotEmpty(outcome.Message);
        Assert.Empty(store.Load());
    }

    // ---- the suggestion itself ---------------------------------------------------------------------

    [Fact]
    public async Task ASuggestionThatAdds_HandsTheNewConsoleOn()
    {
        var store = new InMemoryPairedConsoleStore();
        var suggestion = new SuggestedConsoleViewModel(
            Listed("duid-lr", "Living room"),
            Adder(new Scanner(OnTheNetwork("Living room", "10.0.0.7")), new Pairing(), SignedIn(), store),
            new InMemorySettingsStore(),
            new ImmediateUiDispatcher());
        PairedConsole? added = null;
        suggestion.Added += c => added = c;

        Assert.Equal(Strings.Suggestion_Add, suggestion.State.ActionLabel);
        await suggestion.AddAsync();

        Assert.Equal("duid-lr", added?.CloudDeviceId);
        Assert.False(suggestion.State.IsAdding);
        Assert.False(suggestion.State.HasNote);
    }

    [Fact]
    public async Task ASuggestionThatCannotAdd_SaysWhyOnItself()
    {
        var suggestion = new SuggestedConsoleViewModel(
            Listed("duid-lr", "Living room"),
            Adder(
                new Scanner(OnTheNetwork("Living room", "10.0.0.7")),
                new Pairing { Result = new ConsoleRegistrationResult(false, null, null) },
                SignedIn(),
                new InMemoryPairedConsoleStore()),
            new InMemorySettingsStore(),
            new ImmediateUiDispatcher());
        var added = false;
        suggestion.Added += _ => added = true;

        await suggestion.AddAsync();

        Assert.False(added);
        Assert.True(suggestion.State.HasNote);
        Assert.Equal(FailureCopy.ForPairing(null).Message, suggestion.State.Note);
        Assert.True(suggestion.State.CanAdd);
    }

    [Fact]
    public async Task ASuggestionAddedWhileSignedOut_OffersSettingsForOnePress()
    {
        int opened = 0;
        var suggestion = new SuggestedConsoleViewModel(
            Listed("duid-lr", "Living room"),
            Adder(new Scanner(), new Pairing(), new FakeAccountSession(), new InMemoryPairedConsoleStore()),
            new InMemorySettingsStore(),
            new ImmediateUiDispatcher(),
            openAccountSettings: () => opened++);

        await suggestion.AddAsync();

        Assert.Equal(Strings.Suggestion_SignIn, suggestion.State.Note);
        Assert.Equal(Strings.Session_OpenSettings, suggestion.State.ActionLabel);
        Assert.Equal(0, opened);

        await suggestion.AddAsync();

        Assert.Equal(1, opened);
        Assert.Equal(Strings.Suggestion_Add, suggestion.State.ActionLabel);
        Assert.False(suggestion.State.HasNote);
    }

    [Fact]
    public void NotNow_IsRemembered_AndSaidOnce()
    {
        var settings = new InMemorySettingsStore();
        var suggestion = new SuggestedConsoleViewModel(
            Listed("duid-lr", "Living room"),
            Adder(new Scanner(), new Pairing(), SignedIn(), new InMemoryPairedConsoleStore()),
            settings,
            new ImmediateUiDispatcher());
        var dismissed = 0;
        suggestion.Dismissed += () => dismissed++;

        suggestion.NotNow();
        suggestion.NotNow();

        Assert.Equal(["duid-lr"], settings.Current.DismissedSuggestionIds());
        Assert.Equal(2, dismissed);
    }

    // ---- consoles on this network (docs/console-flow.md, step 1) ---------------------------------

    [Fact]
    public void AConsoleHereThatNobodyAddedOrListed_IsSuggested()
    {
        IReadOnlyList<DiscoveredConsole> offered = ConsoleSuggestions.OnThisNetwork(
            [], [OnTheNetwork("Den", "10.0.0.8", ConsolePlatform.HalyardLegacy)], [], []);

        Assert.Equal(["host-Den"], offered.Select(d => d.Id));
    }

    [Fact]
    public void AConsoleHereThatIsAdded_ByIdAddressOrName_IsNotSuggested()
    {
        PairedConsole byHostId = new("x", "PlayStation 5", "", "Ps5", "") { HostId = "host-A" };
        PairedConsole byAddress = Paired("10.0.0.2");
        PairedConsole byName = new("duid-c", "PlayStation 5", "", "Ps5", "") { ReportedName = "C" };

        IReadOnlyList<DiscoveredConsole> offered = ConsoleSuggestions.OnThisNetwork(
            [byHostId, byAddress, byName],
            [OnTheNetwork("A", "10.0.0.1"), OnTheNetwork("B", "10.0.0.2"), OnTheNetwork("C", "10.0.0.3")],
            [],
            []);

        Assert.Empty(offered);
    }

    [Fact]
    public void AConsoleHereOfTheSameNameButAnotherFamily_IsStillSuggested()
    {
        PairedConsole ps5 = new("duid-c", "PlayStation 5", "", "Ps5", "") { ReportedName = "Den" };

        IReadOnlyList<DiscoveredConsole> offered = ConsoleSuggestions.OnThisNetwork(
            [ps5], [OnTheNetwork("Den", "10.0.0.8", ConsolePlatform.HalyardLegacy)], [], []);

        Assert.Single(offered);
    }

    [Fact]
    public void AConsoleTheAccountLists_IsLeftToTheAccountsSuggestion()
    {
        // The account's suggestion pairs it here without a code, so it is not offered twice.
        IReadOnlyList<DiscoveredConsole> offered = ConsoleSuggestions.OnThisNetwork(
            [], [OnTheNetwork("Living room", "10.0.0.7")], [Listed("duid-lr", "Living room")], []);

        Assert.Empty(offered);
    }

    [Fact]
    public void AConsoleHereThePlayerSaidNotNowTo_IsNotSuggested()
    {
        IReadOnlyList<DiscoveredConsole> offered = ConsoleSuggestions.OnThisNetwork(
            [], [OnTheNetwork("Den", "10.0.0.8")], [], ["host-Den"]);

        Assert.Empty(offered);
    }

    [Fact]
    public async Task AddOnASuggestionFromThisNetwork_OpensTheAddPage_AndPairsNothing()
    {
        DiscoveredConsole den = OnTheNetwork("Den", "10.0.0.8", ConsolePlatform.HalyardLegacy);
        var suggestion = SuggestedConsoleViewModel.ForNetwork(den, new InMemorySettingsStore(), new ImmediateUiDispatcher());
        DiscoveredConsole? opened = null;
        suggestion.PairOnAddPage += d => opened = d;

        await suggestion.AddAsync();

        Assert.Same(den, opened);
        Assert.False(suggestion.State.IsAdding);
        Assert.Equal("Den", suggestion.State.DisplayName);
        Assert.Equal(Strings.Discovered_OnThisNetwork, suggestion.State.Where);
        Assert.Equal(ConsoleFamily.Ps4.ShortName, suggestion.State.FamilyShortName);
    }

    [Fact]
    public void NotNowOnASuggestionFromThisNetwork_RemembersTheIdItReports()
    {
        var settings = new InMemorySettingsStore();
        var suggestion = SuggestedConsoleViewModel.ForNetwork(
            OnTheNetwork("Den", "10.0.0.8"), settings, new ImmediateUiDispatcher());

        suggestion.NotNow();

        Assert.Equal(["host-Den"], settings.Current.DismissedSuggestionIds());
    }

    [Fact]
    public void WhyNotSuggested_NamesTheRuleThatOnThisNetworkApplied()
    {
        // The trace's reason has to agree with the list: null exactly when the console is suggested.
        PairedConsole byHostId = new("x", "PlayStation 5", "", "Ps5", "") { HostId = "host-A" };
        PairedConsole byAddress = new("y", "PlayStation 5", "10.0.0.2", "Ps5", "");
        PairedConsole byName = new("duid-c", "PlayStation 5", "", "Ps5", "") { ReportedName = "C" };
        PairedConsole[] paired = [byHostId, byAddress, byName];
        DiscoveredConsole[] found = [OnTheNetwork("A", "10.0.0.1"), OnTheNetwork("B", "10.0.0.2"), OnTheNetwork("C", "10.0.0.3"), OnTheNetwork("D", "10.0.0.4"), OnTheNetwork("E", "10.0.0.5")];
        string[] dismissed = ["host-D"];

        IReadOnlyList<DiscoveredConsole> offered = ConsoleSuggestions.OnThisNetwork(paired, found, [], dismissed);

        Assert.Equal(["host-E"], offered.Select(c => c.Id));
        Assert.Contains("same id", ConsoleSuggestions.WhyNotSuggested(found[0], paired, [], dismissed));
        Assert.Contains("address", ConsoleSuggestions.WhyNotSuggested(found[1], paired, [], dismissed));
        Assert.Contains("name", ConsoleSuggestions.WhyNotSuggested(found[2], paired, [], dismissed));
        Assert.Contains("Not now", ConsoleSuggestions.WhyNotSuggested(found[3], paired, [], dismissed));
        Assert.Null(ConsoleSuggestions.WhyNotSuggested(found[4], paired, [], dismissed));
    }
}
