using Ripcord.Core.Discovery;
using Ripcord.Core.Consoles;
using Ripcord.Presentation.Accounts;
namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Fills in the live reachability of a set of console cards, and watches a console that was just asked to rest
/// until it settles.
///
/// <para>
/// A snapshot, not a poll: this runs when the list is (re)built and nowhere else. A paired-console list does not
/// change state second to second, and continuous polling would be a poor trade on a battery-powered handheld.
/// The one exception is the rest watch below, which is a bounded one-shot transition watch rather than a poll —
/// it gives up after its budget so it can never become a background loop.
/// </para>
/// </summary>
public sealed class ConsoleReachabilityMonitor
{
    /// <summary>
    /// How long, and how often, to watch a rest-requested console settle. Rest is a very visible physical
    /// action, so a handful of checks over a minute is worth it; more than that and it is a poll.
    /// </summary>
    public static readonly TimeSpan DefaultRestSettleInterval = TimeSpan.FromSeconds(10);

    public const int DefaultRestSettleMaxChecks = 6; // 6 × 10s = 60s

    /// <summary>
    /// How many times to ask before believing silence.
    ///
    /// <para>
    /// The probe sends a single SRCH and waits a second. UDP does not retransmit and the radio's own retry can
    /// outlast the window, so one lost packet became a verdict: on hardware, a console that was powered on
    /// was reported unreachable across a VLAN boundary on a 2.4 GHz link.
    /// </para>
    ///
    /// <para>
    /// Retries rather than a longer wait, because the failure is a lost packet and not a slow console: three
    /// chances at a second each beats one chance at three. A console that is there answers the first ask, and
    /// this is a snapshot taken when the list is built, not a poll, so the worst case is a few seconds once
    /// per visit.
    /// </para>
    /// </summary>
    public const int DefaultSilenceRetries = 2; // 3 asks in total

    private readonly IConsoleReachabilityProbe _probe;
    private readonly Func<CancellationToken, Task<IReadOnlyCollection<DiscoveredConsole>>>? _rediscover;
    private readonly Action<PairedConsole>? _addressChanged;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CloudConsole>>>? _accountConsoles;
    private readonly Action<PairedConsole>? _linked;
    private readonly Func<string, bool>? _isOnThisNetwork;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _restSettleInterval;
    private readonly int _restSettleMaxChecks;
    private readonly int _silenceRetries;

