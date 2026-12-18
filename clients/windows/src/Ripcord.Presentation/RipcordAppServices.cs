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
/// The application's object graph, built once at startup.
///
/// <para>
/// One graph so there is one <c>SettingsStore</c> and one <c>PairedConsoleStore</c> over each file, and so a
/// surface can be pointed at a substitute for testing instead of naming its collaborator directly.
/// </para>
///
/// <para>
/// <b>Hand-rolled, and no container.</b> The graph is a handful of singletons and a handful of factories,
/// eagerly built, with no scopes and no lifetimes. <c>Microsoft.Extensions.DependencyInjection</c> would bring
/// reflection activation, which works against this repo's source-gen-JSON/trimming direction and a NativeAOT
/// shared library, and an <c>IServiceProvider</c> within reach, which becomes service location. This is a typed
/// record of seams: there is no <c>Resolve&lt;T&gt;()</c>, so nothing can ask for something the graph does not
/// declare.
/// </para>
///
/// <para>
/// <b>Why it is reachable statically from a front end.</b> A page navigated to by type must have a parameterless
/// constructor, so a surface has to find the graph rather than be handed it. It is not a service locator
/// because a surface takes what it needs in its constructor and holds that, rather than keeping the graph
/// around to query later. <see cref="Shell"/> is the one thing read at its point of use instead, because it is
/// attached after the graph is built and so cannot be captured in a constructor that may run first.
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
    /// Pairing through the signed-in account, with no code off the console's screen. Always present, for the
    /// same reason <see cref="Account"/> is: a build with no credential gets an
    /// <see cref="UnavailableAccountPairing"/> that says why, rather than a null the add-console flow has to
    /// branch on.
    /// </summary>
    public required IAccountConsolePairing AccountPairing { get; init; }

    public required IConsoleReachabilityProbe ReachabilityProbe { get; init; }

    /// <summary>
    /// Whether a console's stored address is on a network this PC is on, from the routing table. Null when the
    /// front end can't say, and then a silent console is simply offline rather than home-only.
    /// </summary>
    public Func<string, bool>? IsOnThisNetwork { get; init; }

    public required IConsoleWakeCoordinator WakeCoordinator { get; init; }

    /// <summary>
    /// The account tier. Always present — a build with no OAuth credential gets a session that reports
    /// <see cref="IAccountSession.CanSignIn"/> false rather than a null here, so no surface has to null-check
    /// before asking, and "sign-in is unavailable" is a state the UI renders rather than a branch it takes.
    /// </summary>
    public required IAccountSession Account { get; init; }

    /// <summary>
    /// What this machine's graphics stack can do. In the graph rather than constructed per surface because two
    /// surfaces ask (settings and about), and one of them asking differently is exactly how the UI-thread crash
    /// happened — see <see cref="IVideoCapabilitiesProbe"/>.
    /// </summary>
    public required IVideoCapabilitiesProbe VideoCapabilities { get; init; }

    /// <summary>
    /// Opens streaming sessions, by whichever route reaches the console. In the graph rather than built by the
    /// streaming surface because choosing a route needs the account tier, and a page that constructed its own
    /// would be the second place in the app deciding what "signed in" means.
    /// </summary>
    public required IStreamingSessionSource Sessions { get; init; }

    /// <summary>
    /// Where a surface can write a diagnostic line, or null when nothing is recording.
    ///
    /// <para>
    /// <b>Data, not a device, which is why it is an <see cref="Action{T}"/> and not a seam.</b> There is
    /// nothing to implement and nothing to stub: a caller reports a line or it does not, and a null means
    /// tracing is off rather than absent. It exists because every surface that narrates a long operation
    /// narrates it to a control that shows one line at a time, and the line that matters is usually the one
    /// before the one on screen.
    /// </para>
    /// </summary>
    public Action<string>? DiagnosticTrace { get; init; }

    /// <summary>
    /// The shell, once the front end has one.
    ///
    /// <para>
    /// The one late-bound member, and unavoidably so: the graph is built before the window, because the window's
    /// own construction already needs the settings store. Attached rather than injected, and it throws instead of
    /// returning null — a shell that was never attached is a wiring mistake at startup, and this is the stack
    /// trace that says so. The alternative, a nullable that pages null-check, buys silence: the symptom becomes a
    /// Connect button that does nothing.
    /// </para>
    /// </summary>
    public IShellNavigator Shell => _shell ?? throw new InvalidOperationException(
        "No shell has been attached to RipcordAppServices. The front end must call AttachShell(...) as it "
        + "creates its main window, before any surface that shows or closes a stream can run.");

    /// <summary>Attach the shell. Called once, by the front end, as its main window is constructed.</summary>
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
    // Everything below is per-surface rather than shared, which is the whole distinction this type draws: a
    // store is one object the app over, a view-model belongs to the surface showing it and dies with it.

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
    /// The account surface's view-model. Per-surface like the others, but note that the session it wraps is the
    /// shared one: two account surfaces would show the same sign-in state, which is the intent.
    /// </summary>
    public AccountViewModel CreateAccountViewModel()
        => new(Account, Dispatcher, Consoles);

    /// <summary>
    /// The console list's reachability monitor, with the account service as the fallback for a console that
    /// does not answer on this network — which is the difference between "offline" and "somewhere else".
    /// </summary>
    public ConsoleReachabilityMonitor CreateReachabilityMonitor()
        => new(
            ReachabilityProbe,
            accountConsoles: AccountConsolesAsync,
            rediscover: RediscoverAsync,
            // The address and the host id: the monitor learns an id too (a console paired from away), and saving
            // only the address dropped it, so the card knew it until the app closed (hardware, 2026-12-17).
            addressChanged: moved => Consoles.Update(
                moved.Id, stored => stored with { Host = moved.Host, HostId = moved.HostId ?? stored.HostId }),
            linked: linked => Consoles.Update(
                linked.Id, stored => stored with { CloudDeviceId = linked.CloudDeviceId }),
            isOnThisNetwork: IsOnThisNetwork);

    /// <summary>
    /// A broadcast sweep of this network, for following a console whose DHCP lease has moved it. The window is
    /// the scanner's own default rather than the pairing flow's longer one: this runs behind a console list the
    /// user is already looking at, and anything that has not answered in a second will not look more present
    /// in four.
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

    /// <summary>Collects a scan into a list, completing when the scan does. Errors end it quietly — a sweep
    /// that failed is indistinguishable from one that found nothing, and neither is worth an exception here.
    /// </summary>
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
    /// The consoles the signed-in account lists. Empty when nobody is signed in, which makes the monitor behave
    /// exactly as it did before there was an account tier. The monitor reads <c>RemotePlayEnabled</c> itself:
    /// a console with the feature switched off is listed and can't be streamed from.
    ///
    /// <para>
    /// <b>Shared for a short while.</b> The console list asks for suggestions as it opens, and the reachability
    /// monitor asks again if a console is silent; one list answers both. Held for
    /// <see cref="AccountListFreshFor"/>, and a failed ask is not held, so the next one tries again. No lock: two
    /// callers racing past an empty cache make two calls, which is the cost of being wrong here.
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

        // Not tied to this caller's token: a list shared with the next caller must not be cancelled by the first
        // one leaving. The account session's own timeouts bound it.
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
    /// dismissed (<see cref="ConsoleSuggestions"/>). Empty when nobody is signed in, and when asking fails: a
    /// suggestion is never worth an error.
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

    /// <summary>A suggested console's view-model, per surface like a card's.</summary>
    public SuggestedConsoleViewModel CreateSuggestion(CloudConsole console, string? where = null)
        => new(console, ConsoleAdder, Settings, Dispatcher, where);

    /// <summary>
    /// The consoles on this network to suggest (<see cref="ConsoleSuggestions.OnThisNetwork"/>): one short scan,
    /// and the account's list, which may be cached, to leave its consoles to its own suggestions. Never an error:
    /// a failed scan or ask suggests nothing.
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
        return ConsoleSuggestions.OnThisNetwork(paired, answered, listed, [.. Settings.Current.DismissedSuggestionIds()]);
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
            return new ConsoleLinkChoices([], Strings.Console_LinkSignIn);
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

    /// <summary>Link a card's console to the account's entry it was matched with by hand. Null when taken.</summary>
    public PairedConsole? LinkConsole(PairedConsole console, CloudConsole chosen)
        => ConsoleLinking.Link(Consoles, console, chosen);

    /// <summary>Remove a console now, with the way to put it back (<see cref="ConsoleRemoval"/>).</summary>
    public ConsoleRemoval RemoveConsole(PairedConsole console)
        => ConsoleRemoval.Remove(console, Consoles, Settings);

    public ConsoleCardViewModel CreateConsoleCard(PairedConsole console)
        => new(console, Dispatcher);

    /// <summary>
    /// Build the streaming surface's view-model over <paramref name="pipeline"/>. The pipeline comes from the
    /// caller rather than the graph because it is a device the surface itself creates and destroys — see
    /// <see cref="IVideoPipelineStats"/>.
    /// </summary>
    public SessionViewModel CreateSessionViewModel(IVideoPipelineStats pipeline)
        => new(pipeline, Settings.Current, Dispatcher);

    public SettingsViewModel CreateSettingsViewModel()
        => new(Settings, Consoles, VideoCapabilities, Dispatcher);
}
