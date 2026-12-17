using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Pairing;

/// <summary>How a one-press Add ended.</summary>
public enum AccountAddResult
{
    /// <summary>Paired and stored; <see cref="AccountAddOutcome.Console"/> is the new record.</summary>
    Added,

    /// <summary>Nobody is signed in any more.</summary>
    NotSignedIn,

    /// <summary>This build or machine can't pair through an account; the message says why.</summary>
    Unavailable,

    /// <summary>The pairing was tried and didn't work; the message says what to do.</summary>
    Failed,
}

/// <param name="Message">One sentence for the card. Empty when added.</param>
/// <param name="Technical">The underlying detail, for a bug report. Often empty.</param>
public sealed record AccountAddOutcome(AccountAddResult Result, PairedConsole? Console, string Message, string Technical);

/// <summary>
/// Adds a console the account lists, with one press and no code: pairs it through the account and stores it
/// (docs/console-flow.md, "Your consoles appear without asking").
///
/// <para>
/// <b>Here first, then from anywhere.</b> It looks for the console on this network first, by the name it reports
/// and its family, because pairing there is quicker and asks nothing of STUN. A console that isn't here is paired
/// from away (step 4): the console's own OFFER says where to reach it, and the record is built from the account's
/// entry (<see cref="NewPairing.FromAccount"/>).
/// </para>
///
/// <para>
/// No lock, as the layer's rules ask: the scan's results arrive on a background thread and resolve a
/// <see cref="TaskCompletionSource{TResult}"/>, which is safe to complete from any thread, first answer wins.
/// </para>
/// </summary>
public sealed class AccountConsoleAdder
{
    /// <summary>
    /// Long enough for a resting console, which answers discovery more slowly than an awake one, and short
    /// enough that a press that finds nothing says so promptly.
    /// </summary>
    public static readonly TimeSpan DefaultScanWindow = TimeSpan.FromSeconds(3);

    private readonly IConsoleScanner _scanner;
    private readonly IAccountConsolePairing _pairing;
    private readonly IAccountSession _account;
    private readonly IPairedConsoleStore _store;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _scanWindow;
    private readonly TimeSpan _pairingTimeout;

    public AccountConsoleAdder(
        IConsoleScanner scanner,
        IAccountConsolePairing pairing,
        IAccountSession account,
        IPairedConsoleStore store,
        Func<DateTimeOffset>? now = null,
        TimeSpan? scanWindow = null,
        TimeSpan? pairingTimeout = null)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _pairing = pairing ?? throw new ArgumentNullException(nameof(pairing));
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _scanWindow = scanWindow ?? DefaultScanWindow;
        _pairingTimeout = pairingTimeout ?? new AddConsoleFlowOptions().AccountPairingTimeout;
    }

    /// <param name="progress">
    /// Told a sentence worth showing while it works: that the console isn't here, so this goes through the
    /// account and can take a minute. Called from any thread.
    /// </param>
    public async Task<AccountAddOutcome> AddAsync(
        CloudConsole console, CancellationToken cancellationToken, Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(console);

        ConsoleFamily family = ConsoleFamily.ForHostType(console.Platform) ?? ConsoleFamily.Ps5;
        AccountPairingAvailability availability = _pairing.CheckAvailability(family);
        if (!availability.Available)
        {
            return new AccountAddOutcome(AccountAddResult.Unavailable, null, availability.Detail, string.Empty);
        }

        string? accountId = _account.Current?.AccountId;
        if (string.IsNullOrEmpty(accountId))
        {
            accountId = (await _account.RestoreAsync(cancellationToken).ConfigureAwait(false))?.AccountId;
        }

        if (string.IsNullOrEmpty(accountId))
        {
            return new AccountAddOutcome(AccountAddResult.NotSignedIn, null, Strings.Suggestion_SignIn, string.Empty);
        }

        DiscoveredConsole? found = await FindAsync(console, family, cancellationToken).ConfigureAwait(false);
        bool away = found is null;
        if (away)
        {
            progress?.Invoke(Strings.Suggestion_AddingFromAway);
        }

        string? host = found?.IpAddress.ToString();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_pairingTimeout);

        ConsoleRegistrationResult result;
        try
        {
            result = await _pairing
                .PairAsync(new AccountPairingRequest(host, accountId, console.Id, family), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AccountAddOutcome(
                AccountAddResult.Failed, null, Strings.Pairing_AccountConfirmTimedOut, string.Empty);
        }

        if (!result.Succeeded || result.CredentialRecord is null)
        {
            PlainFailure failure = FailureCopy.ForPairing(result.FailureReason);

            // From away, "pairing didn't work" with nothing else leaves the player nowhere: say what to check.
            string message = away && failure.Message == Strings.Pairing_Failed
                ? Strings.Suggestion_AwayFailed
                : failure.Message;
            return new AccountAddOutcome(AccountAddResult.Failed, null, message, failure.Technical);
        }

        // Stored at once, as the add flow does: the console has registered this PC, so the record is true now,
        // and losing it to a closed window would leave the console paired with nothing to show for it.
        string blob = _store.EncodeBlob(result.CredentialRecord);
        PairedConsole paired = found is not null
            ? NewPairing.Record(found, host!, family, blob, console.Id, _now())
            : NewPairing.FromAccount(console, result.ConsoleLocalAddress, family, blob, _now());
        _store.Upsert(paired);
        return new AccountAddOutcome(AccountAddResult.Added, paired, string.Empty, string.Empty);
    }

    /// <summary>The listed console on this network, by the name it reports and its family, or null.</summary>
    private async Task<DiscoveredConsole?> FindAsync(
        CloudConsole console, ConsoleFamily family, CancellationToken cancellationToken)
    {
        var found = new TaskCompletionSource<DiscoveredConsole?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using IDisposable subscription = _scanner
            .Scan(_scanWindow, scan.Token)
            .Subscribe(new FirstMatch(found, d =>
                string.Equals(d.DisplayName, console.Name, StringComparison.OrdinalIgnoreCase)
                && ConsoleFamily.ForPlatform(d.Platform).Key == family.Key));

        // The window ends the scan; this ends the wait if the scanner never completes.
        using CancellationTokenRegistration backstop = scan.Token.Register(() => found.TrySetResult(null));
        scan.CancelAfter(_scanWindow + TimeSpan.FromSeconds(1));

        DiscoveredConsole? match = await found.Task.ConfigureAwait(false);
        await scan.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return match;
    }

    private sealed class FirstMatch(TaskCompletionSource<DiscoveredConsole?> found, Func<DiscoveredConsole, bool> wanted)
        : IObserver<DiscoveredConsole>
    {
        public void OnNext(DiscoveredConsole value)
        {
            if (wanted(value))
            {
                found.TrySetResult(value);
            }
        }

        public void OnCompleted() => found.TrySetResult(null);

        public void OnError(Exception error) => found.TrySetResult(null);
    }
}
