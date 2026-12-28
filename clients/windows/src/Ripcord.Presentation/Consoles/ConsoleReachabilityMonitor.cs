using Ripcord.Core.Discovery;
using Ripcord.Core.Consoles;
using Ripcord.Presentation.Accounts;
namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Fills in the live reachability of a set of console cards, and watches a console that was just asked to rest
/// until it settles. A snapshot, not a poll: it runs when the list is built. The rest watch is bounded and
/// gives up after its budget.
/// </summary>
public sealed class ConsoleReachabilityMonitor
{
    /// <summary>How often to check a rest-requested console while it settles.</summary>
    public static readonly TimeSpan DefaultRestSettleInterval = TimeSpan.FromSeconds(10);

    public const int DefaultRestSettleMaxChecks = 6; // 6 × 10s = 60s

    /// <summary>
    /// How many more times to ask before believing silence. Each probe is a single SRCH with a one-second
    /// wait, and one lost datagram must not read as offline.
    /// </summary>
    public const int DefaultSilenceRetries = 2; // 3 asks in total

    private readonly IConsoleReachabilityProbe _probe;
    private readonly Func<CancellationToken, Task<IReadOnlyCollection<DiscoveredConsole>>>? _rediscover;
    private readonly Action<PairedConsole>? _addressChanged;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CloudConsole>>>? _accountConsoles;
    private readonly Action<PairedConsole>? _linked;
    private readonly Func<string, bool>? _isOnThisNetwork;
    private readonly Func<bool>? _signedIn;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _restSettleInterval;
    private readonly int _restSettleMaxChecks;
    private readonly int _silenceRetries;

    /// <param name="probe">Asks one console whether it is there and awake.</param>
    /// <param name="delay">The wait between rest-watch checks. Defaults to <c>Task.Delay</c>.</param>
    /// <param name="restSettleInterval">Defaults to <see cref="DefaultRestSettleInterval"/>.</param>
    /// <param name="restSettleMaxChecks">Defaults to <see cref="DefaultRestSettleMaxChecks"/>.</param>
    /// <param name="silenceRetries">Defaults to <see cref="DefaultSilenceRetries"/>.</param>
    /// <param name="accountConsoles">
    /// The consoles the signed-in account lists, asked at most once per refresh and only when some console
    /// failed to answer locally. Empty when nobody is signed in; null when this build has no account tier, in
    /// which case a console that does not answer is offline.
    /// </param>
    /// <param name="rediscover">
    /// A discovery broadcast, run at most once per refresh. Null disables following a moved console.
    /// </param>
    /// <param name="addressChanged">
    /// Persists a console whose address or host id this refresh corrected. Best-effort.
    /// </param>
    /// <param name="linked">
    /// Persists a console this refresh linked to its account entry (docs/console-flow.md, "Cards know how far
    /// they can reach"). Best-effort.
    /// </param>
    /// <param name="isOnThisNetwork">
    /// Whether a console's stored address is on a network this PC is on. A silent console that can't be on
    /// this network, and that the account can't reach, is <see cref="ConsoleReachability.HomeOnly"/>, not
    /// offline. Null keeps every silent console offline.
    /// </param>
    /// <param name="signedIn">
    /// Whether an account is signed in. With it, a console away from this network that the account could reach
    /// is <see cref="ConsoleReachability.NeedsSignIn"/> when nobody is, and a PS4, which the account's list
    /// never holds, is <see cref="ConsoleReachability.Away"/> when somebody is. Null keeps both home-only.
    /// </param>
    public ConsoleReachabilityMonitor(
        IConsoleReachabilityProbe probe,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? restSettleInterval = null,
        int? restSettleMaxChecks = null,
        int? silenceRetries = null,
        Func<CancellationToken, Task<IReadOnlyList<CloudConsole>>>? accountConsoles = null,
        Func<CancellationToken, Task<IReadOnlyCollection<DiscoveredConsole>>>? rediscover = null,
        Action<PairedConsole>? addressChanged = null,
        Action<PairedConsole>? linked = null,
        Func<string, bool>? isOnThisNetwork = null,
        Func<bool>? signedIn = null)
    {
        _signedIn = signedIn;
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _accountConsoles = accountConsoles;
        _linked = linked;
        _isOnThisNetwork = isOnThisNetwork;
        _rediscover = rediscover;
        _addressChanged = addressChanged;
        _delay = delay ?? Task.Delay;
        _restSettleInterval = restSettleInterval ?? DefaultRestSettleInterval;
        _restSettleMaxChecks = restSettleMaxChecks ?? DefaultRestSettleMaxChecks;
        _silenceRetries = Math.Max(0, silenceRetries ?? DefaultSilenceRetries);
    }

