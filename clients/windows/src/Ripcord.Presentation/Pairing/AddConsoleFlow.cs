using System.Collections.ObjectModel;
using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Core.Reactive;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Threading;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Pairing;

/// <summary>
/// The add-a-console flow: find the console on the network (or pick a family for a hand-typed address), link
/// it with the code from its screen or through the signed-in account, pair, and name it. A state machine with
/// no page under it, so it runs in tests without hardware. Three rules hold by structure:
///
/// <para>
/// <b>1. Every transition returns a Task</b>, the scan included, so a caller can await it and an exception has
/// somewhere to go.
/// </para>
///
/// <para>
/// <b>2. A discovery result that lands after its scan ended is dropped.</b> There is one generation check —
/// <see cref="IsCurrentScan"/> — and one rule about when to ask it: synchronously, as each event happens, never
/// from inside a posted closure.
/// </para>
///
/// <para>
/// <b>3. Leaving mid-pairing cancels the request.</b> The flow owns both cancellation sources and
/// <see cref="DisposeAsync"/> cancels them, so no exchange outlives the flow.
/// </para>
/// </summary>
public sealed class AddConsoleFlow : ObservableState<AddConsoleFlowState>, IAsyncDisposable
{
    private readonly IConsoleScanner _scanner;
    private readonly IConsoleRegistrar _registrar;
    private readonly IPairedConsoleStore _store;
    private readonly AddConsoleFlowOptions _options;

    /// <summary>Opened from the first-run setup (<see cref="AddConsoleFlowOptions.PartOfSetup"/>).</summary>
    public bool IsPartOfSetup => _options.PartOfSetup;

    /// <summary>
    /// The signed-in account, when there is one. Optional: pairing by hand is still a first-class path — a build
    /// with no OAuth credential has no other one — so this seam being absent must change nothing except who
    /// supplies the account id.
    /// </summary>
    private readonly IAccountSession? _account;

    /// <summary>
    /// Pairing through the account, when the graph composed one. Optional for the same reason
    /// <see cref="_account"/> is: a build with no credential has only the code route, and must behave exactly as
    /// it did before this existed.
    /// </summary>
    private readonly IAccountConsolePairing? _accountPairing;

    /// <summary>
    /// DISCOVERY LEADS. The flow opens on the scan rather than on "which console are you connecting to?",
    /// which is a question the scan answers by itself: every console found on the network reports its own
    /// platform, and <see cref="SelectDiscovered"/> takes the family from the console rather than from
    /// whatever the user guessed.
    ///
    /// <para>
    /// The family step exists for the one case where the family genuinely is not knowable: a hand-typed
    /// address, reached either deliberately or because nothing answered. See <see cref="DescribeScanOutcome"/>.
    /// </para>
    /// </summary>
    private AddConsoleStep _step = AddConsoleStep.Find;

    /// <summary>
    /// The family to PREFER, for result ordering and for the account-pairing capability question. Always
    /// concrete, because both of those want an answer before anybody has given one.
    /// </summary>
    private ConsoleFamily _family = ConsoleFamily.Ps5;

    /// <summary>
    /// The family the user actually chose, as opposed to the one assumed. Null until they say so, which is
    /// most of the time now — so the scan heading must not name one, and the ordering preference in
    /// <see cref="Accept"/> must not claim one.
    /// </summary>
    private ConsoleFamily? _chosenFamily;

    /// <summary>
    /// A scan has finished and found nothing. Selecting a family after that must not start another scan: the
    /// scanner is family-agnostic, so it would look for the same consoles in the same place and find the same
    /// nothing, having spent the search window doing it.
    /// </summary>
    private bool _scanFoundNothing;

    /// <summary>
    /// The code form has been asked for. False until then, when somebody is not signed in.
    ///
    /// <para>
    /// Sign-in leads and the code form waits to be asked for, because the code route asks more of the player:
    /// being at the console, in its menus, reading an 8-digit code, AND holding their numeric account id.
    /// Signing in needs a password they already have. Never a wall: the link to the code form is always
    /// there for anybody who would rather not connect an account.
    /// </para>
    /// </summary>
    private bool _codeRouteRevealed;

    /// <summary>
    /// Why a sign-in started from this flow could not run, or null. Not set when the user simply cancelled —
    /// closing a window you opened is not an error and must not leave a red bar behind.
    /// </summary>
    private string? _signInError;
    private string? _familyNote;
    private string _findSubheading = ScanningMessage;
    private bool _isScanning;
    private bool _manualEntryOpen;

    private DiscoveredConsoleCard? _selected;
    private string _host = string.Empty;
    private string _passcode = string.Empty;
    private string _typedAccountId = string.Empty;
    private string? _linkError;
    // The raw text behind _linkError, for a bug report (FailureCopy); empty when it was already plain.
    private string _linkErrorDetail = string.Empty;
    private PairedConsole? _paired;

    /// <summary>
    /// Whether this build can pair through an account, as answered once on arrival at the link step.
    ///
    /// <para>
    /// Cached rather than asked from <c>Compose</c>, which runs on every state change: the answer reads files,
    /// and the affordance has to be honest <em>before</em> the user commits to it — the same reasoning that puts
    /// the code route's availability check ahead of its pairing panel rather than inside it.
    /// </para>
    /// </summary>
    private AccountPairingAvailability? _accountPairingCapability;

    /// <summary>Which route the in-flight pairing is taking, so the progress text can say the right thing.</summary>
    private bool _accountRoute;

    /// <summary>
    /// The account id actually used for pairing: the signed-in account's when there is one, otherwise whatever
    /// was typed. Derived rather than stored so that signing in while this flow is open takes effect without the
    /// flow having to subscribe to anything — the console's own link step is where it is read, and by then the
    /// answer is current.
    /// </summary>
    private string EffectiveAccountId
        => AccountIdIsAutomatic ? _account!.Current!.AccountId : _typedAccountId;

    /// <summary>Whether the account id is coming from a signed-in account rather than from the user.</summary>
    private bool AccountIdIsAutomatic
        => _account?.Current is { AccountId.Length: > 0 };

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _pairCts;

    /// <summary>
    /// The account console-list lookup, owned separately from the scan that starts it.
    ///
    /// <para>
    /// It must not ride the scan's token: picking a console cancels the scan, so a cloud that had not answered
    /// by the moment the user clicked would never answer at all, and the console would be saved with no cloud
    /// id. Whether the account already knows this console is also what decides whether account pairing is
    /// offered, so a lookup cancelled by the user's own click would present as the route silently not being
    /// available.
    /// </para>
    /// </summary>
    private CancellationTokenSource? _cloudCts;

