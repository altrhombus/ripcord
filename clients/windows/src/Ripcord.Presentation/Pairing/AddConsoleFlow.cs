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
/// no page under it, so it runs in tests without hardware. Three rules:
///
/// <para>
/// 1. Every asynchronous transition returns a Task, the scan included, so a caller can await it.
/// </para>
///
/// <para>
/// 2. A discovery result that lands after its scan ended is dropped. <see cref="IsCurrentScan"/> is the one
/// generation check, asked synchronously as each event happens, never from inside a posted closure.
/// </para>
///
/// <para>
/// 3. Leaving mid-pairing cancels the request: <see cref="DisposeAsync"/> cancels the flow's cancellation
/// sources.
/// </para>
/// </summary>
public sealed class AddConsoleFlow : ObservableState<AddConsoleFlowState>, IAsyncDisposable
{
    private readonly IConsoleScanner _scanner;
    private readonly IConsoleRegistrar _registrar;
    private readonly IPairedConsoleStore _store;
    private readonly AddConsoleFlowOptions _options;

    // The page has gone (DisposeAsync). Read and written on the UI thread.
    private bool _left;

    /// <summary>Opened from the first-run setup (<see cref="AddConsoleFlowOptions.PartOfSetup"/>).</summary>
    public bool IsPartOfSetup => _options.PartOfSetup;

    /// <summary>
    /// The signed-in account, when there is one. Null changes nothing except who supplies the account id.
    /// </summary>
    private readonly IAccountSession? _account;

    /// <summary>
    /// Pairing through the account, when the graph composed one. Null leaves only the code route.
    /// </summary>
    private readonly IAccountConsolePairing? _accountPairing;

    /// <summary>
    /// The flow opens on the scan. A found console reports its own family; the family step is only for a
    /// hand-typed address.
    /// </summary>
    private AddConsoleStep _step = AddConsoleStep.Find;

    /// <summary>
    /// The family to prefer, for result ordering and for the account-pairing capability question. Always
    /// concrete.
    /// </summary>
    private ConsoleFamily _family = ConsoleFamily.Ps5;

    /// <summary>
    /// The family the user chose, or null until they do. While null, the scan heading names no family and
    /// <see cref="Accept"/> prefers none.
    /// </summary>
    private ConsoleFamily? _chosenFamily;

    /// <summary>
    /// A scan has finished and found nothing. Selecting a family after that must not start another scan: the
    /// scanner is family-agnostic and would find the same nothing.
    /// </summary>
    private bool _scanFoundNothing;

    /// <summary>
    /// The code form has been asked for. Until then, for somebody not signed in, sign-in leads and the link
    /// to the code form is always offered.
    /// </summary>
    private bool _codeRouteRevealed;

    /// <summary>
    /// Why a sign-in started from this flow could not run, or null. Not set when the user cancelled.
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
    /// Whether this build can pair through an account, answered once on arrival at the link step. Cached
    /// because the answer reads files and <c>Compose</c> runs on every state change.
    /// </summary>
    private AccountPairingAvailability? _accountPairingCapability;

    /// <summary>Which route the in-flight pairing is taking, so the progress text can say the right thing.</summary>
    private bool _accountRoute;

    /// <summary>
    /// The account id used for pairing: the signed-in account's when there is one, otherwise whatever was
    /// typed. Derived on each read, so signing in while the flow is open takes effect.
    /// </summary>
    private string EffectiveAccountId
        => AccountIdIsAutomatic ? _account!.Current!.AccountId : _typedAccountId;

    /// <summary>Whether the account id comes from a signed-in account, not from the user.</summary>
    private bool AccountIdIsAutomatic
        => _account?.Current is { AccountId.Length: > 0 };

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _pairCts;

    /// <summary>
    /// The account console-list lookup. It must not use the scan's token: picking a console cancels the scan,
    /// and the lookup must still answer, because it supplies the console's cloud id and decides whether
    /// account pairing is offered.
    /// </summary>
    private CancellationTokenSource? _cloudCts;

    /// <summary>
    /// The account's consoles as the cloud reports them, fetched alongside the local scan when signed in.
    /// Used to resolve a console's cloud id, which remote wake needs, and to decide the route.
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
    /// A typed address waiting for the family question, the one place that question is asked.
    /// </summary>
    private string? _pendingHost;

    /// <summary>Builds a row for a console on the account that didn't answer here. Null: no such rows.</summary>
    private readonly Func<CloudConsole, SuggestedConsoleViewModel>? _suggest;