    /// <param name="delay">
    /// Injected for the same reason <c>SessionController</c> injects one: the rest watch's whole contract is
    /// "six checks, ten seconds apart, then give up", and a test of that must not take a real minute.
    /// </param>
    /// <param name="accountConsoles">
    /// The consoles the signed-in account lists, asked at most once per refresh and only when some console
    /// failed to answer locally. Empty when nobody is signed in; null when this build has no account tier, in
    /// which case a console that does not answer is simply offline.
    ///
    /// <para>
    /// A function rather than the account seam itself, because what this needs is one list: taking the seam
    /// would let the monitor make one REST call per card, and the whole point is that it is one call for the
    /// list.
    /// </para>
    /// </param>
    /// <param name="linked">
    /// Persists a console this refresh linked to its account entry (docs/console-flow.md, "Cards know how far
    /// they can reach"). Best-effort, as <paramref name="addressChanged"/> is.
    /// </param>
    /// <param name="isOnThisNetwork">
    /// Whether a console's stored address is on a network this PC is on. A silent console that can't be on
    /// this network, and that the account can't reach, is <see cref="ConsoleReachability.HomeOnly"/> rather than
    /// offline. Null keeps every silent console offline.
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
        Func<string, bool>? isOnThisNetwork = null)
    {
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
    /// Probe every card once and set its reachability. Probes run concurrently so one offline console's timeout
    /// does not delay the others, and each card stays <see cref="ConsoleReachability.Checking"/> until its own
    /// probe resolves.
    /// </summary>
    /// <param name="restRequestedHost">
    /// The console (by host) we asked to rest as the last session ended. That one gets the transition watch
    /// instead of a single probe, because a console that has just been told to rest is still awake for a few
    /// seconds afterwards and a single probe would report it as simply Online.
    /// </param>
    public Task RefreshAsync(
        IReadOnlyList<ConsoleCardViewModel> cards,
        string? restRequestedHost,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cards);

        // Fetched at most once, and only if some console fails to answer locally -- which on the user's own
        // network is never, so the common case costs nothing.
        // Same shape as the account list below: at most one broadcast per refresh, and only if something
        // failed to answer where we last saw it.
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
            restRequestedHost is not null
            && string.Equals(card.Console.Host, restRequestedHost, StringComparison.OrdinalIgnoreCase)
                ? WatchRestSettleAsync(card, cancellationToken)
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
            // The page was left or the list rebuilt: the card is gone and there is nothing to update.
        }
    }

    /// <summary>
    /// Ask the console, and keep asking while it says nothing. Returns the first real answer, or null once the
    /// retries are spent.
    ///
    /// <para>
    /// Only silence is retried. An answer of either kind is ground truth and is taken immediately, so a
    /// console that is awake, or resting, costs exactly one datagram.
    /// </para>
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
    /// Watch a console we asked to rest until it settles. Ends early the moment it answers from standby. If the
    /// budget runs out — it never rested, or powered off entirely and stopped answering — the card shows whatever
    /// the last probe actually saw rather than being left stuck on the transition. Any probe error or
    /// cancellation just stops the watch; a transition indicator is not worth surfacing failures over.
    /// </summary>
    private async Task WatchRestSettleAsync(ConsoleCardViewModel card, CancellationToken cancellationToken)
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

                // Standby is the clean end state of a rest transition — settle and stop early. Online means it
                // has not gone down yet, and a bare no-reply can be a momentary gap mid-transition, so keep
                // showing "Going to sleep…" for both and let the budget decide.
                if (reach == ConsoleReachability.Resting)
                {
                    card.Reachability = ConsoleReachability.Resting;
                    return;
                }

                if (check == _restSettleMaxChecks - 1)
                {
                    // Gave up: report the ground truth we last saw.
                    card.Reachability = reach;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // As above — the watch is best-effort.
        }
    }

    /// <summary>
    /// What a console's silence means. On this network it means offline; anywhere else it means nothing at all,
    /// because a discovery probe cannot leave the subnet — so before calling a console unreachable, ask the one
    /// party that can see it from here.
    ///
    /// <para>
    /// A console with no cloud id is matched to the account's list here (<see cref="AccountEntry"/>), so a
    /// console paired by code can be away too. Any failure asking the account counts as an empty list: a status
    /// dot is not worth surfacing an error over.
    /// </para>
    /// </summary>
    private async Task<ConsoleReachability> ClassifySilenceAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        Lazy<Task<IReadOnlyList<CloudConsole>>> remote,
        CancellationToken cancellationToken)
    {
        // Before anything else: it may simply have moved. A console is normally a DHCP client, so the address
        // stored at pairing is a lease and not an identity -- and asking the address we remember is the one
        // question guaranteed to fail once that lease changes. Its host-id does not change, so a broadcast
        // finds it again wherever it landed.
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

        // Nothing reaches it from here. Whether that is "off" or "elsewhere" is the routing table's to say: a
        // console whose address is on none of this PC's networks can't have answered, whatever its power state.
        return _isOnThisNetwork is { } onThisNetwork && !onThisNetwork(card.Console.Host)
            ? ConsoleReachability.HomeOnly
            : ConsoleReachability.Offline;
    }

    /// <summary>
    /// The account's entry for a card's console: by the link it has, or else by making one.
    ///
    /// <para>
    /// <b>Linked here because this is when it matters.</b> A console paired by code has no link until something
    /// matches it to the account's list, and that repair used to run only when Settings → Account loaded. This
    /// runs whenever a console is silent, which is exactly when the player is away and the link is the
    /// difference between "Away" and a doomed twenty-second connect (docs/console-flow.md). The match is
    /// <see cref="CloudConsoleMatch"/>'s, so an ambiguous name links nothing.
    /// </para>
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
            // As a moved address: the store refuses to write while its file can't be read, and the next
            // silent refresh links it again.
        }

        return found;
    }

    /// <summary>
    /// Find a console that stopped answering where we last saw it, and follow it. Null when it was not found,
    /// so the caller carries on to the account fallback.
    ///
    /// <para>
    /// Matched on <see cref="PairedConsole.HostId"/> -- the console's own identity, which survives a lease
    /// change -- and never on the address, which is the thing being corrected. A console paired by typed
    /// address has no host-id and cannot be followed this way; that is a real limitation, and the reason
    /// pairing prefers a discovered console over a typed one.
    /// </para>
    ///
    /// <para>
    /// The new address is persisted, not merely shown. A relocation that lasted only as long as the page was
    /// open would leave every later connect using the stale address again, which is the whole bug.
    /// </para>
    /// </summary>
    private async Task<ConsoleReachability?> RelocateAsync(
        ConsoleCardViewModel card,
        Lazy<Task<IReadOnlyCollection<DiscoveredConsole>>> rediscovered,
        CancellationToken cancellationToken)
    {
        // A console paired from another network has no host id yet, only the name it reports (docs/console-flow.md,
        // step 4): the first time discovery sees exactly one console of that name and family, that is it.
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
            // Saved best-effort: the store refuses to write while its file can't be read (rather than writing
            // over every pairing), and the next probe finds the move again.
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
    /// Learn the host id of a console paired from another network, now that it answers where it was recorded.
    ///
    /// <para>
    /// Such a record holds the console's home address from its pairing (docs/console-flow.md, step 4), so at home
    /// it answers there and <see cref="RelocateAsync"/>, which runs only on silence, never ran: on hardware
    /// (2026-12-17) the card connected on the LAN and still had no host id, which would leave a later move to be
    /// followed by name alone. Discovery here costs one broadcast per refresh, and only until the id is learned.
    /// Taken only from exactly one console of that name and family, at the address that just answered.
    /// </para>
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
            // Best-effort, as a relocation is: the next refresh learns it again.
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