    /// <summary>
    /// The account's consoles as the cloud reports them, fetched alongside the local scan when signed in.
    ///
    /// <para>
    /// Not shown to the user — the local scan is what they pick from, because pairing needs an address and the
    /// cloud does not give one. This list exists to answer a single question at the moment a console is saved:
    /// what does the account service call this box? Learning that now is what makes a remote wake possible
    /// later, and now is the only convenient time to ask, because it is the one moment we have the console's
    /// local name and the account's list side by side.
    /// </para>
    /// </summary>
    private IReadOnlyList<CloudConsole> _cloudConsoles = [];

    /// <summary>The account has answered this flow's console-list question at least once.</summary>
    private bool _cloudAnswered;

    /// <summary>
    /// The player's consoles, read as the scan starts, so a row for one of them says "Added" and leads to its
    /// card instead of to a second pairing.
    /// </summary>
    private IReadOnlyList<PairedConsole> _stored = [];

    /// <summary>
    /// A typed address waiting for the family question, the one place that question is still asked: nothing on
    /// the network or the account has said what is at that address.
    /// </summary>
    private string? _pendingHost;

    /// <summary>Builds a row for a console on the account that didn't answer here. Null: no such rows.</summary>
    private readonly Func<CloudConsole, SuggestedConsoleViewModel>? _suggest;

    private static string ScanningMessage => Strings.Pairing_ScanningHint;

    private static string NoAccountPairingMessage => Strings.Pairing_NoAccountPairing;

    /// <summary>
    /// Why a signed-in user still cannot take the account route. Says what to do about it, because the fix is
    /// on the console rather than in this app: the account only lists a console once it has been signed in to
    /// with that account.
    /// </summary>
    private static string NotInAccountListMessage => Strings.Pairing_NotInAccountList;

    /// <summary>
    /// How long past the search window to keep waiting for the scanner to say it has finished. Enough that a
    /// well-behaved scan's own completion normally wins the race, short enough that a misbehaving one is not
    /// noticeable. Results already stream in as they arrive, so nothing is lost either way.
    /// </summary>
    private static readonly TimeSpan ScanGrace = TimeSpan.FromSeconds(1);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public AddConsoleFlow(
        IConsoleScanner scanner,
        IConsoleRegistrar registrar,
        IPairedConsoleStore store,
        IUiDispatcher dispatcher,
        AddConsoleFlowOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IAccountSession? account = null,
        IAccountConsolePairing? accountPairing = null,
        Func<CloudConsole, SuggestedConsoleViewModel>? suggest = null)
        : base(dispatcher)
    {
        _suggest = suggest;
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _registrar = registrar ?? throw new ArgumentNullException(nameof(registrar));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? new AddConsoleFlowOptions();
        _delay = delay ?? Task.Delay;
        _account = account;
        _accountPairing = accountPairing;
    }

    /// <summary>
    /// Consoles found so far, in the order the flow wants them shown. An observable collection rather than a
    /// list inside the state record: results arrive one at a time, and replacing the whole collection on each
    /// arrival would rebuild the list and destroy focus — which matters because this list is navigated with a
    /// gamepad, and the user may be moving through it while more results land.
    /// </summary>
    public ObservableCollection<DiscoveredConsoleCard> Discovered { get; } = [];

    /// <summary>
    /// Consoles on the account that didn't answer on this network and aren't added, shown under
    /// <see cref="Discovered"/> as the same list (docs/console-flow.md, "The add page is one list"). Each adds with
    /// one press, as a suggestion on the console list does. Kept apart from <see cref="Discovered"/> because a row
    /// here has no address and pairs another way; a console that answers here moves out of this list, so each
    /// console is listed once.
    /// </summary>
    public ObservableCollection<SuggestedConsoleViewModel> OnAccount { get; } = [];

    /// <summary>
    /// Raised once, on the dispatcher, when the flow ends with a saved console. Navigation stays with the front
    /// end — this layer has no opinion about frames or windows.
    /// </summary>
    public event Action<AddConsoleCompletion>? Completed;

    // ---- transitions ---------------------------------------------------------------------------

    /// <summary>
    /// Begin. Scans immediately, because the first thing the flow should do is look.
    ///
    /// <para>
    /// A method rather than constructor work: the scan is asynchronous and the constructor cannot await it,
    /// and a fire-and-forget scan begun during construction would be running before the caller had wired up
    /// the change notification it needs to see results arrive.
    /// </para>
    /// </summary>
    public Task StartAsync() => EnterFindAsync();

    /// <summary>
    /// Begin at a console the console list already found on this network: its link step at once, as if it had
    /// been picked from this page's own list (docs/console-flow.md, step 1). It is in the list too, so Back
    /// leads to it; the scan stops as a pick stops it, and Search again looks for the rest.
    /// </summary>
    public Task StartAtAsync(DiscoveredConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);