    private static string ScanningMessage => Strings.Pairing_ScanningHint;

    private static string NoAccountPairingMessage => Strings.Pairing_NoAccountPairing;

    /// <summary>
    /// Why a signed-in user still cannot take the account route: the account only lists a console once it has
    /// been signed in to with that account.
    /// </summary>
    private static string NotInAccountListMessage => Strings.Pairing_NotInAccountList;

    /// <summary>
    /// How long past the search window to keep waiting for the scanner to say it has finished.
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
    /// Consoles found so far, in display order. An observable collection, not part of the state record, so a
    /// new result does not rebuild the list and lose gamepad focus.
    /// </summary>
    public ObservableCollection<DiscoveredConsoleCard> Discovered { get; } = [];

    /// <summary>
    /// Consoles on the account that didn't answer on this network and aren't added, shown under
    /// <see cref="Discovered"/> as the same list (docs/console-flow.md, "The add page is one list"). Each adds with
    /// one press. A row here has no address; a console that answers on this network moves out of this list, so
    /// each console is listed once.
    /// </summary>
    public ObservableCollection<SuggestedConsoleViewModel> OnAccount { get; } = [];

    /// <summary>
    /// Raised once, on the dispatcher, when the flow ends with a saved console. Navigation stays with the front
    /// end.
    /// </summary>
    public event Action<AddConsoleCompletion>? Completed;

    // ---- transitions ---------------------------------------------------------------------------

    /// <summary>
    /// Begins the flow and starts the scan. Call it after subscribing to changes.
    /// </summary>
    public Task StartAsync() => EnterFindAsync();

    /// <summary>
    /// Begins at a console the console list already found on this network: its link step at once, as if it had
    /// been picked from this page's own list (docs/console-flow.md, step 1). It is in the list too, so Back
    /// leads to it; the scan stops as a pick stops it.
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
    /// Chooses a family. An unselectable one shows its caveat and goes no further. A selectable one shows any
    /// caveat and proceeds: to the link step for a pending typed address, to the typed-address panel when a
    /// scan has already found nothing, otherwise to a scan.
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

        // Straight to the typed-address panel when a scan has already come back empty.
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

    /// <summary>Shows the code form.</summary>
    public void RevealCodeRoute() => Mutate(() => _codeRouteRevealed = true);

    /// <summary>
    /// A sign-in the user started from this flow has finished. The flow must be told: it reads the account
    /// live but does not subscribe to it, so nothing else recomposes the state. On success the console-list
    /// lookup starts.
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

    /// <summary>Searches again from scratch, discarding what the previous scan found.</summary>
    public Task RescanAsync() => StartScanAsync();

    /// <summary>Reveals the type-an-address panel. Also opened automatically when a scan finds nothing.</summary>
    public void OpenManualEntry() => Mutate(() => _manualEntryOpen = true);

    /// <summary>
    /// Uses a hand-typed address. Asks for the family first when none has been chosen; a chosen family is kept.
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

