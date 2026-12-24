using Ripcord.Core.Discovery;
using Ripcord.Core.Consoles;
using Ripcord.Core.Platform;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Sessions;
using Ripcord.Presentation.Settings;
using Ripcord.Presentation.Setup;
using Ripcord.Presentation.Threading;

namespace Ripcord.Presentation;

/// <summary>
/// The application's object graph, built once at startup: shared singletons (one store over each file) and
/// per-surface factories. A typed record of seams, with no container and no <c>Resolve&lt;T&gt;()</c>.
///
/// <para>
/// A surface takes what it needs from the graph in its constructor and holds that; it does not keep the graph
/// to query later. <see cref="Shell"/> is the exception, read at its point of use because it is attached after
/// the graph is built.
/// </para>
/// </summary>
public sealed class RipcordAppServices
{
    private IShellNavigator? _shell;

    public required IUiDispatcher Dispatcher { get; init; }

    public required IPlatformPaths Paths { get; init; }

    public required ISettingsStore Settings { get; init; }

    public required IPairedConsoleStore Consoles { get; init; }

    public required IConsoleScanner Scanner { get; init; }

    public required IConsoleRegistrar Registrar { get; init; }

    /// <summary>
    /// Pairing through the signed-in account, with no code off the console's screen. Never null: a build with
    /// no credential gets an <see cref="UnavailableAccountPairing"/>.
    /// </summary>
    public required IAccountConsolePairing AccountPairing { get; init; }

    public required IConsoleReachabilityProbe ReachabilityProbe { get; init; }

    /// <summary>
    /// Whether a console's stored address is on a network this PC is on, from the routing table. Null when the
    /// front end can't say, and then a silent console is offline, never home-only.
    /// </summary>
    public Func<string, bool>? IsOnThisNetwork { get; init; }

    public required IConsoleWakeCoordinator WakeCoordinator { get; init; }

    /// <summary>
    /// The account tier. Never null: a build with no OAuth credential gets a session that reports
    /// <see cref="IAccountSession.CanSignIn"/> false.
    /// </summary>
    public required IAccountSession Account { get; init; }

    /// <summary>
    /// What this machine's graphics stack can do. Shared, so every surface asks the same way; see
    /// <see cref="IVideoCapabilitiesProbe"/>.
    /// </summary>
    public required IVideoCapabilitiesProbe VideoCapabilities { get; init; }

    /// <summary>
    /// Opens streaming sessions, by whichever route reaches the console. Shared, because choosing a route needs
    /// the account tier.
    /// </summary>
    public required IStreamingSessionSource Sessions { get; init; }

    /// <summary>
    /// Where a surface can write a diagnostic line, or null when tracing is off.
    /// </summary>
    public Action<string>? DiagnosticTrace { get; init; }

    /// <summary>
    /// The shell, once the front end has attached one. The one late-bound member: the graph is built before
    /// the window. Throws <see cref="InvalidOperationException"/> when no shell is attached.
    /// </summary>
    public IShellNavigator Shell => _shell ?? throw new InvalidOperationException(
        "No shell has been attached to RipcordAppServices. The front end must call AttachShell(...) as it "
        + "creates its main window, before any surface that shows or closes a stream can run.");

    /// <summary>
    /// Attaches the shell. Called once, by the front end, as its main window is constructed. Throws when a
    /// different shell is already attached.
    /// </summary>
    public void AttachShell(IShellNavigator shell)
    {
        ArgumentNullException.ThrowIfNull(shell);

        if (_shell is not null && !ReferenceEquals(_shell, shell))
        {
            throw new InvalidOperationException(
                "A different shell is already attached. One graph serves one shell; a second window needs its "
                + "own services, not a reassignment of these.");
        }

        _shell = shell;
    }

    // ---- factories -------------------------------------------------------------------------------
    //
    // Everything below is per-surface, not shared: a view-model belongs to the surface showing it.

    public AddConsoleFlow CreateAddConsoleFlow(bool partOfSetup = false)
        => new(
            Scanner, Registrar, Consoles, Dispatcher,
            options: new AddConsoleFlowOptions { PartOfSetup = partOfSetup },
            account: Account, accountPairing: AccountPairing,
            suggest: c => CreateSuggestion(c, Strings.Suggestion_AwayOnAccount));

    /// <summary>The first-run setup, at <paramref name="scope"/>. See <see cref="SetupFlow.ScopeFor"/> for which one.</summary>
    public SetupFlow CreateSetupFlow(SetupScope scope)
        => new(scope, Settings, Consoles, VideoCapabilities, Dispatcher);