        Task scan = EnterFindAsync();
        Mutate(() => Accept(console));
        SelectDiscovered(DiscoveredConsoleCard.From(console, IsOnAccount(console), StoredAs(console)));
        return scan;
    }

    /// <summary>
    /// Choose a family. An unsupported one surfaces its caveat and goes no further; a supported one starts the
    /// scan. A family with a caveat that <em>is</em> usable shows the caveat and proceeds — being honest about
    /// rough edges is not the same as refusing.
    /// </summary>
    public Task SelectFamilyAsync(ConsoleFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);

        bool skipScan = _scanFoundNothing;

        Mutate(() =>
        {
            _family = family;
            _chosenFamily = family;
            _familyNote = family.SupportNote;
        });

        if (!family.IsSelectable)
        {
            return Task.CompletedTask;
        }

        // Asked for a typed address: that answer was all it was waiting for.
        if (_pendingHost is { } pending)
        {
            AccountPairingAvailability capability = ResolveAccountPairingCapability(family);
            Mutate(() =>
            {
                _pendingHost = null;
                _selected = null;
                _host = pending;
                _accountPairingCapability = capability;
                EnterLink();
            });
            return Task.CompletedTask;
        }

        // Straight to the typed-address panel when a scan has already come back empty. Scanning again would
        // look for the same consoles in the same place and find the same nothing, having spent the search
        // window doing it - and the only reason we are asking the family at all is that somebody is about to
        // type an address.
        if (skipScan)
        {
            Mutate(() =>
            {
                _step = AddConsoleStep.Find;
                _manualEntryOpen = true;
            });
            return Task.CompletedTask;
        }

        return EnterFindAsync();
    }

    /// <summary>
    /// Show the code form. For somebody who would rather type a code than connect an account.
    /// </summary>
    public void RevealCodeRoute() => Mutate(() => _codeRouteRevealed = true);

    /// <summary>
    /// A sign-in the user started from this flow has finished, one way or the other.
    ///
    /// <para>
    /// <b>Why the flow has to be told.</b> The account is read live — <see cref="AccountIdIsAutomatic"/> asks
    /// the session every time the state is composed — but nothing here subscribes to it, so a sign-in that
    /// happens beside the flow changes every answer and recomposes nothing.
    /// </para>
    ///
    /// <para>
    /// On success the console-list lookup is started, because it was skipped while there was no account to
    /// ask, and whether the account already knows this console is what decides the route. The route itself
    /// needs no nudging: <see cref="DefaultRoute"/> follows availability and <c>_chosenRoute</c> is still null
    /// for anyone who has not picked one, so the step re-aims itself as the answers arrive.
    /// </para>
    /// </summary>
    /// <param name="failure">A sentence to show, or null for signed in or cancelled.</param>
    public void AccountSignInFinished(string? failure = null)
    {
        Mutate(() => _signInError = failure);

        if (failure is null)
        {
            StartCloudConsoleLookup();
        }
    }

    /// <summary>Search again from scratch, discarding what the previous scan found.</summary>
    public Task RescanAsync() => StartScanAsync();

    /// <summary>Reveal the type-an-address panel. Also opened automatically when a scan finds nothing.</summary>
    public void OpenManualEntry() => Mutate(() => _manualEntryOpen = true);

    /// <summary>
    /// Use a hand-typed address. The chosen family is kept: nothing has told us otherwise, unlike a console
    /// picked from the scan, which reports what it actually is.
    /// </summary>
    public void UseTypedAddress(string host)
    {
        string typed = (host ?? string.Empty).Trim();
        if (typed.Length == 0)
        {
            return;
        }

        CancelScan();

        // Nothing has said what is at a typed address, so this is where the family is asked: after the
        // address, and only on this path (docs/console-flow.md, "The family question goes").
        if (_chosenFamily is null)
        {
            Mutate(() =>
            {
                _pendingHost = typed;
                _step = AddConsoleStep.Family;
                _familyNote = Strings.Pairing_FamilyForAddress;
                _isScanning = false;
            });
            return;
        }

        // Resolved here rather than inside the closure: Mutate posts, so anything read in there is read later,
        // and this one reads files. Same rule the scan's freshness check follows.
        AccountPairingAvailability capability = ResolveAccountPairingCapability(_family);

        Mutate(() =>
        {
            _selected = null;
            _host = typed;
            _accountPairingCapability = capability;
            EnterLink();
        });
    }

    /// <summary>
    /// Pick a console from the scan. Everything it told us about itself comes along — family, name, host id and
    /// firmware — rather than only its address, and its own family wins over the one the user guessed.
    /// </summary>
    public void SelectDiscovered(DiscoveredConsoleCard card)
    {
        ArgumentNullException.ThrowIfNull(card);

        CancelScan();

        // Already one of the player's consoles: to its card, never a second pairing by accident. Linking it again
        // in place is a card's job (docs/console-flow.md, step 4).
        if (card.Added is { } added)
        {
            Completed?.Invoke(new AddConsoleCompletion(added, ConnectNow: false));
            return;
        }

        // The card's own family, not _family: the console reports what it actually is, and that assignment
        // happens inside the closure below — asking about the family the user guessed would answer for the
        // wrong console.
        AccountPairingAvailability capability = ResolveAccountPairingCapability(card.Family);

        Mutate(() =>
        {
            _selected = card;
            _family = card.Family;
            _host = card.Address;
            _accountPairingCapability = capability;
            EnterLink();
        });
    }

    /// <summary>
    /// Update the link-code and account fields, which together decide whether Pair is offered.
    ///
    /// <para>
    /// The account id is ignored while it is coming from a signed-in account. The front end hides the field in
    /// that case, but it still raises change events as the panel is built and torn down, and honouring those
    /// would let an empty text box overwrite a perfectly good account id — which presents as Pair silently
    /// refusing to enable, with nothing on screen to explain it.
    /// </para>
    /// </summary>
    public void SetLinkInput(string passcode, string accountId) => Mutate(() =>
    {
        _passcode = (passcode ?? string.Empty).Trim();

        if (!AccountIdIsAutomatic)
        {
            _typedAccountId = (accountId ?? string.Empty).Trim();
        }
    });

    /// <summary>
    /// The route the user picked, or null while they have not — in which case the flow follows availability,
    /// so the step is set up for the account route the moment it becomes possible and for the code route when
    /// it does not. Sticky once chosen: a capability that resolves a second later must not move the selection
    /// out from under someone who has already started typing a code.
    /// </summary>
    private PairingRoute? _chosenRoute;

    /// <summary>The route the link step is set up for right now.</summary>
    public PairingRoute Route => _chosenRoute ?? DefaultRoute;

    private PairingRoute DefaultRoute =>
        _accountPairing is not null && AccountIdIsAutomatic
        && (_accountPairingCapability?.Available ?? false)
        // Remote play switched off on the console is the one flag that makes this route impossible rather
        // than merely conditional, so the step must not aim at it. Being unable to WAKE the console is a
        // condition, not a refusal — an awake console pairs normally — and does not change the route.
        && (ResolveCloudConsole() is { RemotePlayEnabled: true } || AccountWakesFoundConsole)
            ? PairingRoute.Account
            : PairingRoute.Code;

    /// <summary>
    /// A PS4 at a known address that the account's list doesn't name, which is every PS4: the list is asked
    /// for PS5s only. The account wakes one by a call that names no console, so the route needs only the
    /// address it was found at (our capture of the vendor client adding one, cap65; docs/console-flow.md).
    /// </summary>
    private bool AccountWakesFoundConsole =>
        _family == ConsoleFamily.Ps4 && !string.IsNullOrEmpty(_host) && ResolveCloudConsole() is null;

    /// <summary>Pick a route. No-op mid-pairing, like every other input on this step.</summary>
    public void SelectRoute(PairingRoute route)
    {
        if (State.IsPairing)
        {
            return;
        }

        Mutate(() =>
        {
            _chosenRoute = route;

            // A code typed for one route is not an input to the other, and leaving it behind means a later
            // switch back silently commits digits the user may have abandoned.
            if (route == PairingRoute.Account)
            {
                _passcode = string.Empty;
            }

            _linkError = null;
        });
    }

    /// <summary>Commit the link step by whichever route it is set up for.</summary>
    public Task PairBySelectedRouteAsync()
        => Route == PairingRoute.Account ? PairWithAccountAsync() : PairAsync();

    /// <summary>
    /// Attempt the pairing exchange with the code from the console's screen.
    ///
    /// <para>
    /// Availability is checked first, so a build that cannot pair reports on the step the user is still on
    /// instead of flashing a pairing panel they can do nothing about.
    /// </para>
    /// </summary>
    public async Task PairAsync()
    {
        if (_step != AddConsoleStep.Link || !State.CanPair)
        {
            return;
        }

        RegistrarAvailability availability = _registrar.CheckAvailability(_family);
        if (!availability.Available)
        {
            Mutate(() => _linkError = string.Format(Strings.Pairing_CryptoUnavailable, availability.Detail));
            return;
        }

        var registration = new ConsoleRegistration(_host, EffectiveAccountId, _passcode, _family);

        await RunPairingAsync(
            token => _registrar.RegisterAsync(registration, token),
            _options.RegistrationTimeout,
            accountRoute: false,
            timeoutMessage: Strings.Pairing_ConsoleTimedOut).ConfigureAwait(false);
    }

    /// <summary>
    /// Attempt the pairing exchange through the signed-in account, with no code.
    ///
    /// <para>
    /// The console's cloud id is resolved here and not by the seam, because it comes from the console list this
    /// flow already fetched alongside the scan — the same value that is stored on the paired console for a
    /// remote wake. Its absence is the one failure worth stating in full: a console that the account does not
    /// list cannot take this route at all, and no amount of retrying changes that.
    /// </para>
    /// </summary>
    public async Task PairWithAccountAsync()
    {
        if (_step != AddConsoleStep.Link || _accountPairing is null || !State.CanPairWithAccount)
        {
            return;
        }

        // A PS4 has no id in the account's list; it is woken without one and named by the member that joins.
        if ((ResolveCloudDeviceId() ?? (AccountWakesFoundConsole ? string.Empty : null)) is not { } cloudDeviceId)
        {
            Mutate(() => _linkError = NotInAccountListMessage);
            return;
        }

        var request = new AccountPairingRequest(_host, EffectiveAccountId, cloudDeviceId, _family);

        await RunPairingAsync(
            token => _accountPairing.PairAsync(request, token),
            _options.AccountPairingTimeout,
            accountRoute: true,
            timeoutMessage: Strings.Pairing_AccountConfirmTimedOut)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Run one pairing attempt, whichever route it takes.
    ///
    /// <para>
    /// Shared because everything except the request itself is identical, and every part of it is easy to get wrong:
    /// cancelling a previous attempt, owning the timeout rather than borrowing one, checking on return that this
    /// attempt is still the current one, and reporting nothing when it is not. A second copy of that dance for
    /// the account route would be a second place for those to regress.
    /// </para>
    /// </summary>
    private async Task RunPairingAsync(
        Func<CancellationToken, Task<ConsoleRegistrationResult>> pair,
        TimeSpan timeout,
        bool accountRoute,
        string timeoutMessage)
    {
        CancelPairing();
        var cts = new CancellationTokenSource(timeout);
        _pairCts = cts;

        Mutate(() =>
        {
            _linkError = null;
            _accountRoute = accountRoute;
            _step = AddConsoleStep.Pairing;
        });

        try
        {
            ConsoleRegistrationResult result = await pair(cts.Token).ConfigureAwait(false);

            if (!ReferenceEquals(_pairCts, cts))
            {
                return; // superseded or disposed while in flight
            }

            if (!result.Succeeded || result.CredentialRecord is null)
            {
                FailBackToLink(FailureCopy.ForPairing(result.FailureReason));
                return;
            }

            PairedConsole paired = BuildRecord(result.CredentialRecord);

            // **Stored here, where it becomes true, and not on the way out of the celebration.**
            //
            // The step that follows says "Paired." and that the console is linked to this PC. With the record
            // only in memory until Finish, that would be a promise abandoning the flow at the celebration — or
            // closing the app, or a crash — could break. The console, meanwhile, HAS registered, so the loss
            // is not symmetric: it believes the pairing exists, we would hold no credential, and recovering
            // means a fresh code off the console's screen.
            //
            // So the surface needs no save. Finish re-stores only when the user typed a different name,
            // which makes it a rename rather than the moment the pairing is committed.
            _store.Upsert(paired);

            Mutate(() =>
            {
                _paired = paired;
                _step = AddConsoleStep.Done;
            });
        }
        catch (OperationCanceledException)
        {
            // A timeout looks the same as a cancel from here; only report if this pairing is still the current
            // one, so leaving the flow does not push an error onto a state nobody is looking at.
            if (ReferenceEquals(_pairCts, cts))
            {
                FailBackToLink(new PlainFailure(timeoutMessage, string.Empty));
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_pairCts, cts))
            {
                FailBackToLink(new PlainFailure(Strings.Pairing_Failed, string.Format(Strings.Pairing_Error, ex.Message)));
            }
        }
        finally
        {
            if (ReferenceEquals(_pairCts, cts))
            {
                _pairCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// Leave the celebration, optionally starting a session — and apply a nickname if one was typed.
    ///
    /// <para>
    /// <b>Not the save.</b> The record went to the store the moment the console registered, because that is
    /// when it became true. This only writes again when the user typed a name that differs from what the
    /// console would be called anyway — otherwise somebody who accepts the prefilled name silently gets it
    /// pinned, and it stops tracking the console if the console is ever renamed.
    /// </para>
    /// </summary>
    public void Finish(string typedName, bool connect)
    {
        if (_paired is null)
        {
            return;
        }

        string typed = (typedName ?? string.Empty).Trim();
        bool renamed = typed.Length > 0 && typed != _paired.DisplayName;
        PairedConsole toSave = renamed ? _paired with { Nickname = typed } : _paired;

        // Only on a rename. The unnamed case is already stored, byte for byte, from the moment of pairing.
        if (renamed)
        {
            _store.Upsert(toSave);
        }

        // From the setup, the setup comes next, not a stream.
        Completed?.Invoke(new AddConsoleCompletion(toSave, connect && !_options.PartOfSetup));
    }

    /// <summary>
    /// Step back. Refused during the pairing exchange: the console is mid-registration and has consumed a link
    /// code, so walking out leaves it having done that for nothing. Returns false when the flow has nowhere left
    /// to go back to, which the front end reads as "leave the flow entirely".
    /// </summary>
    public async Task<bool> BackAsync()
    {
        switch (_step)
        {
            case AddConsoleStep.Find:
                // Find is the first step, whatever the scan found: the family question comes after a typed
                // address now, never before the list, so there is nothing behind this one to go back to.
                CancelScan();
                await DisposeAsync().ConfigureAwait(false);
                return false;

            case AddConsoleStep.Family when _pendingHost is not null:
                // Asked about a typed address: back to the address, to fix it.
                Mutate(() =>
                {
                    _pendingHost = null;
                    _familyNote = null;
                    _step = AddConsoleStep.Find;
                    _manualEntryOpen = true;
                });
                return true;

            case AddConsoleStep.Link:
                // Back to the results already found rather than a fresh scan, which would discard what the
                // user had just waited for.
                Mutate(() => _step = AddConsoleStep.Find);
                return true;

            case AddConsoleStep.Pairing:
                return true; // handled, but deliberately does nothing

            default:
                await DisposeAsync().ConfigureAwait(false);
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancelScan();
        CancelPairing();

        // The one thing that does end the cloud lookup other than a newer one: the flow itself going away.
        CancellationTokenSource? cloud = _cloudCts;
        _cloudCts = null;
        cloud?.Cancel();
        cloud?.Dispose();

        await Task.CompletedTask.ConfigureAwait(false);
    }

    // ---- internals -----------------------------------------------------------------------------

    private Task EnterFindAsync()
    {
        Mutate(() =>
        {
            _step = AddConsoleStep.Find;
            _manualEntryOpen = false;
        });
        return StartScanAsync();
    }

    /// <summary>Called inside a Mutate, so it only sets fields.</summary>
    private void EnterLink()
    {
        _step = AddConsoleStep.Link;
        _linkError = null;

        // The route is decided by which button is pressed, and the last press must not colour this one's
        // progress text after a failure sent the user back here.
        _accountRoute = false;
    }

    /// <summary>
    /// Ask whether this build can pair through an account. Never throws: a backend that fails while answering
    /// leaves the code route perfectly usable, so the answer is "not this way", with the reason.
    /// </summary>
    private AccountPairingAvailability ResolveAccountPairingCapability(ConsoleFamily family)
    {
        if (_accountPairing is null)
        {
            return new AccountPairingAvailability(false, NoAccountPairingMessage);
        }

        try
        {
            return _accountPairing.CheckAvailability(family);
        }
        catch (Exception ex)
        {
            return new AccountPairingAvailability(false, string.Format(Strings.Pairing_AccountUnavailable, ex.Message));
        }
    }

    private void FailBackToLink(PlainFailure failure) => Mutate(() =>
    {
        _step = AddConsoleStep.Link;
        _linkError = failure.Message;
        _linkErrorDetail = failure.Technical;
    });

    private async Task StartScanAsync()
    {
        CancelScan();

        // Read here, on the caller's thread and outside any closure, as the other file reads in this flow are.
        IReadOnlyList<PairedConsole> stored;
        try
        {
            stored = _store.Load();
        }
        catch (Exception)
        {
            stored = [];
        }

        var cts = new CancellationTokenSource();
        _scanCts = cts;

        Mutate(() =>
        {
            _stored = stored;
            Discovered.Clear();
            _isScanning = true;
            _scanFoundNothing = false;
            _findSubheading = ScanningMessage;
            SyncAccountRows();
        });

        var completion = new TaskCompletionSource();
        IDisposable? subscription = null;

        // Runs alongside the scan rather than before it: it must never delay results appearing, and a cloud
        // that is slow or down must not stop a purely local pairing from working. Not awaited anywhere and not
        // tied to this scan's lifetime — see _cloudCts.
        StartCloudConsoleLookup();

        try
        {
            subscription = _scanner.Scan(_options.SearchWindow, cts.Token).Subscribe(
                new AnonymousObserver<DiscoveredConsole>(
                    // Freshness is judged when the result ARRIVES, not when the mutation drains. Same reason as
                    // the finally below: Mutate posts, so a check written inside the closure runs later — and by
                    // then the scan may have ended and cleared _scanCts, which would silently discard results
                    // that were perfectly valid when they came in.
                    onNext: console =>
                    {
                        if (IsCurrentScan(cts))
                        {
                            Mutate(() => Accept(console));
                        }
                    },
                    // A scanner that faults has still told us about whatever answered first; report it as an
                    // outcome rather than throwing out of a background subscription.
                    onError: _ => completion.TrySetResult(),
                    onCompleted: () => completion.TrySetResult()));

            // A cancelled subscription may raise neither OnCompleted nor OnError, which would leave this await
            // hanging forever.
            using CancellationTokenRegistration registration =
                cts.Token.Register(() => completion.TrySetResult());

            // The window is the authority on how long a scan lasts; a terminal signal from the scanner is only a
            // fast path. Waiting solely for the signal is what left the spinner up forever in a live run: the
            // discovery producer swallows OperationCanceledException and then raises neither OnCompleted nor
            // OnError, so a single family going quiet meant the scan never appeared to end. A backstop the flow
            // owns cannot be defeated by anything a transport does.
            await Task.WhenAny(completion.Task, DelayQuietly(_options.SearchWindow + ScanGrace, cts.Token))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Decided now, not inside the callback — see the note in the finally below.
            bool faultedScanIsCurrent = ReferenceEquals(_scanCts, cts);
            Mutate(() =>
            {
                if (faultedScanIsCurrent)
                {
                    _findSubheading = string.Format(Strings.Pairing_SearchFailed, ex.Message);
                }
            });
        }
        finally
        {
            subscription?.Dispose();

            // "Is this scan still the current one?" is answered HERE, synchronously, and the answer is captured.
            // Mutate only runs inline when the caller is already on the UI thread; off it — which is where this
            // continuation always lands — it POSTS, so anything the closure reads is read later. Releasing
            // ownership below would then have already nulled _scanCts, the closure's guard would fail, and
            // _isScanning would never be lowered, which keeps the progress bar up: a correct guard, evaluated
            // after the state it guards against has changed.
            bool isCurrent = ReferenceEquals(_scanCts, cts);

            // Release ownership before disposing. Skipping this leaves _scanCts referencing a disposed source once
            // a scan has run to completion, and the next CancelScan() throws ObjectDisposedException.
            if (isCurrent)
            {
                _scanCts = null;
            }

            Mutate(() =>
            {
                if (!isCurrent)
                {
                    return;
                }

                _isScanning = false;
                DescribeScanOutcome();
            });

            cts.Dispose();
        }
    }

    /// <summary>
    /// Whether <paramref name="scan"/> is still the scan the flow cares about. The one place that question is
    /// asked, and it must always be asked synchronously with the event being judged — never from inside a posted
    /// closure, which would evaluate it against whatever the state has become by drain time.
    /// </summary>
    private bool IsCurrentScan(CancellationTokenSource scan)
        => ReferenceEquals(_scanCts, scan) && !scan.IsCancellationRequested;

    /// <summary>
    /// Accept one discovery result — the single place results enter the list, so deduplication and ordering have
    /// exactly one home. Freshness has already been decided by the caller.
    /// </summary>
    private void Accept(DiscoveredConsole console)
    {
        if (Discovered.Any(d => d.Console.IpAddress.Equals(console.IpAddress)))
        {
            return;
        }

        // The family the user picked first, then everything else — their console is almost certainly the one
        // they said it was, and it should not be listed below one they were not looking for.
        //
        // Only when they actually picked one. Ordering by the assumed default would sort a mixed list on a
        // preference nobody expressed, which is worse than arrival order because it looks deliberate.
        DiscoveredConsoleCard card = DiscoveredConsoleCard.From(console, IsOnAccount(console), StoredAs(console));
        int insertAt = _chosenFamily is { } chosen && card.Family == chosen
            ? Discovered.Count(d => d.Family == chosen)
            : Discovered.Count;
        Discovered.Insert(insertAt, card);

        // It answered here, so it leaves the account rows below: each console once.
        SyncAccountRows();
    }

    /// <summary>The account lists a console of this name (an ambiguous name counts as no).</summary>
    private bool IsOnAccount(DiscoveredConsole console)
        => CloudConsoleMatch.Resolve(_cloudConsoles, console.DisplayName) is not null;

    /// <summary>The stored console this one already is: by the id it reports, or by its address.</summary>
    private PairedConsole? StoredAs(DiscoveredConsole console)
    {
        string address = console.IpAddress.ToString();
        return _stored.FirstOrDefault(p =>
            (console.Id is { Length: > 0 } id
             && (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(p.HostId, id, StringComparison.OrdinalIgnoreCase)))
            || string.Equals(p.Host, address, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Re-read each row against the account, which answers after the network often enough. Called inside a
    /// Mutate. A row is replaced only when what it says changes, so focus moves as little as it can.
    /// </summary>
    private void RefreshDiscoveredRows()
    {
        for (int i = 0; i < Discovered.Count; i++)
        {
            DiscoveredConsoleCard row = Discovered[i];
            bool onAccount = IsOnAccount(row.Console);
            if (row.OnAccount != onAccount)
            {
                Discovered[i] = DiscoveredConsoleCard.From(row.Console, onAccount, row.Added);
            }
        }
    }

    /// <summary>
    /// Bring <see cref="OnAccount"/> up to date: the account's consoles that aren't added, of a family Ripcord
    /// knows, and that didn't answer here. A dismissed suggestion is listed all the same: this page is where the
    /// player came to add a console. Called inside a Mutate; rows already shown keep their view-model, so one
    /// that is mid-Add keeps saying so.
    /// </summary>
    private void SyncAccountRows()
    {
        if (_suggest is null)
        {
            return;
        }

        List<CloudConsole> wanted = ConsoleSuggestions.For(_stored, _cloudConsoles, [])
            .Where(c => !Discovered.Any(d => string.Equals(
                d.Console.DisplayName, c.Name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (SuggestedConsoleViewModel row in OnAccount.ToList())
        {
            if (!wanted.Any(c => string.Equals(c.Id, row.Id, StringComparison.OrdinalIgnoreCase)))
            {
                OnAccount.Remove(row);
            }
        }

        foreach (CloudConsole console in wanted)
        {
            if (OnAccount.Any(r => string.Equals(r.Id, console.Id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            SuggestedConsoleViewModel row = _suggest(console);

            // Added through the account: the flow is done, and the page goes to the new card.
            row.Added += paired => Completed?.Invoke(new AddConsoleCompletion(paired, ConnectNow: false));
            OnAccount.Add(row);
        }
    }

    /// <summary>Called inside a Mutate, so it only sets fields.</summary>
    private void DescribeScanOutcome()
    {
        if (Discovered.Count == 0)
        {
            // Nothing answered. The page stays on the list, which may still hold the account's consoles, and
            // what it says comes from Compose, which knows whether the account has answered and how. The
            // address box opens; the family is asked after an address is typed, not before (UseTypedAddress).
            _findSubheading = Strings.Pairing_NothingAnswered;
            _scanFoundNothing = true;
            _manualEntryOpen = true;
            return;
        }

        // Something answered, so the scan has told us what it is. Anybody who reaches the link step from here
        // never sees the family question.
        _scanFoundNothing = false;

        _findSubheading = Discovered.Any(d => d.Family != _family)
            ? Strings.Pairing_PickConsoleMixedFamilies
            : Strings.Pairing_PickConsole;
    }

    /// <summary>
    /// Begin (or restart) the account console-list lookup. Fire-and-forget by design: nothing waits for it, and
    /// <see cref="FetchCloudConsolesAsync"/> cannot fault, so there is no task worth holding.
    /// </summary>
    private void StartCloudConsoleLookup()
    {
        if (_account?.Current is null)
        {
            return;
        }

        CancellationTokenSource? previous = _cloudCts;
        var cts = new CancellationTokenSource();
        _cloudCts = cts;

        // Superseded, not merely ignored: a search-again means the previous answer is no longer the one being
        // asked for, and the old request should stop rather than race the new one.
        previous?.Cancel();
        previous?.Dispose();

        _ = FetchCloudConsolesAsync(cts);
    }

    /// <summary>
    /// Fetch the account's console list, if signed in. Never throws and never reports: this is entirely
    /// optional enrichment, and a user pairing a console on their own sofa should not see a cloud error.
    /// </summary>
    private async Task FetchCloudConsolesAsync(CancellationTokenSource own)
    {
        try
        {
            IReadOnlyList<CloudConsole> consoles = await _account!
                .ListConsolesAsync(own.Token)
                .ConfigureAwait(false);

            // Freshness judged here, synchronously, as the result arrives: Mutate posts, so a check written
            // inside the closure runs later. The question is whether THIS lookup is still the current one,
            // not whether the scan that started it is: the user picking a console ends the scan and must not
            // discard an answer that is still good.
            //
            // Applied THROUGH Mutate, not assigned directly: this continuation is not on the dispatcher
            // thread, and every field here is written on that thread alone. And whether the account already
            // knows this console decides whether account pairing is offered, so a list that lands while the
            // user is on the link step has to recompose the state.
            if (ReferenceEquals(_cloudCts, own))
            {
                Mutate(() =>
                {
                    _cloudConsoles = consoles;
                    _cloudAnswered = true;
                    RefreshDiscoveredRows();
                    SyncAccountRows();
                });
            }
        }
        catch (Exception)
        {
            // Signed out mid-scan, offline, cloud down, or a token that expired. All of them mean "we will not
            // learn the cloud id this time", which costs only the ability to wake this console remotely.
        }
    }

    /// <summary>
    /// The account service's id for the console being paired. The match is shared with the backfill that fills
    /// the id in on stored consoles that lack one — see <see cref="CloudConsoleMatch"/> for the matching rule
    /// and why an ambiguous match deliberately yields nothing.
    /// </summary>
    private string? ResolveCloudDeviceId() => ResolveCloudConsole()?.Id;

    /// <summary>
    /// The account service's record for the console being paired, or null when it does not know it (or knows
    /// two by the same name, which yields nothing rather than a guess).
    ///
    /// <para>
    /// Wanted for its flags as much as its id. <c>RemotePlayEnabled</c> and <c>CanWakeRemotely</c> decide
    /// whether the account route can work at all and whether it can work on a sleeping console; the record
    /// merely existing is not enough to offer the route.
    /// </para>
    /// </summary>
    private CloudConsole? ResolveCloudConsole()
        => CloudConsoleMatch.Resolve(_cloudConsoles, _selected?.Console.DisplayName);

    /// <summary>The signed-in account's name in parentheses, or nothing when it has none to show.</summary>
    private string FormatAccountName()
    {
        string? name = _account?.Current?.DisplayName;
        return string.IsNullOrWhiteSpace(name) ? string.Empty : $" ({name})";
    }

    private PairedConsole BuildRecord(byte[] credentialRecord)
        => NewPairing.Record(
            _selected?.Console, _host, _family, _store.EncodeBlob(credentialRecord), ResolveCloudDeviceId(),
            DateTimeOffset.UtcNow);

    /// <summary>
    /// A delay that ends quietly when cancelled, so it can be raced with <c>Task.WhenAny</c> without leaving a
    /// faulted task nobody observes.
    /// </summary>
    private async Task DelayQuietly(TimeSpan span, CancellationToken cancellationToken)
    {
        try
        {
            await _delay(span, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Abandon the current scan, if any.
    ///
    /// <para>
    /// Clears <c>_isScanning</c> here rather than leaving it to the scan's own completion path, because an
    /// abandoned scan never reaches that path: the flag is only ever lowered by the scan that owns it, and this
    /// one has just been disowned. Left set, the Find step comes back with a spinner that never stops and a
    /// disabled Search-again button — as soon as a user picks a console before the search window closes, which
    /// is most of the time.
    /// </para>
    /// </summary>
    private void CancelScan()
    {
        CancellationTokenSource? cts = _scanCts;
        _scanCts = null;

        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        Mutate(() => _isScanning = false);
    }

    private void CancelPairing()
    {
        CancellationTokenSource? cts = _pairCts;
        _pairCts = null;
        cts?.Cancel();
    }

    protected override AddConsoleFlowState Compose()
    {
        string name = _selected?.DisplayName ?? _host;

        // Offered whenever someone is signed in — and only then, because the route IS the account. A build with
        // no credential never has a signed-in account, so it never reaches this and the code route is all it
        // shows, exactly as before. Enabled is the stricter question: the constants have to be present and the
        // account has to already know this console.
        bool accountPairingOffered = _accountPairing is not null && AccountIdIsAutomatic;
        bool accountCapable = _accountPairingCapability?.Available ?? false;
        CloudConsole? cloudConsole = ResolveCloudConsole();
        bool consoleKnownToAccount = cloudConsole is not null || AccountWakesFoundConsole;

        // Two flags the account's own record carries. Appearing in the list says only that the account
        // has seen the console; offering the route on that alone costs sixty seconds of waiting and then
        // a message about a registration seed. They are not the same kind of fact:
        //
        //   RemotePlayEnabled  false → the route cannot work. Fixable, on the console.
        //   CanWakeRemotely    false → the route works on an AWAKE console. A condition, not a refusal.
        //
        // Both default to true when the account does not know the console, because then it is
        // consoleKnownToAccount that has the answer and these would otherwise say something false about a
        // record that does not exist.
        bool remotePlayEnabled = cloudConsole?.RemotePlayEnabled ?? true;
        bool canWakeRemotely = cloudConsole?.CanWakeRemotely ?? true;

        // Signing in is POSSIBLE but has not happened. Every question above asks whether the account route is
        // available to somebody already signed in, so all of them are false here - and on those alone the step
        // would say nothing at all about the account, leaving a first-time user hunting for an account id by
        // hand.
        //
        // So sign-in is offered, phrased as what it saves them. It is an invitation and not a requirement,
        // which is why it says what it buys rather than what is missing.
        bool couldSignIn = _account is not null && _accountPairing is not null && !AccountIdIsAutomatic;

        // Sign-in leads until it is declined. Computed once, because the form's visibility is its exact
        // inverse and deriving the two separately is how they come to disagree.
        bool signInLeads = couldSignIn && Route == PairingRoute.Code && !_codeRouteRevealed;

        // Nothing answered here. What to say depends on the account: it has consoles to offer below, it answered
        // with none, or nobody is signed in to ask. Composed here rather than when the scan ended, because the
        // account often answers after the network does.
        bool foundNothing = _scanFoundNothing && !_isScanning && Discovered.Count == 0;
        bool accountOffers = OnAccount.Count > 0;
        bool accountListsNone = AccountIdIsAutomatic && _cloudAnswered && !accountOffers;
        bool findSignInLeads = foundNothing && !accountOffers
            && _account is { CanSignIn: true } && !AccountIdIsAutomatic;
        string findSubheading = !foundNothing
            ? _findSubheading
            : accountOffers
                ? Strings.Pairing_NothingHereButAccount
                : accountListsNone
                    ? Strings.Pairing_NothingAnywhere
                    : Strings.Pairing_NothingOnNetwork;
        string findChecks = !foundNothing || accountOffers
            ? string.Empty
            : accountListsNone
                ? Strings.Pairing_FindChecks + "\n\n" + Strings.Pairing_AccountListsNoConsole
                : Strings.Pairing_FindChecks;

        return new AddConsoleFlowState(
            Step: _step,

            // THREE dashes, not four, and they are the mark's own three.
            //
            // Pairing shares the link step's dash: it is the same step from the user's point of view, just
            // the part they are not doing anything during. Family shares FIND's, because discovery leads
            // and the family question is the exception rather than a stage - it appears only on the manual
            // path and when a scan finds nothing, and counting it as its own step would make the common
            // journey look like it skipped one.
            //
            // Four equal dashes would be a progress bar. Three uneven ones are the trail from the mark, which is
            // the same shape the connect sequence fills in and the celebration assembles.
            ReachedDash: _step switch
            {
                AddConsoleStep.Family or AddConsoleStep.Find => 1,
                AddConsoleStep.Link or AddConsoleStep.Pairing => 2,
                _ => 3,
            },
            Family: _family,
            FamilyNote: _familyNote,
            // Generic until somebody has actually chosen. "Looking for your PS5" on the way in would be the
            // app telling the user what they are looking for on the strength of a default.
            FindHeading: _chosenFamily is { } chosen
                ? string.Format(Strings.Pairing_LookingFor, chosen.ShortName)
                : Strings.Pairing_LookingForAny,
            FindSubheading: findSubheading,
            IsScanning: _isScanning,
            ManualEntryOpen: _manualEntryOpen,
            LinkHeading: string.Format(Strings.Pairing_LinkHeading, name),

            // Sending someone to a menu that does not exist on their console is the fastest way to lose them.
            ConsoleStepsText: _family == ConsoleFamily.Ps4
                ? Strings.Pairing_ConsoleStepsLegacy
                : Strings.Pairing_ConsoleSteps,

            // Enabled once both fields could plausibly be right. A disabled button that explains itself beats a
            // validation error after the fact.
            // Route-aware: the account route needs no code, so gating its button on eight digits nobody was
            // asked for is how a working action arrives disabled.
            CanPair: Route == PairingRoute.Account
                ? accountPairingOffered && accountCapable && consoleKnownToAccount
                : _passcode.Length >= _options.MinimumPasscodeLength && EffectiveAccountId.Length > 0,

            AccountPairingOffered: accountPairingOffered,
            CanPairWithAccount: accountPairingOffered && accountCapable && consoleKnownToAccount
                                && remotePlayEnabled,

            Route: Route,

            // Only worth asking when both can actually work. Where the account route cannot, the step shows
            // the code route without putting a decision in front of someone who has none to make.
            RouteChoiceOffered: accountPairingOffered && accountCapable && consoleKnownToAccount,
            SwitchRouteLabel: Route == PairingRoute.Account
                ? Strings.Pairing_UseCodeInstead
                : Strings.Pairing_UseAccountInstead,
            // The invitation, on the code route only. Offered beside the code route rather than instead of it:
            // somebody who came here to type the code on their screen should not be stopped to sign in.
            // The QUIET one, beside the account-id field, and only once the form is up. It must not appear
            // alongside the lead offer below: the two say different things because they sit in different
            // places, and the lead's "no code to fetch" would be a contradiction above a code box.
            SignInInvitation: couldSignIn && Route == PairingRoute.Code && _codeRouteRevealed
                ? Strings.Pairing_SignInFillsField
                : string.Empty,

            SignInActionLabel: Strings.Pairing_SignInAction,
            CodeRouteLabel: Strings.Pairing_UseCodeAnyway,
            SignInLeadText: Strings.Pairing_SignInSaves,

            // Withheld only while something is being offered INSTEAD. Keyed off the offer rather than off
            // being signed out, because those are not the same question: a build with no account tier has
            // nobody to sign in, and hiding the form there left a step that showed nothing and offered
            // nothing. A test caught it.
            CodeEntryShown: Route == PairingRoute.Code && !signInLeads,

            SignInLeads: signInLeads,
            SignInError: _signInError ?? string.Empty,
            // At Done the record is already on disk, so this is not a save button - it is the thing the
            // player came for, named as such. It was the literal string "Save & connect" in the page's
            // code-behind, past the catalogue entirely.
            PairActionLabel: _step == AddConsoleStep.Done
                ? _options.PartOfSetup ? Strings.Pairing_ContinueSetup : Strings.Pairing_PlayNow
                : Route == PairingRoute.Account
                    ? Strings.Pairing_ActionWithAccount
                    : Strings.Pairing_ActionWithCode,

            DoneActionLabel: Strings.Pairing_DoneAction,

            // Three different things to say, and the difference matters: one is an invitation, one is fixable on
            // the console, and one is a property of the build the user cannot do anything about.
            // Suppressed on the code route: "no code needed" above a box asking for one is a contradiction.
            // The reasons the account route is *unavailable* still show, because
            // those explain why there is no choice rather than describing a route being taken.
            AccountPairingNote: !accountPairingOffered
                ? string.Empty
                : !accountCapable
                    ? _accountPairingCapability?.Detail ?? NoAccountPairingMessage
                    : !consoleKnownToAccount
                        ? NotInAccountListMessage

                        // Ordered fatal-before-conditional. Remote play being off stops the route; not being
                        // allowed to wake the console only requires that it is already on.
                        : !remotePlayEnabled
                            ? string.Format(Strings.Pairing_RemotePlayOff, name)
                            : Route != PairingRoute.Account
                                ? string.Empty
                                : canWakeRemotely
                                    ? string.Format(Strings.Pairing_NoCodeNeeded, name)
                                    : string.Format(Strings.Pairing_NoCodeNeededButAwake, name),

            // Caution for both of the console-side answers, and they are the two that carry an instruction:
            // one says turn a setting on, the other says turn the console on. Positive only when the route is
            // available with nothing attached; everything else is Neutral, because a build without the
            // constants and a console the account has not seen are not faults of the user's.
            AccountPairingNoteTone: !accountPairingOffered || !accountCapable || !consoleKnownToAccount
                ? StatusTone.Neutral
                : !remotePlayEnabled || (Route == PairingRoute.Account && !canWakeRemotely)
                    ? StatusTone.Caution
                    : Route == PairingRoute.Account
                        ? StatusTone.Positive
                        : StatusTone.Neutral,

            // When signed in, the account id stops being something the user has to find. This is the whole point
            // of the account tier for someone who only ever plays on their own network.
            AccountIdIsAutomatic: AccountIdIsAutomatic,
            AccountIdNote: AccountIdIsAutomatic
                ? string.Format(Strings.Pairing_UsingSignedInAccount, FormatAccountName())
                : Strings.Pairing_SignInToAutofill,
            LinkError: _linkError,
            LinkErrorDetail: _linkError is null ? string.Empty : _linkErrorDetail,
            PairingStatus: _accountRoute
                ? string.Format(Strings.Pairing_WaitingForAccountConfirm, name)
                : string.Format(Strings.Pairing_Registering, name),

            // The code route asks the user to leave something on screen; the account route asks nothing of them
            // and takes longer. Telling someone to keep a code visible when they never entered one is the kind
            // of leftover that makes people go and look for a code.
            PairingHint: _accountRoute
                ? Strings.Pairing_HintAccountRoute
                : Strings.Pairing_HintCodeRoute,

            // Live everywhere except during the exchange. On the first step Back means "leave the flow", which is
            // a perfectly good thing to want, so it stays enabled rather than being a dead button on arrival.
            // On Done the console is already paired and going back would mean re-pairing it.
            CanGoBack: _step is not (AddConsoleStep.Pairing or AddConsoleStep.Done),

            // The same answer BackAsync gives: Link goes back to the results, the family question asked about a
            // typed address goes back to the address, and Find is first.
            HasPreviousStep: _step == AddConsoleStep.Link
                || (_step == AddConsoleStep.Family && _pendingHost is not null),
            SuggestedName: _paired?.DisplayName ?? string.Empty,
            DoneSubtext: _paired is null
                ? string.Empty
                : string.Format(Strings.Pairing_DoneSubtext, _paired.DisplayName),
            FindSignInLeads: findSignInLeads,
            FindSignInText: findSignInLeads ? Strings.Pairing_SignInEverywhere : string.Empty,
            FindChecks: findChecks);
    }
}