        // Resolved here, not inside the closure: Mutate posts, and this reads files.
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
    /// Picks a console from the scan. Its family, name, host id and firmware come with it, and its own family
    /// replaces the one the user chose. An already-added console completes the flow at its card instead.
    /// </summary>
    public void SelectDiscovered(DiscoveredConsoleCard card)
    {
        ArgumentNullException.ThrowIfNull(card);

        CancelScan();

        // Already one of the player's consoles: to its card, never a second pairing. Linking it again in place
        // is a card's job (docs/console-flow.md, step 4).
        if (card.Added is { } added)
        {
            Completed?.Invoke(new AddConsoleCompletion(added, ConnectNow: false));
            return;
        }

        // The card's own family, not _family, which is only assigned inside the closure below.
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
    /// Updates the link-code and account fields, which together decide whether Pair is offered. The account id
    /// is ignored while it comes from a signed-in account: the hidden field still raises change events, and an
    /// empty one must not overwrite it.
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
    /// The route the user picked, or null while they have not, in which case the flow follows availability
    /// (<see cref="DefaultRoute"/>). Sticky once chosen.
    /// </summary>
    private PairingRoute? _chosenRoute;

    /// <summary>The route the link step is set up for right now.</summary>
    public PairingRoute Route => _chosenRoute ?? DefaultRoute;

    private PairingRoute DefaultRoute =>
        _accountPairing is not null && AccountIdIsAutomatic
        && (_accountPairingCapability?.Available ?? false)
        // Remote play switched off on the console makes this route impossible. Being unable to wake the
        // console does not: an awake console pairs normally.
        && (ResolveCloudConsole() is { RemotePlayEnabled: true } || AccountWakesFoundConsole)
            ? PairingRoute.Account
            : PairingRoute.Code;

    /// <summary>
    /// A PS4 at a known address that the account's list doesn't name, which is every PS4: the list is asked
    /// for PS5s only. The account wakes one by a call that names no console, so the route needs only the
    /// address it was found at (docs/console-flow.md).
    /// </summary>
    private bool AccountWakesFoundConsole =>
        _family == ConsoleFamily.Ps4 && !string.IsNullOrEmpty(_host) && ResolveCloudConsole() is null;

    /// <summary>Picks a route. No-op mid-pairing.</summary>
    public void SelectRoute(PairingRoute route)
    {
        if (State.IsPairing)
        {
            return;
        }

        Mutate(() =>
        {
            _chosenRoute = route;

            // Clear a typed code, so a later switch back does not commit abandoned digits.
            if (route == PairingRoute.Account)
            {
                _passcode = string.Empty;
            }

            _linkError = null;
        });
    }

    /// <summary>Commits the link step by whichever route it is set up for.</summary>
    public Task PairBySelectedRouteAsync()
        => Route == PairingRoute.Account ? PairWithAccountAsync() : PairAsync();

    /// <summary>
    /// Attempts the pairing exchange with the code from the console's screen. Availability is checked first,
    /// so a build that cannot pair reports on the link step.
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
            string detail = availability.Detail;
            Mutate(() =>
            {
                _linkError = Strings.Pairing_CryptoUnavailable;
                _linkErrorDetail = detail;
            });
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
    /// Attempts the pairing exchange through the signed-in account, with no code. The console's cloud id comes
    /// from the console list this flow fetched; a console the account does not list cannot take this route,
    /// except a PS4 at a known address.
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
    /// Runs one pairing attempt on either route: cancels a previous attempt, owns the timeout, and reports
    /// nothing when this attempt is no longer the current one on return.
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

            // Stored here, not in Finish: the console has registered, and losing the record to a closed
            // window or a crash would need a fresh code to recover. A console already stored keeps its card.
            PairedConsole paired = _store.Add(BuildRecord(result.CredentialRecord));

            Mutate(() =>
            {
                _paired = paired;
                _step = AddConsoleStep.Done;
            });
        }
        catch (OperationCanceledException)
        {
            // A timeout looks the same as a cancel from here; report only if this pairing is still current.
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
    /// Leaves the last step, optionally starting a session. The record was stored when the console registered;
    /// this writes again only when the typed name differs from the console's display name, so an accepted
    /// prefilled name is not pinned as a nickname.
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

        // Only on a rename; the record is already stored.
        if (renamed)
        {
            _store.Update(toSave.Id, stored => stored with { Nickname = typed });
        }

        // From the setup, the setup comes next, not a stream.
        Completed?.Invoke(new AddConsoleCompletion(toSave, connect && !_options.PartOfSetup));
    }

