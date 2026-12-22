using System.Net;
using Ripcord.Cloud.Halyard;
using Ripcord.Cloud.Halyard.Rendezvous;
using Ripcord.Protocol.Halyard.Common.Control;
using Ripcord.Protocol.Halyard.Transport;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;

namespace Ripcord.Protocol.Halyard.Discovery;

/// <summary>What identifies the console and account for an account ("web"/no-PIN) pairing.</summary>
/// <param name="ConsoleId">The stored console id (for the pairing record).</param>
/// <param name="ConsoleHost">The console's reachable host, from LAN discovery or a WAN rendezvous candidate, for
/// the direct <c>/sess/rgst</c> POST.</param>
/// <param name="ConsoleDuid">The console's device unique id (from the cloud console list).</param>
/// <param name="AccountId">The signed-in account id.</param>
/// <param name="ClientDeviceId">This device's id (the RP-Did material).</param>
/// <param name="LocalEndpoint">
/// The address and UDP port our control transport speaks from, advertised as our <c>LOCAL</c> candidate. Null
/// omits the candidate.
/// </param>
/// <param name="LocalHashedId">
/// Our own 20-byte signaling id, published in our OFFER and repeated in the 9303 control prelude; the two must
/// agree. Empty falls back to the TCP registration path (the PIN route's transport), which an account console
/// refuses.
/// </param>
public sealed record HalyardAccountPairingRequest(
    string ConsoleId,
    string ConsoleHost,
    string ConsoleDuid,
    string AccountId,
    ReadOnlyMemory<byte> ClientDeviceId,
    HalyardConsolePlatform Platform = HalyardConsolePlatform.Ps5,
    string ClientType = "Windows",
    ReadOnlyMemory<byte> LocalHashedId = default,
    (string Address, int Port)? LocalEndpoint = null,
    (string Address, int Port)? ReflexiveEndpoint = null,
    string? OnlineId = null);

/// <summary>What the account route's transport needs, known only once the console has offered.</summary>
/// <param name="ConsoleOffer">The console's OFFER in full: its candidates and the id it names itself by.</param>
/// <param name="ConsoleHost">
/// The address the caller already had for the console, from LAN discovery. Preferred over a candidate when the
/// two agree.
/// </param>
/// <param name="LocalHashedId">Our own signaling id, as announced in our OFFER.</param>
/// <param name="ConsoleHashedId">The console's, from its OFFER.</param>
public sealed record HalyardAccountTransportContext(
    HalyardSignalingMessage ConsoleOffer,
    string ConsoleHost,
    ReadOnlyMemory<byte> LocalHashedId,
    ReadOnlyMemory<byte> ConsoleHashedId);

/// <summary>
/// What the shared rendezvous hands to whatever finishes it: the negotiated context, the seed if one was
/// required, the cloud session it runs in, and a way to await the console's next OFFER. That next OFFER is the
/// media leg: the console offers a second connection, on its own sid, once the control plane is up.
/// </summary>
public sealed record RendezvousOutcome(
    HalyardAccountTransportContext Context,
    byte[] Seed,
    string SessionId,
    IAsyncDisposable SessionLifetime,
    Func<CancellationToken, Task<HalyardSignalingMessage?>> NextOffer,
    string ConsoleDuid = "");

/// <summary>Where the console's A/V leg is, once its second candidate exchange has been answered.</summary>
public sealed record HalyardMediaEndpoint(string Address, int Port, byte[] ConsoleHashedId);

/// <summary>
/// A live account-route association, ready for the session control plane, or the reason there is not one.
/// <see cref="Channel"/> carries <c>/sess/init</c>, <c>/sess/ctrl</c> and the control frames after them. The
/// caller owns it: disposing it ends the session.
/// </summary>
public sealed record HalyardAccountConnection(
    HalyardDatagramControlChannel? Channel,
    HalyardAccountTransportContext? Context,
    string? FailureReason,
    IAsyncDisposable? SessionLifetime = null,
    Func<int, (string Address, int Port)?, CancellationToken, Task<HalyardMediaEndpoint?>>? NegotiateMedia = null)
{
    public bool Succeeded => Channel is not null;

    public static HalyardAccountConnection Failed(string reason) => new(null, null, reason);
}

/// <summary>
/// A rendezvous whose association the caller opened (<see cref="HalyardAccountPairing.RendezvousAsync"/>): the
/// negotiated context, the cloud session to keep joined for the stream's life, and the A/V leg's negotiation; or
/// the reason there is none.
/// </summary>
public sealed record HalyardAccountRendezvous(
    HalyardAccountTransportContext? Context,
    string? FailureReason,
    IAsyncDisposable? SessionLifetime = null,
    Func<int, (string Address, int Port)?, CancellationToken, Task<HalyardMediaEndpoint?>>? NegotiateMedia = null)
{
    public bool Succeeded => Context is not null;

    public static HalyardAccountRendezvous Failed(string reason) => new(null, reason);
}

/// <summary>Tunables for account pairing.</summary>
public sealed class HalyardAccountPairingOptions
{
    /// <summary>How long to wait for the console to publish <c>customData1</c> (the seed) after the command.</summary>
    public TimeSpan SeedTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long to wait for the console's OFFER after it joins. The seed and the OFFER arrive independently, in
    /// either order.
    /// </summary>
    public TimeSpan OfferTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How the registration transport's hello addresses the console; passed through to
    /// <c>HalyardDatagramControlOptions.HelloAddressing</c>.
    /// </summary>
    public HalyardControlAddressing HelloAddressing { get; init; } = HalyardControlAddressing.PortPair;