    /// <summary>
    /// The account surface's view-model. Per-surface, over the shared session, so two account surfaces show
    /// the same sign-in state.
    /// </summary>
    public AccountViewModel CreateAccountViewModel()
        => new(Account, Dispatcher, Consoles);

    /// <summary>
    /// The console list's reachability monitor, with the account service as the fallback for a console that
    /// does not answer on this network.
    /// </summary>
    public ConsoleReachabilityMonitor CreateReachabilityMonitor()
        => new(
            ReachabilityProbe,
            accountConsoles: AccountConsolesAsync,
            rediscover: RediscoverAsync,
            // Save the host id with the address: the monitor learns an id too, for a console paired from away.
            addressChanged: moved => Consoles.Update(
                moved.Id, stored => stored with { Host = moved.Host, HostId = moved.HostId ?? stored.HostId }),
            linked: linked => Consoles.Update(
                linked.Id, stored => stored with { CloudDeviceId = linked.CloudDeviceId }),
            isOnThisNetwork: IsOnThisNetwork,
            signedIn: () => Account.CanSignIn && Account.HasStoredSession);

    /// <summary>
    /// A broadcast sweep of this network, for following a console whose DHCP lease has moved it. Uses a shorter
    /// window than the pairing flow's.
    /// </summary>
    private async Task<IReadOnlyCollection<DiscoveredConsole>> RediscoverAsync(
        CancellationToken cancellationToken)
    {
        var found = new List<DiscoveredConsole>();
        var done = new TaskCompletionSource();

        using IDisposable subscription = Scanner
            .Scan(TimeSpan.FromSeconds(2), cancellationToken)
            .Subscribe(new ScanSink(found, done));

        using CancellationTokenRegistration cancelled = cancellationToken.Register(() => done.TrySetResult());
        await done.Task.ConfigureAwait(false);
        return found;
    }

    /// <summary>Collects a scan into a list, completing when the scan does. An error ends it quietly.</summary>
    private sealed class ScanSink(List<DiscoveredConsole> into, TaskCompletionSource done)
        : IObserver<DiscoveredConsole>
    {
        public void OnNext(DiscoveredConsole value)
        {
            lock (into)
            {
                into.Add(value);
            }
        }

        public void OnCompleted() => done.TrySetResult();

        public void OnError(Exception error) => done.TrySetResult();
    }

    /// <summary>
    /// The consoles the signed-in account lists. Empty when nobody is signed in. A console with remote play
    /// switched off is still listed; callers read <c>RemotePlayEnabled</c> themselves.
    ///
    /// <para>
    /// Cached for <see cref="AccountListFreshFor"/> and shared between callers; a failed ask is not held. No
    /// lock: two callers racing past an empty cache make two calls.
    /// </para>
    /// </summary>
    private Task<IReadOnlyList<CloudConsole>> AccountConsolesAsync(CancellationToken cancellationToken)
    {
        if (!Account.CanSignIn || !Account.HasStoredSession)
        {
            return Task.FromResult<IReadOnlyList<CloudConsole>>([]);
        }

        AccountListCache? cached = Volatile.Read(ref _accountList);
        if (cached is not null
            && DateTimeOffset.UtcNow - cached.Asked < AccountListFreshFor
            && !cached.List.IsFaulted
            && !cached.List.IsCanceled)
        {
            return cached.List;
        }

        // Not tied to this caller's token: the list is shared with the next caller. The account session's own
        // timeouts bound it.
        Task<IReadOnlyList<CloudConsole>> asked = Account.ListConsolesAsync(CancellationToken.None);
        Volatile.Write(ref _accountList, new AccountListCache(DateTimeOffset.UtcNow, asked));
        return asked.WaitAsync(cancellationToken);
    }

    /// <summary>How long one ask of the account's console list answers the next.</summary>
    public static readonly TimeSpan AccountListFreshFor = TimeSpan.FromSeconds(30);

    private sealed record AccountListCache(DateTimeOffset Asked, Task<IReadOnlyList<CloudConsole>> List);

    private AccountListCache? _accountList;