    /// <summary>
    /// Steps back. Refused during the pairing exchange, when the console is mid-registration and has consumed a
    /// link code. Returns false when there is nowhere to go back to, which the front end reads as leaving the
    /// flow.
    /// </summary>
    public async Task<bool> BackAsync()
    {
        switch (_step)
        {
            case AddConsoleStep.Find:
                // Find is the first step: there is nothing behind it.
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
                // Back to the results already found, not a fresh scan.
                Mutate(() => _step = AddConsoleStep.Find);
                return true;

            case AddConsoleStep.Pairing:
                return true; // handled; does nothing

            default:
                await DisposeAsync().ConfigureAwait(false);
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _left = true;
        CancelScan();
        CancelPairing();

        // Only a newer lookup or the flow going away ends the cloud lookup.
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

        // Reset, so the last attempt's route does not colour the next one's progress text.
        _accountRoute = false;
    }

    /// <summary>
    /// Asks whether this build can pair through an account. Never throws: a backend that fails while answering
    /// is reported as unavailable, with the reason.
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
            System.Diagnostics.Debug.WriteLine($"[Ripcord] account pairing availability failed: {ex.Message}");
            return new AccountPairingAvailability(false, Strings.Pairing_AccountUnavailable);
        }
    }

    /// <summary>
    /// Stops waiting for the console to confirm this PC through the account, and returns to the link step.
    /// Only that wait can be stopped: it sends nothing more, and it can run for over a minute. The code
    /// route's exchange is seconds long and is left to finish.
    /// </summary>
    public void StopPairing()
    {
        // Decided here, synchronously, not inside a posted closure.
        if (_step != AddConsoleStep.Pairing || !_accountRoute || _pairCts is null)
        {
            return;
        }

        // Clears the current pairing first, so its cancellation reports nothing of its own.
        CancelPairing();
        FailBackToLink(new PlainFailure(Strings.Pairing_Stopped, string.Empty));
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

        // Read here, on the caller's thread and outside any closure.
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

        // Runs alongside the scan, never before it. Not awaited and not tied to this scan's lifetime; see
        // _cloudCts.
        StartCloudConsoleLookup();

        try
        {
            subscription = _scanner.Scan(_options.SearchWindow, cts.Token).Subscribe(
                new AnonymousObserver<DiscoveredConsole>(
                    // Freshness is judged when the result arrives, not inside the posted closure: by then the
                    // scan may have ended and cleared _scanCts.
                    onNext: console =>
                    {
                        if (IsCurrentScan(cts))
                        {
                            Mutate(() => Accept(console));
                        }
                    },
                    // A scanner fault ends the scan as an outcome; whatever answered first is kept.
                    onError: _ => completion.TrySetResult(),
                    onCompleted: () => completion.TrySetResult()));

            // A cancelled subscription may raise neither OnCompleted nor OnError.
            using CancellationTokenRegistration registration =
                cts.Token.Register(() => completion.TrySetResult());

            // The window decides how long a scan lasts; the scanner's terminal signal is only a fast path,
            // because a scanner may never raise one.
            await Task.WhenAny(completion.Task, DelayQuietly(_options.SearchWindow + ScanGrace, cts.Token))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Ripcord] the console scan failed: {ex.Message}");

            // Decided now, not inside the posted closure.
            bool faultedScanIsCurrent = ReferenceEquals(_scanCts, cts);
            Mutate(() =>
            {
                if (faultedScanIsCurrent)
                {
                    _findSubheading = Strings.Pairing_SearchFailed;
                }
            });
        }
        finally
        {
            subscription?.Dispose();

            // Whether this scan is still current is decided here, synchronously, and captured: Mutate posts
            // off the UI thread, and _scanCts is nulled below before the closure runs.
            bool isCurrent = ReferenceEquals(_scanCts, cts);

            // Release ownership before disposing, or the next CancelScan() cancels a disposed source and throws.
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
    /// Whether <paramref name="scan"/> is still the current scan. Ask it synchronously with the event being
    /// judged, never from inside a posted closure.
    /// </summary>
    private bool IsCurrentScan(CancellationTokenSource scan)
        => ReferenceEquals(_scanCts, scan) && !scan.IsCancellationRequested;

    /// <summary>
    /// Accepts one discovery result: the single place results enter the list, deduplicated and ordered.
    /// Freshness has already been decided by the caller.
    /// </summary>
    private void Accept(DiscoveredConsole console)
    {
        if (Discovered.Any(d => d.Console.IpAddress.Equals(console.IpAddress)))
        {
            return;
        }

        // The family the user picked first, then everything else. Arrival order when they picked none.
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
    /// Re-reads each row against the account, which can answer after the network. Called inside a Mutate. A
    /// row is replaced only when what it says changes, to keep focus.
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
    /// Brings <see cref="OnAccount"/> up to date: the account's consoles that aren't added, of a family Ripcord
    /// knows, and that didn't answer here. A dismissed suggestion is listed all the same. Called inside a
    /// Mutate; rows already shown keep their view-model, so one that is mid-Add keeps saying so.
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

            // Added through the account: the flow is done, and the page goes to the new card. An Add still
            // running when the page was left finishes and stores its console, and completes nothing.
            row.Added += paired =>
            {
                if (!_left)
                {
                    Completed?.Invoke(new AddConsoleCompletion(paired, ConnectNow: false));
                }
            };
            OnAccount.Add(row);
        }
    }

    /// <summary>Called inside a Mutate, so it only sets fields.</summary>
    private void DescribeScanOutcome()
    {
        if (Discovered.Count == 0)
        {
            // Nothing answered. The page stays on the list, Compose words the outcome, and the address box
            // opens. The family is asked after an address is typed (UseTypedAddress).
            _findSubheading = Strings.Pairing_NothingAnswered;
            _scanFoundNothing = true;
            _manualEntryOpen = true;
            return;
        }

        _scanFoundNothing = false;

        _findSubheading = Discovered.Any(d => d.Family != _family)
            ? Strings.Pairing_PickConsoleMixedFamilies
            : Strings.Pairing_PickConsole;
    }

    /// <summary>
    /// Begins or restarts the account console-list lookup. Fire-and-forget:
    /// <see cref="FetchCloudConsolesAsync"/> cannot fault.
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

        // The previous lookup is cancelled, not left to race the new one.
        previous?.Cancel();
        previous?.Dispose();

        _ = FetchCloudConsolesAsync(cts);
    }

    /// <summary>
    /// Fetches the account's console list. Never throws and never reports an error: the list is optional.
    /// </summary>
    private async Task FetchCloudConsolesAsync(CancellationTokenSource own)
    {
        try
        {
            IReadOnlyList<CloudConsole> consoles = await _account!
                .ListConsolesAsync(own.Token)
                .ConfigureAwait(false);

            // Freshness is judged here, synchronously, against this lookup, not the scan that started it.
            // Applied through Mutate: this continuation is off the dispatcher thread, and the list changes
            // what the link step offers.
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
            // Signed out, offline, cloud down or an expired token: the cloud id is not learned this time.
        }
    }

    /// <summary>
    /// The account service's id for the console being paired, matched by <see cref="CloudConsoleMatch"/>.
    /// </summary>
    private string? ResolveCloudDeviceId() => ResolveCloudConsole()?.Id;

    /// <summary>
    /// The account service's record for the console being paired, or null when it does not know it or knows
    /// two by the same name. Its <c>RemotePlayEnabled</c> and <c>CanWakeRemotely</c> flags decide whether the
    /// account route can work, and whether it can work on a sleeping console.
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
    /// A delay that ends quietly when cancelled, so it can be raced with <c>Task.WhenAny</c>.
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
    /// Abandons the current scan, if any. Clears <c>_isScanning</c> here, because an abandoned scan's own
    /// completion path no longer lowers it.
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

        // Offered whenever someone is signed in, and only then. Enabled is stricter: the constants must be
        // present and the account must already know this console.
        bool accountPairingOffered = _accountPairing is not null && AccountIdIsAutomatic;
        bool accountCapable = _accountPairingCapability?.Available ?? false;
        CloudConsole? cloudConsole = ResolveCloudConsole();
        bool consoleKnownToAccount = cloudConsole is not null || AccountWakesFoundConsole;

        // Two flags the account's own record carries:
        //
        //   RemotePlayEnabled  false → the route cannot work. Fixable, on the console.
        //   CanWakeRemotely    false → the route works on an awake console only.
        //
        // Both default to true when the account does not know the console; consoleKnownToAccount covers that.
        bool remotePlayEnabled = cloudConsole?.RemotePlayEnabled ?? true;
        bool canWakeRemotely = cloudConsole?.CanWakeRemotely ?? true;

        // Signing in is possible but has not happened, so sign-in is offered, as an invitation.
        bool couldSignIn = _account is not null && _accountPairing is not null && !AccountIdIsAutomatic;

        // Sign-in leads until it is declined. Computed once; CodeEntryShown is derived from it.
        bool signInLeads = couldSignIn && Route == PairingRoute.Code && !_codeRouteRevealed;

        // Nothing answered here. What to say depends on the account: it has consoles to offer, it answered
        // with none, or nobody is signed in. Composed here because the account can answer after the network.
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

            // Three dashes, the mark's own. Pairing shares the link step's dash and Family shares Find's.
            ReachedDash: _step switch
            {
                AddConsoleStep.Family or AddConsoleStep.Find => 1,
                AddConsoleStep.Link or AddConsoleStep.Pairing => 2,
                _ => 3,
            },
            Family: _family,
            FamilyNote: _familyNote,
            // Generic until a family has been chosen.
            FindHeading: _chosenFamily is { } chosen
                ? string.Format(Strings.Pairing_LookingFor, chosen.ShortName)
                : Strings.Pairing_LookingForAny,
            FindSubheading: findSubheading,
            IsScanning: _isScanning,
            ManualEntryOpen: _manualEntryOpen,
            LinkHeading: string.Format(Strings.Pairing_LinkHeading, name),

            // The console's menu steps differ by family.
            ConsoleStepsText: _family == ConsoleFamily.Ps4
                ? Strings.Pairing_ConsoleStepsLegacy
                : Strings.Pairing_ConsoleSteps,

            // Route-aware: the account route needs no code; the code route needs a code and an account id.
            CanPair: Route == PairingRoute.Account
                ? accountPairingOffered && accountCapable && consoleKnownToAccount
                : _passcode.Length >= _options.MinimumPasscodeLength && EffectiveAccountId.Length > 0,

            AccountPairingOffered: accountPairingOffered,
            CanPairWithAccount: accountPairingOffered && accountCapable && consoleKnownToAccount
                                && remotePlayEnabled,

            Route: Route,

            // Only when both routes can work.
            RouteChoiceOffered: accountPairingOffered && accountCapable && consoleKnownToAccount,
            SwitchRouteLabel: Route == PairingRoute.Account
                ? Strings.Pairing_UseCodeInstead
                : Strings.Pairing_UseAccountInstead,
            // The quiet invitation beside the account-id field, on the code route, once the form is up. Never
            // shown alongside the lead offer.
            SignInInvitation: couldSignIn && Route == PairingRoute.Code && _codeRouteRevealed
                ? Strings.Pairing_SignInFillsField
                : string.Empty,

            SignInActionLabel: Strings.Pairing_SignInAction,
            CodeRouteLabel: Strings.Pairing_UseCodeAnyway,
            SignInLeadText: Strings.Pairing_SignInSaves,

            // Withheld only while sign-in is offered instead. Keyed off the offer, not off being signed out: a
            // build with no account tier must still show the form.
            CodeEntryShown: Route == PairingRoute.Code && !signInLeads,

            SignInLeads: signInLeads,
            SignInError: _signInError ?? string.Empty,
            // At Done the record is already on disk, so this is not a save button.
            PairActionLabel: _step == AddConsoleStep.Done
                ? _options.PartOfSetup ? Strings.Pairing_ContinueSetup : Strings.Pairing_PlayNow
                : Route == PairingRoute.Account
                    ? Strings.Pairing_ActionWithAccount
                    : Strings.Pairing_ActionWithCode,

            DoneActionLabel: Strings.Pairing_DoneAction,

            // "No code needed" is suppressed on the code route. The reasons the account route is unavailable
            // show on either route.
            AccountPairingNote: !accountPairingOffered
                ? string.Empty
                : !accountCapable
                    ? _accountPairingCapability?.Detail ?? NoAccountPairingMessage
                    : !consoleKnownToAccount
                        ? NotInAccountListMessage

                        // Remote play being off stops the route; not being able to wake the console only
                        // requires that it is already on.
                        : !remotePlayEnabled
                            ? string.Format(Strings.Pairing_RemotePlayOff, name)
                            : Route != PairingRoute.Account
                                ? string.Empty
                                : canWakeRemotely
                                    ? string.Format(Strings.Pairing_NoCodeNeeded, name)
                                    : string.Format(Strings.Pairing_NoCodeNeededButAwake, name),

            // Caution for the two console-side answers, which carry an instruction. Positive only when the
            // route is available with nothing attached. Everything else is Neutral.
            AccountPairingNoteTone: !accountPairingOffered || !accountCapable || !consoleKnownToAccount
                ? StatusTone.Neutral
                : !remotePlayEnabled || (Route == PairingRoute.Account && !canWakeRemotely)
                    ? StatusTone.Caution
                    : Route == PairingRoute.Account
                        ? StatusTone.Positive
                        : StatusTone.Neutral,

            AccountIdIsAutomatic: AccountIdIsAutomatic,
            AccountIdNote: AccountIdIsAutomatic
                ? string.Format(Strings.Pairing_UsingSignedInAccount, FormatAccountName())
                : Strings.Pairing_SignInToAutofill,
            LinkError: _linkError,
            LinkErrorDetail: _linkError is null ? string.Empty : _linkErrorDetail,
            PairingStatus: _accountRoute
                ? string.Format(Strings.Pairing_WaitingForAccountConfirm, name)
                : string.Format(Strings.Pairing_Registering, name),

            // The code route asks the user to keep the code on screen; the account route asks nothing.
            PairingHint: _accountRoute
                ? Strings.Pairing_HintAccountRoute
                : Strings.Pairing_HintCodeRoute,

            // Disabled during the exchange and at Done, where the console is already paired. On the first step
            // Back leaves the flow.
            CanGoBack: _step is not (AddConsoleStep.Pairing or AddConsoleStep.Done),
            CanStopPairing: _step == AddConsoleStep.Pairing && _accountRoute,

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