    /// <summary>
    /// Probes every card once, concurrently, and sets its reachability. Each card stays
    /// <see cref="ConsoleReachability.Checking"/> until its own probe resolves.
    /// </summary>
    /// <param name="cards">The cards to fill in.</param>
    /// <param name="restRequestedId">
    /// The console, by its id, that we asked to rest as the last session ended. Not by address: a console added
    /// from away has none, and every such card would match. It gets the transition watch instead
    /// of a single probe, because it is still awake for a few seconds afterwards.
    /// </param>
    /// <param name="cancellationToken">Cancelled when the page is left or the list rebuilt.</param>
    public Task RefreshAsync(
        IReadOnlyList<ConsoleCardViewModel> cards,
        string? restRequestedId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cards);

        // Both lazy: at most one broadcast and one account-list fetch per refresh, and only when needed.
        var rediscovered = new Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>>(
            () => _rediscover is null
                ? Task.FromResult<IReadOnlyCollection<DiscoveredConsole>>([])
                : _rediscover(cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var remote = new Lazy<Task<IReadOnlyList<CloudConsole>>>(
            () => _accountConsoles is null
                ? Task.FromResult<IReadOnlyList<CloudConsole>>([])
                : _accountConsoles(cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication);

        return Task.WhenAll(cards.Select(card =>
            restRequestedId is not null
            && string.Equals(card.Console.Id, restRequestedId, StringComparison.OrdinalIgnoreCase)
                ? WatchRestSettleAsync(card, rediscovered, remote, cancellationToken)
                : ProbeOnceAsync(card, rediscovered, remote, cancellationToken)));
    }

    private async Task ProbeOnceAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        Lazy<Task<IReadOnlyList<CloudConsole>>> remote,
        CancellationToken cancellationToken)
    {
        try
        {
            bool? awake = await AskUntilAnsweredAsync(card, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            card.Reachability = awake is null
                ? await ClassifySilenceAsync(card, rediscovered, remote, cancellationToken).ConfigureAwait(false)
                : Classify(awake);

            if (awake is not null)
            {
                await LearnHostIdAsync(card, rediscovered, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was left or the list rebuilt: there is nothing to update.
        }
    }

    /// <summary>
    /// Asks the console, and keeps asking while it says nothing. Returns the first answer, or null once the
    /// retries are spent. Only silence is retried.
    /// </summary>
    private async Task<bool?> AskUntilAnsweredAsync(ConsoleCardViewModel card, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            bool? awake = await _probe.ProbeAsync(card.Console, cancellationToken).ConfigureAwait(false);
            if (awake is not null || attempt >= _silenceRetries || cancellationToken.IsCancellationRequested)
            {
                return awake;
            }
        }
    }

    /// <summary>
    /// Watches a console we asked to rest until it settles. Ends early when it answers from standby. If the
    /// budget runs out, the card shows what the last probe saw; silence then is read as for any other card
    /// (<see cref="ClassifySilenceAsync"/>), so a console reached through the account ends as away, not offline.
    /// Cancellation stops the watch silently.
    /// </summary>
    private async Task WatchRestSettleAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        Lazy<Task<IReadOnlyList<CloudConsole>>> remote,
        CancellationToken cancellationToken)
    {
        card.Reachability = ConsoleReachability.PreparingForRest;

        try
        {
            for (int check = 0; check < _restSettleMaxChecks; check++)
            {
                await _delay(_restSettleInterval, cancellationToken).ConfigureAwait(false);

                bool? awake = await _probe.ProbeAsync(card.Console, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                ConsoleReachability reach = Classify(awake);

                // Standby ends the watch. Online means it has not gone down yet, and a no-reply can be a gap
                // mid-transition, so both keep the transition state until the budget runs out.
                if (reach == ConsoleReachability.Resting)
                {
                    card.Reachability = ConsoleReachability.Resting;
                    return;
                }

                if (check == _restSettleMaxChecks - 1)
                {
                    // Gave up: report what the last probe saw.
                    card.Reachability = awake is null
                        ? await ClassifySilenceAsync(card, rediscovered, remote, cancellationToken).ConfigureAwait(false)
                        : reach;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The watch is best-effort.
        }
    }

    /// <summary>
    /// What a console's silence means: moved, away, home-only or offline. A discovery probe cannot leave the
    /// subnet, so the account's list is asked before a console is called unreachable. A console with no cloud
    /// id is matched to that list here (<see cref="AccountEntry"/>). A failure asking the account counts as an
    /// empty list.
    /// </summary>
    private async Task<ConsoleReachability> ClassifySilenceAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        Lazy<Task<IReadOnlyList<CloudConsole>>> remote,
        CancellationToken cancellationToken)
    {
        // First: it may have moved. The stored address is a DHCP lease; the host-id does not change.
        if (await RelocateAsync(card, rediscovered, cancellationToken).ConfigureAwait(false) is { } moved)
        {
            return moved;
        }

        IReadOnlyList<CloudConsole> listed;
        try
        {
            listed = await remote.Value.ConfigureAwait(false);
        }
        catch (Exception)
        {
            listed = [];
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ConsoleReachability.Offline;
        }

        CloudConsole? entry = AccountEntry(card, listed);
        if (entry is { RemotePlayEnabled: true })
        {
            return ConsoleReachability.Away;
        }

        // Nothing reaches it from here. A console whose address is on none of this PC's networks can't have
        // answered, whatever its power state.
        if (_isOnThisNetwork is not { } onThisNetwork || onThisNetwork(card.Console.Host))
        {
            return ConsoleReachability.Offline;
        }

        if (_signedIn is not { } signedIn || card.Console.AccountCannotWake)
        {
            return ConsoleReachability.HomeOnly;
        }

        // The account's list holds no PS4, so one is never an entry above: signed in, the account route is tried.
        bool ps4 = card.Console.Platform.Equals("PS4", StringComparison.OrdinalIgnoreCase);
        if (signedIn())
        {
            return ps4 ? ConsoleReachability.Away : ConsoleReachability.HomeOnly;
        }

        return ps4 || card.Console.CloudDeviceId is { Length: > 0 }
            ? ConsoleReachability.NeedsSignIn
            : ConsoleReachability.HomeOnly;
    }

    /// <summary>
    /// The account's entry for a card's console: by the link it has, or else by making one
    /// (docs/console-flow.md). The match is <see cref="CloudConsoleMatch"/>'s, so an ambiguous name links
    /// nothing.
    /// </summary>
    private CloudConsole? AccountEntry(ConsoleCardViewModel card, IReadOnlyList<CloudConsole> listed)
    {
        if (card.Console.CloudDeviceId is { Length: > 0 } id)
        {
            return listed.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (CloudConsoleMatch.Resolve(listed, card.Console.ReportedName ?? card.Console.Name) is not { } found)
        {
            return null;
        }

        PairedConsole linked = card.Console with { CloudDeviceId = found.Id };
        card.Update(linked);
        try
        {
            _linked?.Invoke(linked);
        }
        catch (IOException)
        {
            // The store refuses to write while its file can't be read; the next silent refresh links it again.
        }

        return found;
    }

    /// <summary>
    /// Finds a console that stopped answering where we last saw it, and follows it. Null when it was not found.
    /// Matched on <see cref="PairedConsole.HostId"/>, never on the address; a console with no host-id is
    /// matched by its reported name, and one with neither cannot be followed. The new address is persisted.
    /// </summary>
    private async Task<ConsoleReachability?> RelocateAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        CancellationToken cancellationToken)
    {
        // A console paired from another network has no host id yet, only the name it reports
        // (docs/console-flow.md, step 4): exactly one discovered console of that name and family is it.
        string? hostId = card.Console.HostId is { Length: > 0 } known ? known : null;
        string? reportedName = hostId is null && card.Console.ReportedName is { Length: > 0 } name ? name : null;
        if (_rediscover is null || (hostId is null && reportedName is null))
        {
            return null;
        }

        IReadOnlyCollection<DiscoveredConsole> found;
        try
        {
            found = await rediscovered.Value.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null; // a failed broadcast says nothing; fall through to the account
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        DiscoveredConsole? match = hostId is not null
            ? found.FirstOrDefault(c => string.Equals(c.Id, hostId, StringComparison.OrdinalIgnoreCase))
            : ByName(found, reportedName!, card.Console.Platform);

        if (match is null)
        {
            return null;
        }

        string address = match.IpAddress.ToString();
        bool learnedId = hostId is null && match.Id is { Length: > 0 };
        if (learnedId || !string.Equals(address, card.Console.Host, StringComparison.OrdinalIgnoreCase))
        {
            PairedConsole moved = card.Console with
            {
                Host = address,
                HostId = learnedId ? match.Id : card.Console.HostId,
            };
            card.Update(moved);
            // Saved best-effort: the store refuses to write while its file can't be read, and the next probe
            // finds the move again.
            try
            {
                _addressChanged?.Invoke(moved);
            }
            catch (IOException)
            {
            }
        }

        return match.IsAwake ? ConsoleReachability.Online : ConsoleReachability.Resting;
    }

    /// <summary>
    /// Learns the host id of a console paired from another network (docs/console-flow.md, step 4), once it
    /// answers at its recorded address; <see cref="RelocateAsync"/> runs only on silence. Taken only from
    /// exactly one console of that name and family, at the address that just answered.
    /// </summary>
    private async Task LearnHostIdAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        CancellationToken cancellationToken)
    {
        PairedConsole console = card.Console;
        if (_rediscover is null || console.HostId is { Length: > 0 } || console.ReportedName is not { Length: > 0 } name)
        {
            return;
        }

        IReadOnlyCollection<DiscoveredConsole> found;
        try
        {
            found = await rediscovered.Value.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return; // the next refresh asks again
        }

        if (cancellationToken.IsCancellationRequested
            || ByName(found, name, console.Platform) is not { } match
            || match.Id is not { Length: > 0 }
            || !string.Equals(match.IpAddress.ToString(), console.Host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        PairedConsole learned = console with { HostId = match.Id };
        card.Update(learned);
        try
        {
            _addressChanged?.Invoke(learned);
        }
        catch (IOException)
        {
            // Best-effort: the next refresh learns it again.
        }
    }

    /// <summary>The one discovered console of this name and family, or null when there are none or several.</summary>
    private static DiscoveredConsole? ByName(IReadOnlyCollection<DiscoveredConsole> found, string name, string platform)
        => found.Where(c =>
                string.Equals(c.DisplayName, name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ConsoleFamily.ForPlatform(c.Platform).Key, platform, StringComparison.OrdinalIgnoreCase))
            .ToList() is [var only] ? only : null;

    private static ConsoleReachability Classify(bool? awake) => awake switch
    {
        true => ConsoleReachability.Online,
        false => ConsoleReachability.Resting,
        null => ConsoleReachability.Offline,
    };
}