    /// <summary>
    /// The consoles on the account to suggest on the console list: not added, of a family Ripcord knows, not
    /// dismissed (<see cref="ConsoleSuggestions"/>). Empty when nobody is signed in, and when asking fails.
    /// </summary>
    public async Task<IReadOnlyList<CloudConsole>> SuggestedConsolesAsync(
        IReadOnlyList<PairedConsole> paired, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<CloudConsole> listed = await AccountConsolesAsync(cancellationToken).ConfigureAwait(false);
            return ConsoleSuggestions.For(paired, listed, [.. Settings.Current.DismissedSuggestionIds()]);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>One-press Add through the account, shared by every suggestion.</summary>
    private AccountConsoleAdder ConsoleAdder
        => _consoleAdder ??= new AccountConsoleAdder(Scanner, AccountPairing, Account, Consoles);

    private AccountConsoleAdder? _consoleAdder;

    /// <summary>A suggested console's view-model, per surface.</summary>
    public SuggestedConsoleViewModel CreateSuggestion(CloudConsole console, string? where = null)
        => new(console, ConsoleAdder, Settings, Dispatcher, where,
            openAccountSettings: () => Shell.ShowSettings(SettingsDestination.Account));

    /// <summary>
    /// The consoles on this network to suggest (<see cref="ConsoleSuggestions.OnThisNetwork"/>): one short scan,
    /// and the account's list, which may be cached, to exclude the account's own consoles. A failed scan or ask
    /// suggests nothing.
    /// </summary>
    public async Task<IReadOnlyList<DiscoveredConsole>> SuggestedOnThisNetworkAsync(
        IReadOnlyList<PairedConsole> paired, CancellationToken cancellationToken)
    {
        // The scanner's window ends the scan; this backstop ends the wait if it never says so.
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        scan.CancelAfter(TimeSpan.FromSeconds(3));
        Task<IReadOnlyCollection<DiscoveredConsole>> found = RediscoverAsync(scan.Token);

        IReadOnlyList<CloudConsole> listed;
        try
        {
            listed = await AccountConsolesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            listed = [];
        }

        IReadOnlyCollection<DiscoveredConsole> answered;
        try
        {
            answered = await found.ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            answered = [];
        }

        // The scan's subscription is disposed before RediscoverAsync returns, so the list is no longer written.
        cancellationToken.ThrowIfCancellationRequested();
        string[] dismissed = [.. Settings.Current.DismissedSuggestionIds()];
        if (DiagnosticTrace is { } trace)
        {
            trace($"suggestions: {answered.Count} answered on this network, {listed.Count} on the account");
            foreach (DiscoveredConsole console in answered)
            {
                string verdict = ConsoleSuggestions.WhyNotSuggested(console, paired, listed, dismissed) is { } why
                    ? "not suggested: " + why
                    : "suggested";
                trace($"suggestions: a {ConsoleFamily.ForPlatform(console.Platform).Key}, {(console.IsAwake ? "awake" : "resting")}, {verdict}");
            }
        }

        return ConsoleSuggestions.OnThisNetwork(paired, answered, listed, dismissed);
    }

    /// <summary>A suggestion for a console on this network: its Add opens the add page at it.</summary>
    public SuggestedConsoleViewModel CreateNetworkSuggestion(DiscoveredConsole found)
        => SuggestedConsoleViewModel.ForNetwork(found, Settings, Dispatcher);

    /// <summary>
    /// What a card's Link to your account can offer (<see cref="ConsoleLinking"/>): the account's consoles it could
    /// be, or one sentence saying why there are none (signed out, the account couldn't be asked, or nothing left).
    /// </summary>
    public async Task<ConsoleLinkChoices> LinkChoicesAsync(PairedConsole console, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);
        if (!Account.CanSignIn || !Account.HasStoredSession)
        {
            return new ConsoleLinkChoices([], Strings.Console_LinkSignIn, NeedsSignIn: true);
        }

        IReadOnlyList<CloudConsole> listed;
        try
        {
            listed = await AccountConsolesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConsoleLinkChoices([], Strings.Console_LinkCouldNotAsk);
        }

        return ConsoleLinking.Choices(console, listed, Consoles.Load());
    }

    /// <summary>Links a card's console to the account's entry it was matched with by hand. Null when taken.</summary>
    public PairedConsole? LinkConsole(PairedConsole console, CloudConsole chosen)
        => ConsoleLinking.Link(Consoles, console, chosen);

    /// <summary>Removes a console now, with the way to put it back (<see cref="ConsoleRemoval"/>).</summary>
    public ConsoleRemoval RemoveConsole(PairedConsole console)
        => ConsoleRemoval.Remove(console, Consoles, Settings);

    public ConsoleCardViewModel CreateConsoleCard(PairedConsole console)
        => new(console, Dispatcher);

    /// <summary>
    /// Builds the streaming surface's view-model over <paramref name="pipeline"/>, a device the surface itself
    /// creates and destroys; see <see cref="IVideoPipelineStats"/>.
    /// </summary>
    public SessionViewModel CreateSessionViewModel(IVideoPipelineStats pipeline)
        => new(pipeline, Settings.Current, Dispatcher);

    public SettingsViewModel CreateSettingsViewModel()
        => new(Settings, Consoles, VideoCapabilities, Dispatcher);
}