    /// <summary>
    /// How often to read the session back while waiting for the session service to list the console as a member,
    /// before messaging it. Two seconds is the vendor client's own rhythm.
    /// </summary>
    public TimeSpan MembershipPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long to wait for that before messaging the console anyway. The vendor's first message follows the
    /// console's OFFER by 3 to 9 s.
    /// </summary>
    public TimeSpan MembershipTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>Optional progress sink for a harness (push connected, session, command, seed, register).</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// Drives account ("web"/no-PIN) pairing end to end: the console delivers the registration seed encrypted over
/// the cloud, and this receives it and turns it into a pairing record.
///
/// <list type="number">
///   <item><description>Generate ephemeral <c>data1</c>/<c>data2</c> (the seed-delivery key/material).</description></item>
///   <item><description>Start the push channel and subscribe to <c>customData1</c> before triggering the
///   console, so the seed cannot arrive unheard.</description></item>
///   <item><description>Create the session and send the connect command carrying <c>data1</c>/<c>data2</c>.</description></item>
///   <item><description>The console field-encrypts the seed with them and publishes it as <c>customData1</c>;
///   recover it (<see cref="HalyardAccountSeedDelivery"/>).</description></item>
///   <item><description>Run the direct <c>/sess/rgst</c> registration with that seed and return the pairing
///   record.</description></item>
/// </list>
///
/// <para>
/// The push channel is passed in before it is started. Its socket stays the caller's to dispose; this type only
/// runs and then stops the receive loop.
/// </para>
/// </summary>
/// <param name="registration">
/// Builds the registration client once the console's OFFER has arrived: the 9303 prelude names both peers by
/// their signaling ids, and the console's <c>localHashedId</c> arrives only in its OFFER.
/// </param>
public sealed class HalyardAccountPairing(
    IHalyardSignalingClient signaling,
    Func<HalyardAccountTransportContext, IHalyardRegistration> registration,
    ReadOnlyMemory<byte> contextKey,
    HalyardAccountPairingOptions? options = null)
{
    private readonly IHalyardSignalingClient _signaling = signaling ?? throw new ArgumentNullException(nameof(signaling));
    private readonly Func<HalyardAccountTransportContext, IHalyardRegistration> _registration =
        registration ?? throw new ArgumentNullException(nameof(registration));
    private readonly byte[] _contextKey = contextKey.Length == 16
        ? contextKey.ToArray()
        : throw new ArgumentException("Context key must be 16 bytes.", nameof(contextKey));
    private readonly HalyardAccountPairingOptions _options = options ?? new HalyardAccountPairingOptions();

    /// <summary>
    /// Pair an account console: the seed arrives over the cloud and drives a <c>/sess/rgst</c>.
    /// <paramref name="pushChannel"/> is a channel that has not been started, over a WebSocket the caller owns;
    /// <paramref name="pushServer"/> and <paramref name="accessToken"/> drive its upgrade.
    /// </summary>
    public Task<HalyardRegistrationResult> PairAsync(
        HalyardAccountPairingRequest request,
        HalyardPushChannel pushChannel,
        HalyardPushServerInfo pushServer,
        string accessToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        IHalyardRegistration? registration = null;
        return RunAsync(
            request, pushChannel, pushServer, accessToken, requireSeed: true, keepSessionOpen: false,
            openAssociation: (context, ct) =>
            {
                registration = _registration(context);
                return registration.PrepareAsync(ct);
            },
            finish: async (outcome, ct) =>
            {
                if (registration is null)
                {
                    return new HalyardRegistrationResult(false,
                        "The control association was never opened, so there is nothing to register over.", null);
                }

                var registrationRequest = new HalyardRegistrationRequest(
                    request.ConsoleId, request.ConsoleHost, request.AccountId,
                    Passcode: string.Empty, request.ClientDeviceId, request.Platform)
                {
                    AccountSeed = outcome.Seed,
                };

                HalyardRegistrationResult result = await registration
                    .RegisterAsync(registrationRequest, ct)
                    .ConfigureAwait(false);
                Log(result.Succeeded ? "registered" : $"registration failed: {result.FailureReason}");
                return result;
            },
            fail: reason => new HalyardRegistrationResult(false, reason, null),
            cancellationToken);
    }

    /// <summary>
    /// Reach an already-paired console over the account route and hand back the open association. The same
    /// rendezvous as pairing, minus the seed: the console serves <c>/sess/init</c> and <c>/sess/ctrl</c> on the
    /// association that would have carried <c>/sess/rgst</c>. The caller owns the association, and disposing it
    /// ends the session.
    /// </summary>
    /// <param name="transportFactory">Builds the association for the console the OFFER named.</param>
    public Task<HalyardAccountConnection> ConnectAsync(
        HalyardAccountPairingRequest request,
        HalyardPushChannel pushChannel,
        HalyardPushServerInfo pushServer,
        string accessToken,
        Func<HalyardAccountTransportContext, HalyardDatagramRegistrationTransport> transportFactory,
        Func<HalyardAccountTransportContext, byte[], CancellationToken, Task<string?>>? registerFirst,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(transportFactory);

        HalyardDatagramRegistrationTransport? transport = null;
        return RunAsync(
            // The seed is required exactly when we intend to register. The console publishes a customData1 on
            // every account-route session, connects included, and rgst, init and ctrl share one association.
            request, pushChannel, pushServer, accessToken,
            requireSeed: registerFirst is not null, keepSessionOpen: true,
            openAssociation: (context, ct) =>
            {
                transport = transportFactory(context);
                return transport.PrepareAsync(ct);
            },
            finish: async (outcome, ct) =>
            {
                HalyardDatagramControlChannel? channel = transport?.Channel;
                if (channel is null)
                {
                    Log("no control association to connect over");
                    return HalyardAccountConnection.Failed(
                        "The control association was never opened, so there is nothing to connect over.");
                }

                if (registerFirst is not null)
                {
                    string? failure = await registerFirst(outcome.Context, outcome.Seed, ct).ConfigureAwait(false);
                    if (failure is not null)
                    {
                        Log($"registration on the session's association failed: {failure}");
                        return HalyardAccountConnection.Failed(failure);
                    }

                    Log("registered on the session's association");
                }

                Log("control association ready for the session");
                return new HalyardAccountConnection(
                    channel, outcome.Context, null, outcome.SessionLifetime, MediaNegotiation(request, outcome));
            },
            fail: HalyardAccountConnection.Failed,
            cancellationToken);
    }

    /// <summary>
    /// The A/V leg's negotiation, for whoever runs the session: awaits the console's second OFFER and answers it
    /// for <c>localPort</c>. Awaited long after the rendezvous returns, while the session starts its stream.
    /// </summary>
    private Func<int, (string Address, int Port)?, CancellationToken, Task<HalyardMediaEndpoint?>> MediaNegotiation(
        HalyardAccountPairingRequest request, RendezvousOutcome outcome)
    {
        async Task<HalyardMediaEndpoint?> NegotiateMediaAsync(
            int localPort, (string Address, int Port)? mediaReflexive, CancellationToken mediaToken)
        {
            HalyardSignalingMessage? mediaOffer =
                await outcome.NextOffer(mediaToken).ConfigureAwait(false);
            if (mediaOffer is null)
            {
                Log("the console never offered a media connection");
                return null;
            }

            // No fallback for the media leg: an offer with no usable candidate is reported as no media path.
            HalyardSignalingCandidate? path = HalyardConsoleCandidates.Choose(mediaOffer.Candidates);
            if (path is null || request.LocalEndpoint is not { } local)
            {
                return null;
            }

            // Answered as the control leg was: our own OFFER, then an ACCEPT naming the console's stream id.
            // Our sid and reqId count on from the control connection's. The sid matters: the console takes our
            // id for this leg from the OFFER, and offering stream 1 again collides with its first connection.
            // All three candidates again: the A/V leg is a connection of its own on a port of its own, and the
            // local candidate alone is unreachable off-network.
            await _signaling.SendOfferAsync(
                outcome.SessionId, request.AccountId, outcome.ConsoleDuid,
                OurCandidates((local.Address, localPort), mediaReflexive),
                mediaToken, request.LocalHashedId,
                reqId: OurOfferReqId + 2, sid: OurStreamId + 1).ConfigureAwait(false);

            await _signaling.SendAcceptAsync(
                outcome.SessionId, request.AccountId, outcome.ConsoleDuid,
                reqId: OurAcceptReqId + 2, sid: OurStreamId + 1, peerSid: mediaOffer.Sid,
                new HalyardCandidate(path.Type, path.Address, path.Port),
                local.Address, localPort, mediaToken).ConfigureAwait(false);

            Log($"media connection negotiated (peerSid={mediaOffer.Sid}, console {path.Address}:{path.Port})");
            return new HalyardMediaEndpoint(path.Address, path.Port, mediaOffer.LocalHashedId ?? []);
        }

        return NegotiateMediaAsync;
    }

    /// <summary>
    /// The account route's rendezvous for a connect whose association is not the managed one: the Rust engine's.
    /// The same sequence as <see cref="ConnectAsync"/>, but <paramref name="openAssociation"/> opens the
    /// association itself and owns it. Returns the negotiated context, the cloud session's lifetime (the caller
    /// owns it and must keep it for the stream's life) and the A/V leg's negotiation.
    /// </summary>
    public Task<HalyardAccountRendezvous> RendezvousAsync(
        HalyardAccountPairingRequest request,
        HalyardPushChannel pushChannel,
        HalyardPushServerInfo pushServer,
        string accessToken,
        Func<HalyardAccountTransportContext, CancellationToken, Task> openAssociation,
        Func<HalyardAccountTransportContext, byte[], CancellationToken, Task<string?>>? registerFirst,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(openAssociation);

        return RunAsync(
            request, pushChannel, pushServer, accessToken,
            requireSeed: registerFirst is not null, keepSessionOpen: true,
            openAssociation,
            finish: async (outcome, ct) =>
            {
                if (registerFirst is not null)
                {
                    string? failure = await registerFirst(outcome.Context, outcome.Seed, ct).ConfigureAwait(false);
                    if (failure is not null)
                    {
                        Log($"registration on the session's association failed: {failure}");
                        await outcome.SessionLifetime.DisposeAsync().ConfigureAwait(false);
                        return HalyardAccountRendezvous.Failed(failure);
                    }

                    Log("registered on the session's association");
                }

                Log("control association ready for the session");
                return new HalyardAccountRendezvous(
                    outcome.Context, null, outcome.SessionLifetime, MediaNegotiation(request, outcome));
            },
            fail: HalyardAccountRendezvous.Failed,
            cancellationToken);
    }

    /// <summary>
    /// The account route's rendezvous, shared by pairing and connecting. The two differ only in
    /// <paramref name="openAssociation"/> (what to build the association with), <paramref name="finish"/> (what
    /// to do once it is open) and whether the registration seed is required.
    /// </summary>
    /// <param name="openAssociation">
    /// Opens the association. Called after our OFFER and before our ACCEPT; the order matters.
    /// </param>
    private async Task<T> RunAsync<T>(
        HalyardAccountPairingRequest request,
        HalyardPushChannel pushChannel,
        HalyardPushServerInfo pushServer,
        string accessToken,
        bool requireSeed,
        bool keepSessionOpen,
        Func<HalyardAccountTransportContext, CancellationToken, Task> openAssociation,
        Func<RendezvousOutcome, CancellationToken, Task<T>> finish,
        Func<string, T> fail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pushChannel);
        ArgumentNullException.ThrowIfNull(pushServer);

        (byte[] data1, byte[] data2) = HalyardAccountSeedDelivery.GenerateEphemeralKeyMaterial();

        // Set as soon as the session exists, so the teardown can leave it on the failure paths too.
        string? joinedSessionId = null;

        // Not a `using`: when a connect takes ownership this outlives the call, and the lifetime object
        // disposes it.
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Completed by the first customData1 that decrypts under our data1/data2. Any other is ignored.
        var seed = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Counted so a timeout can tell a seed that arrived and did not open (our key material, context key or
        // encoding is wrong) from one that never arrived.
        int customDataSeen = 0;
        int customDataUnreadable = 0;

        void OnCustomData1(string customData1)
        {
            Interlocked.Increment(ref customDataSeen);

            try
            {
                seed.TrySetResult(HalyardAccountSeedDelivery.RecoverSeed(data1, data2, customData1, _contextKey));
            }
            catch (FormatException)
            {
                // Not a valid double-base64 customData1 for us: keep waiting.
                Interlocked.Increment(ref customDataUnreadable);
            }
            catch (ArgumentException)
            {
                // Wrong length after decode: keep waiting.
                Interlocked.Increment(ref customDataUnreadable);
            }
        }

        // The console's OFFER, which carries where it is and the id it will name itself by in the prelude.
        var offer = new TaskCompletionSource<HalyardSignalingMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // Read by the ack handler, which is registered before the session id exists.
        string? liveSessionId = null;

        // Whom every message is addressed to. Known up front for a console on the account's list. A
        // previous-generation console is woken by a call that names no console, so its id is learned from the
        // member that joins (ConsoleIsListedAsync).
        string consoleDuid = request.ConsoleDuid;
        bool wakesLegacy = request.Platform == HalyardConsolePlatform.Ps4;
        var acked = new HashSet<(string Action, int ReqId)>();
        var ackLock = new object();

        // On the route that messages the console, our acks are held until the session service lists it
        // (WaitForConsoleMembershipAsync): sent earlier, an ack gets a 404 "Member not joined session."
        bool holdAcks = !request.LocalHashedId.IsEmpty;
        var heldAcks = new List<HalyardSignalingMessage>();

        // Logs who the session service lists in the session, independently of the push channel. If the console
        // is listed, our subscription missed its join; if only we are, the console never acted on the command.
        // Diagnostic only: it never changes the flow and cannot fail the pairing.
        async Task LogMembershipAsync(string when)
        {
            if (_options.Log is null || liveSessionId is null)
            {
                return;
            }

            try
            {
                IReadOnlyList<HalyardCloudSession> sessions = await _signaling
                    .GetSessionAsync(liveSessionId, cancellationToken)
                    .ConfigureAwait(false);

                HalyardCloudSession? mine = sessions.FirstOrDefault(x => x.SessionId == liveSessionId);

                if (mine is null)
                {
                    Log($"session readback {when}: the service does not have our session at all");
                    return;
                }

                HalyardSessionMember[] members = mine.Members ?? [];

                // Identified by the duid we commanded. Having a deviceUniqueId at all is no test: we create the
                // session with deviceUniqueId "me" and the service resolves it, so this client has one too.
                bool consoleIsAMember = members.Any(
                    m => string.Equals(m.DeviceUniqueId, consoleDuid, StringComparison.Ordinal));

                Log($"session readback {when}: {members.Length} member(s); "
                    + $"the console {(consoleIsAMember ? "IS" : "is NOT")} among them");

                foreach (HalyardSessionMember member in members)
                {
                    bool isConsole = string.Equals(
                        member.DeviceUniqueId, consoleDuid, StringComparison.Ordinal);

                    Log($"  member platform={member.Platform} account={member.AccountId} "
                        + $"{(isConsole ? "<- the console we commanded" : "(not the commanded console)")}");
                }
            }
            catch (Exception ex)
            {
                Log($"session readback {when} failed: {ex.GetType().Name}");
            }
        }

        // Answers every signaling message the console sends, its ACCEPT included, with a RESULT carrying its
        // reqId. A console whose ACCEPT goes unacked TERMINATEs about a second later, so this fires from the
        // handler. Deduplicated on (action, reqId): the push channel delivers duplicates routinely.
        void Ack(HalyardSignalingMessage message)
        {
            if (liveSessionId is not { } id)
            {
                return;
            }

            lock (ackLock)
            {
                if (holdAcks)
                {
                    if (!heldAcks.Exists(m => m.Action == message.Action && m.ReqId == message.ReqId))
                    {
                        heldAcks.Add(message);
                    }

                    return;
                }

                if (!acked.Add((message.Action, message.ReqId)))
                {
                    return;
                }
            }

            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await _signaling
                            .SendResultAsync(id, request.AccountId, consoleDuid, message.ReqId, cancellationToken)
                            .ConfigureAwait(false);
                        Log($"acked the console's {message.Action} (reqId {message.ReqId})");
                    }
                    catch (Exception ex)
                    {
                        Log($"could not ack the console's {message.Action} (reqId {message.ReqId}): {ex.Message}"
                            + ResponseBodyOf(ex));
                    }
                },
                CancellationToken.None);
        }

        void ReleaseAcks()
        {
            List<HalyardSignalingMessage> held;
            lock (ackLock)
            {
                holdAcks = false;
                held = [.. heldAcks];
                heldAcks.Clear();
            }

            foreach (HalyardSignalingMessage message in held)
            {
                Ack(message);
            }
        }

        // Whether the session service lists the console as a member: by the device id we commanded, or by any
        // member that is not a Remote Play client, which is how the console's join arrives on the push channel.
        async Task<bool> ConsoleIsListedAsync()
        {
            if (liveSessionId is not { } id)
            {
                return false;
            }

            IReadOnlyList<HalyardCloudSession> sessions =
                await _signaling.GetSessionAsync(id, cancellationToken).ConfigureAwait(false);
            HalyardSessionMember[] members = sessions.FirstOrDefault(x => x.SessionId == id)?.Members ?? [];

            // A console woken without being named: the one member that is not a Remote Play client is it.
            if (consoleDuid.Length == 0
                && members.FirstOrDefault(m => !string.IsNullOrEmpty(m.Platform) && m.Platform != "REMOTE_PLAY"
                                               && !string.IsNullOrEmpty(m.DeviceUniqueId)) is { } woken)
            {
                consoleDuid = woken.DeviceUniqueId!;
                Log($"the console that joined is a {woken.Platform}; messaging it by the id it joined with");
            }

            return members.Any(m =>
                string.Equals(m.DeviceUniqueId, consoleDuid, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(m.Platform) && m.Platform != "REMOTE_PLAY"));
        }

        // Message the console only once the session service lists it. The push channel's join and the console's
        // own OFFER both come before the service will take a message for the console; sent then, our OFFER gets
        // a 404 "Member not joined session." and the route ends. The vendor client reads its session back every
        // two seconds and sends its first message 3 to 9 s after the console's OFFER. That it waits for exactly
        // this read is inferred from the timing and the read's size, [X]. Bounded: past MembershipTimeout it
        // messages the console anyway.
        async Task WaitForConsoleMembershipAsync()
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            for (int read = 1; ; read++)
            {
                try
                {
                    if (await ConsoleIsListedAsync().ConfigureAwait(false))
                    {
                        Log($"the session service lists the console (read {read}, {waited.Elapsed.TotalSeconds:0.0}s "
                            + "after its OFFER)");
                        return;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log($"session read {read} failed: {ex.GetType().Name}");
                }

                if (waited.Elapsed + _options.MembershipPollInterval > _options.MembershipTimeout)
                {
                    Log($"the session service has not listed the console after {waited.Elapsed.TotalSeconds:0.0}s "
                        + "(" + read + " reads); messaging it anyway");
                    return;
                }

                await Task.Delay(_options.MembershipPollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        // The console offers the media connection separately, on its own sid, once the control plane is up, so
        // a second OFFER is the A/V leg and not a duplicate.
        var mediaOffers = System.Threading.Channels.Channel.CreateUnbounded<HalyardSignalingMessage>();
        bool sawFirstOffer = false;

        void OnSignaling(HalyardSignalingMessage message)
        {
            if (message.ExpectsResult)
            {
                Ack(message);
            }

            // The console's own OFFER, the one carrying its candidates. Both sides OFFER.
            if (message.Action == "OFFER" && message.LocalHashedId is { Length: > 0 })
            {
                if (offer.TrySetResult(message))
                {
                    sawFirstOffer = true;
                    return;
                }

                // A repeat of the first is the push channel delivering it twice; a new sid is the media
                // connection being offered.
                if (sawFirstOffer && message.Sid != offer.Task.Result.Sid)
                {
                    mediaOffers.Writer.TryWrite(message);
                }
            }
        }

        // Logs which session each push frame is about (body.data.sessionId): a join or an OFFER from another of
        // the account's sessions must not count as ours. Diagnostic only: says whether the frame is ours, never
        // the id itself.
        void OnFrame(string frame)
        {
            if (_options.Log is null)
            {
                return;
            }

            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(frame);
                System.Text.Json.JsonElement root = doc.RootElement;
                string type = root.TryGetProperty("dataType", out System.Text.Json.JsonElement dt)
                    && dt.GetString() is { } dataType
                        ? string.Join(':', dataType.Split(':').TakeLast(2))
                        : "?";
                string? frameSession =
                    root.TryGetProperty("body", out System.Text.Json.JsonElement fb)
                    && fb.TryGetProperty("data", out System.Text.Json.JsonElement fd)
                    && fd.TryGetProperty("sessionId", out System.Text.Json.JsonElement fs)
                        ? fs.GetString()
                        : null;

                string whose = frameSession is null ? "no session id"
                    : liveSessionId is null ? "before ours exists"
                    : string.Equals(frameSession, liveSessionId, StringComparison.Ordinal) ? "OUR session"
                    : "ANOTHER session";
                Log($"push frame {type}: {whose}");
            }
            catch (System.Text.Json.JsonException)
            {
                // Not JSON: a keep-alive. Nothing to say.
            }
        }

        // The console joining is the earliest moment we may message it.
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnJoined() => joined.TrySetResult();

        pushChannel.CustomData1Received += OnCustomData1;
        pushChannel.SignalingReceived += OnSignaling;
        pushChannel.ConsoleJoined += OnJoined;
        pushChannel.FrameReceived += OnFrame;

        // Start receiving before triggering the console, so a customData1 published the instant it joins is not
        // missed. The loop runs until lifetime is cancelled or the peer closes.
        Task pushLoop = pushChannel.RunAsync(pushServer, accessToken, lifetime.Token);

        // Set once the caller has taken ownership of the session and the push loop; until then the teardown
        // below owns them, including on every failure path.
        bool handedOff = false;

        try
        {
            // The session's message channel binds to the live push connection at create time, so the push
            // WebSocket must be up before the session is created. A failed upgrade surfaces here.
            await pushChannel.Connected.WaitAsync(cancellationToken).ConfigureAwait(false);
            Log("push channel connected");

            string sessionId = await _signaling
                .CreateSessionAsync(Guid.NewGuid().ToString(), cancellationToken)
                .ConfigureAwait(false);
            liveSessionId = sessionId;
            joinedSessionId = sessionId;

            // From here, only this session's frames reach the handlers above.
            pushChannel.SessionId = sessionId;
            Log($"session created: {sessionId}");

            if (wakesLegacy)
            {
                // A PS4 is woken by its own call, with the same data1/data2. It names no console.
                if (string.IsNullOrEmpty(request.OnlineId))
                {
                    return fail("Waking a PS4 through the account needs the account's online ID, and there was none.");
                }

                await _signaling.WakeLegacyConsoleAsync(
                    request.OnlineId, sessionId, request.ClientType,
                    (Convert.ToBase64String(data1), Convert.ToBase64String(data2)), cancellationToken)
                    .ConfigureAwait(false);
                Log("connect command sent (a PS4's wake, data1/data2)");
            }
            else
            {
                await _signaling.SendConnectCommandAsync(
                    request.ConsoleDuid, request.AccountId, sessionId, request.ClientType,
                    (Convert.ToBase64String(data1), Convert.ToBase64String(data2), string.Empty), cancellationToken)
                    .ConfigureAwait(false);
                Log("connect command sent (data1/data2)");
            }

            // The console joining is the first moment it can be messaged: a sessionMessage only reaches a
            // member. It is not the moment to offer: on this route the console initiates the signaling and we
            // respond. Offering first gets a TERMINATE and no control association.
            // False both when nothing waited and when the wait ran out: a failure message below can only claim
            // a join it saw.
            bool consoleJoined = false;

            if (!request.LocalHashedId.IsEmpty)
            {
                try
                {
                    await joined.Task.WaitAsync(_options.OfferTimeout, cancellationToken).ConfigureAwait(false);
                    consoleJoined = true;
                    Log("console joined the session");
                }
                catch (TimeoutException)
                {
                    Log("the console never joined the session");
                    await LogMembershipAsync("after the join wait").ConfigureAwait(false);

                    // Stop here: a console that never joined cannot publish a seed or an OFFER, and failing
                    // fast keeps the caller's retry quick.
                    return fail(NeverJoinedReason);
                }
            }

            // Only registration needs the seed. A connect still sends data1/data2 in the command, but must not
            // wait for a value it will not use.
            byte[] recoveredSeed = [];
            if (requireSeed)
            {
                try
                {
                    recoveredSeed = await seed.Task
                        .WaitAsync(_options.SeedTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    int seen = Volatile.Read(ref customDataSeen);
                    int unreadable = Volatile.Read(ref customDataUnreadable);

                    Log($"seed wait timed out after {_options.SeedTimeout.TotalSeconds:0}s "
                        + $"(customData1 frames seen: {seen}, unreadable: {unreadable})");

                    await LogMembershipAsync("after the seed wait").ConfigureAwait(false);

                    // Ordered by how far upstream the fault is. A console that never joined has already failed
                    // above (NeverJoinedReason).
                    return fail(
                        unreadable > 0
                            ? $"The console published a registration seed ({unreadable} of {seen} customData1 "
                              + "frames) but none of them could be decrypted with this session's key material."
                        : consoleJoined
                            ? "The console joined the session but did not publish the registration seed "
                              + "(customData1) in time."
                        : "The console did not publish the registration seed (customData1) in time.");
                }

                Log("registration seed recovered from customData1");
            }

            HalyardSignalingMessage consoleOffer;
            try
            {
                consoleOffer = await offer.Task.WaitAsync(_options.OfferTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return fail("The console never offered its candidates, so there is no address to reach it at.");
            }

            Log($"console OFFER received ({consoleOffer.Candidates.Count} candidates)");

            if (!request.LocalHashedId.IsEmpty)
            {
                await WaitForConsoleMembershipAsync().ConfigureAwait(false);

                // A woken console the service never listed has no id to message, so the route ends here.
                if (consoleDuid.Length == 0)
                {
                    return fail("The console joined the session, but the session service never listed it, so it "
                        + "could not be messaged.");
                }

                ReleaseAcks();
            }

            // A PS4 woken without being named may not be the one that was chosen, when the account has two [X].
            // Logged, not refused: which addresses a console offers is not known to be all of its own.
            if (wakesLegacy && request.ConsoleHost.Length > 0
                && !consoleOffer.Candidates.Any(c => string.Equals(c.Address, request.ConsoleHost, StringComparison.Ordinal)))
            {
                Log("none of the woken console's candidates is the address it was found at; another PS4 on the "
                    + "account may have answered");
            }

            var context = new HalyardAccountTransportContext(
                consoleOffer, request.ConsoleHost, request.LocalHashedId, consoleOffer.LocalHashedId!);


            // Announce ourselves. A sessionMessage sent before the console is a member gets a 404, which is
            // what the membership wait above is for. It must still precede the prelude: the console has to
            // have seen the id and port we are about to speak from.
            if (!request.LocalHashedId.IsEmpty)
            {
                // A real offer/accept: every message is acknowledged by a RESULT carrying the sender's reqId,
                // and we answer the console's OFFER with an ACCEPT naming its stream id. Without the ACCEPT the
                // console never opens its side.
                // The local candidate alone is enough only when the console is on this network.
                IReadOnlyList<HalyardCandidate> ours =
                    OurCandidates(request.LocalEndpoint, request.ReflexiveEndpoint);

                await _signaling.SendOfferAsync(
                    sessionId, request.AccountId, consoleDuid, ours, cancellationToken,
                    request.LocalHashedId).ConfigureAwait(false);

                // Our Init goes out here: after our OFFER, before our ACCEPT, where the vendor client's sits.
                // Before the OFFER, the console has not seen our localHashedId, discards the Init and opens an
                // association of its own. After the whole exchange, the console is already retrying: it
                // initiates within about 200 ms of our OFFER. **[X]** why the console tolerates the wait in
                // the vendor's exchange and not in ours is unexplained.
                try
                {
                    await openAssociation(context, cancellationToken).ConfigureAwait(false);
                    Log("control association opened (after our OFFER, before our ACCEPT)");
                }
                catch (Exception ex)
                {
                    Log($"could not open the control association: {ex.Message}");
                }

                // The same decision the transport made (HalyardConsoleCandidates.Resolve), fallback included.
                HalyardSignalingCandidate? path = HalyardConsoleCandidates.Resolve(
                    consoleOffer.Candidates, request.ConsoleHost, HalyardDatagramRegistrationTransport.Port)?.Named;
                if (path is not null && request.LocalEndpoint is { } local)
                {
                    await _signaling.SendAcceptAsync(
                        sessionId, request.AccountId, consoleDuid,
                        reqId: OurAcceptReqId, sid: OurStreamId, peerSid: consoleOffer.Sid,
                        new HalyardCandidate(path.Type, path.Address, path.Port),
                        local.Address, local.Port, cancellationToken).ConfigureAwait(false);
                }

                Log($"negotiation answered (OFFER, ACCEPT peerSid={consoleOffer.Sid}); "
                    + "every console message is acked as it arrives");
            }

            // Lets a connect hold the session open for the life of the stream. Pairing ignores it.
            var sessionLifetime = new AccountSessionLifetime(
                this, joinedSessionId, lifetime, pushLoop, pushChannel, OnCustomData1, OnSignaling, OnJoined);

            async Task<HalyardSignalingMessage?> NextOfferAsync(CancellationToken offerToken)
            {
                try
                {
                    return await mediaOffers.Reader.ReadAsync(offerToken).AsTask()
                        .WaitAsync(_options.OfferTimeout, offerToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return null;
                }
            }

            var outcome = new RendezvousOutcome(
                context, recoveredSeed, sessionId, sessionLifetime, NextOfferAsync, consoleDuid);
            T finished = await finish(outcome, cancellationToken).ConfigureAwait(false);

            // Only from here is the caller holding it: a failure before this point still tears down below.
            handedOff = keepSessionOpen;
            return finished;
        }
        catch (Exception ex) when (LogFailure(ex))
        {
            // Never reached: LogFailure records why the route ended and declines to catch.
            throw;
        }
        finally
        {
            // A handed-off connect must keep acking: the console sends signaling for the life of the session
            // and gives up on any message that gets no RESULT. The lifetime object unsubscribes instead.
            pushChannel.FrameReceived -= OnFrame;

            if (!handedOff)
            {
                pushChannel.CustomData1Received -= OnCustomData1;
                pushChannel.SignalingReceived -= OnSignaling;
                pushChannel.ConsoleJoined -= OnJoined;
            }

            // Always leave the session we created, before the push channel goes down so the leave is announced
            // on a live connection. Not leaving holds a member in an empty session, one per attempt.
            if (!handedOff)
            {
                if (joinedSessionId is not null)
                {
                    await LeaveQuietlyAsync(joinedSessionId).ConfigureAwait(false);
                }

                await lifetime.CancelAsync().ConfigureAwait(false);
                await SafeAwaitAsync(pushLoop).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The cloud half of a connect: the session membership and the push loop, kept alive for as long as the
    /// stream runs. Leaving ends the session the console joined, and the console tears the association down
    /// with it.
    /// </summary>
    private sealed class AccountSessionLifetime(
        HalyardAccountPairing owner,
        string? sessionId,
        CancellationTokenSource lifetime,
        Task pushLoop,
        HalyardPushChannel pushChannel,
        Action<string> onCustomData1,
        Action<HalyardSignalingMessage> onSignaling,
        Action onJoined) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            pushChannel.CustomData1Received -= onCustomData1;
            pushChannel.SignalingReceived -= onSignaling;
            pushChannel.ConsoleJoined -= onJoined;

            // Leave before the push channel goes down, so the leave is announced on a live connection.
            if (sessionId is not null)
            {
                await owner.LeaveQuietlyAsync(sessionId).ConfigureAwait(false);
            }

            await lifetime.CancelAsync().ConfigureAwait(false);
            await SafeAwaitAsync(pushLoop).ConfigureAwait(false);
            lifetime.Dispose();
        }
    }

    /// <summary>
    /// Why a rendezvous ends when the console never joins the session. Two causes are known. A console signed
    /// out of the account service still answers LAN discovery, the cloud still accepts commands for it, and
    /// nothing in the console list reports it, so a client cannot check for it. A console asked again moments
    /// after a session or a pairing ended can ignore the command; the session controller's retry covers that.
    /// </summary>
    internal const string NeverJoinedReason =
        "The console never joined the session, so it never got as far as publishing a registration seed. It has "
        + "to be awake or able to be woken over the internet from rest mode, reachable by the account service, and "
        + "signed in to PlayStation Network — a console that is signed out still answers on your network and "
        + "still looks available here.";

    /// <summary>
    /// Our stream id for the control connection, and below it the request ids of our OFFER and ACCEPT. The
    /// media leg counts up from them (stream id + 1, request ids + 2), as the vendor client does for its
    /// second stream.
    /// </summary>
    private const int OurStreamId = 1;

    private const int OurOfferReqId = 1;

    private const int OurAcceptReqId = 2;

    /// <summary>
    /// The candidates we offer for one connection, in the order and with the labels the vendor client uses.
    /// <list type="bullet">
    /// <item><c>STUN</c>: the public address and the port the NAT assigned, as a STUN server reported it.</item>
    /// <item><c>STATIC</c>: the same public address with our own local port, a guess that holds where the NAT
    /// preserves the port. It is the fallback behind a NAT that maps per destination.</item>
    /// <item><c>LOCAL</c>: our address on this network, for a peer that is on it.</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<HalyardCandidate> OurCandidates(
        (string Address, int Port)? local, (string Address, int Port)? reflexive)
    {
        var candidates = new List<HalyardCandidate>();

        if (reflexive is { } seen)
        {
            candidates.Add(new HalyardCandidate("STUN", seen.Address, seen.Port));

            // Only when it differs: a port-preserving NAT makes the guess identical to the mapping.
            if (local is { } mine && seen.Port != mine.Port)
            {
                candidates.Add(new HalyardCandidate("STATIC", seen.Address, mine.Port));
            }
        }

        if (local is { } advertised)
        {
            candidates.Add(new HalyardCandidate("LOCAL", advertised.Address, advertised.Port));
        }

        return candidates;
    }

    private void Log(string message) => _options.Log?.Invoke(message);

    /// <summary>
    /// Records why the route ended, then lets the exception go on unchanged (an exception filter that returns false).
    /// </summary>
    private bool LogFailure(Exception ex)
    {
        Log($"the route ended: {ex.GetType().Name}: {ex.Message}" + ResponseBodyOf(ex));
        return false;
    }

    private static string ResponseBodyOf(Exception ex)
        => ex is HalyardCloudException { ResponseBody: { Length: > 0 } body }
            ? $" (body: {(body.Length > 300 ? body[..300] : body)})"
            : string.Empty;

    /// <summary>
    /// Leaves the session without letting the attempt's outcome depend on it. Uses its own token, not the
    /// caller's: teardown runs on the cancellation path too, and the leave must still happen.
    /// </summary>
    private async Task LeaveQuietlyAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _signaling.LeaveSessionAsync(sessionId, timeout.Token).ConfigureAwait(false);

            Log($"left session {sessionId}");
        }
        catch (Exception ex)
        {
            // Reported, not thrown: a session PSN will expire on its own must not turn a success into a failure.
            Log($"could not leave session {sessionId}: {ex.Message}");
        }
    }

    private static async Task SafeAwaitAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // The push loop is being torn down; its exit reason is not this method's concern.
        }
    }
}
