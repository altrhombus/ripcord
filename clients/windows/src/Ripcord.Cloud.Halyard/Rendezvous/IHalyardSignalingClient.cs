namespace Ripcord.Cloud.Halyard.Rendezvous;

/// <summary>
/// The cloud calls the WAN rendezvous makes, as a seam — so the orchestration's sequencing and timing can be
/// tested without a live PSN backend. <see cref="HalyardCloudSignalingClient"/> is the real adapter over
/// <see cref="HalyardCloudClient"/>.
/// </summary>
public interface IHalyardSignalingClient
{
    /// <summary>Create the account-scoped session; returns its id.</summary>
    Task<string> CreateSessionAsync(string pushContextId, CancellationToken cancellationToken);

    /// <summary>Send the wake/trigger command to the console, which brings it into the session.</summary>
    Task SendConnectCommandAsync(
        string consoleDuid,
        string accountId,
        string sessionId,
        string clientType,
        (string Data1, string Data2, string Data3) seeds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Wake the account's previous-generation console into the session: its counterpart of
    /// <see cref="SendConnectCommandAsync"/>, which names no console (<see cref="HalyardCloudClient.WakeLegacyConsoleAsync"/>).
    /// </summary>
    Task WakeLegacyConsoleAsync(
        string onlineId,
        string sessionId,
        string clientType,
        (string Data1, string Data2) seeds,
        CancellationToken cancellationToken)
        => throw new NotSupportedException("This signaling client cannot wake a previous-generation console.");

    /// <summary>
    /// POST our OFFER (our candidates) to the console over the signaling channel. <paramref name="sid"/>
    /// identifies which of our connections is being offered — see the implementation for why it is a parameter.
    /// </summary>
    Task SendOfferAsync(
        string sessionId,
        string accountId,
        string consoleDuid,
        IReadOnlyList<HalyardCandidate> candidates,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte> localHashedId = default,
        int reqId = 1,
        int sid = 1);

    /// <summary>Read back one session by id — to confirm ours exists and see who has joined.</summary>
    Task<IReadOnlyList<HalyardCloudSession>> GetSessionAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Acknowledge a message the peer sent, by its reqId.</summary>
    Task SendResultAsync(
        string sessionId, string accountId, string consoleDuid, int reqId, CancellationToken cancellationToken);

    /// <summary>Answer the console's OFFER, naming its stream id as our peerSid.</summary>
    Task SendAcceptAsync(
        string sessionId, string accountId, string consoleDuid, int reqId, int sid, int peerSid,
        HalyardCandidate consoleCandidate, string localAddress, int localPort,
        CancellationToken cancellationToken);

    /// <summary>Leave the session — the disconnect.</summary>
    Task LeaveSessionAsync(string sessionId, CancellationToken cancellationToken);

}

/// <summary>The real signaling client, adapting <see cref="HalyardCloudClient"/> to the rendezvous seam.</summary>
/// <param name="cloud">The account's cloud client.</param>
/// <param name="consolePlatformTag">
/// What every message's <c>to</c> calls the console: <see cref="HalyardEndpoints.CurrentGenPlatformTag"/>, or
/// <see cref="HalyardEndpoints.LegacyPlatformTag"/> for a previous-generation console.
/// </param>
public sealed class HalyardCloudSignalingClient(
    HalyardCloudClient cloud, string consolePlatformTag = HalyardEndpoints.CurrentGenPlatformTag)
    : IHalyardSignalingClient
{
    private readonly HalyardCloudClient _cloud = cloud ?? throw new ArgumentNullException(nameof(cloud));

    public async Task<string> CreateSessionAsync(string pushContextId, CancellationToken cancellationToken)
        => (await _cloud.CreateSessionAsync(pushContextId, cancellationToken).ConfigureAwait(false)).SessionId;

    public Task SendConnectCommandAsync(
        string consoleDuid, string accountId, string sessionId, string clientType,
        (string Data1, string Data2, string Data3) seeds, CancellationToken cancellationToken)
        => _cloud.SendConnectCommandAsync(consoleDuid, accountId, sessionId, clientType, seeds, cancellationToken);

    public Task WakeLegacyConsoleAsync(
        string onlineId, string sessionId, string clientType, (string Data1, string Data2) seeds,
        CancellationToken cancellationToken)
        => _cloud.WakeLegacyConsoleAsync(onlineId, sessionId, clientType, seeds, cancellationToken);

    public Task SendOfferAsync(
        string sessionId, string accountId, string consoleDuid,
        IReadOnlyList<HalyardCandidate> candidates, CancellationToken cancellationToken,
        ReadOnlyMemory<byte> localHashedId = default,
        int reqId = 1, int sid = 1)
        => _cloud.SendOfferAsync(
            sessionId, accountId, consoleDuid, candidates, cancellationToken, localHashedId, reqId, sid,
            consolePlatformTag);

    public Task<IReadOnlyList<HalyardCloudSession>> GetSessionAsync(string sessionId, CancellationToken cancellationToken)
        => _cloud.GetSessionAsync(sessionId, cancellationToken);

    public Task SendResultAsync(
        string sessionId, string accountId, string consoleDuid, int reqId, CancellationToken cancellationToken)
        => _cloud.SendResultAsync(sessionId, accountId, consoleDuid, reqId, cancellationToken, consolePlatformTag);

    public Task SendAcceptAsync(
        string sessionId, string accountId, string consoleDuid, int reqId, int sid, int peerSid,
        HalyardCandidate consoleCandidate, string localAddress, int localPort,
        CancellationToken cancellationToken)
        => _cloud.SendAcceptAsync(
            sessionId, accountId, consoleDuid, reqId, sid, peerSid, consoleCandidate, localAddress, localPort,
            cancellationToken, consolePlatformTag);

    public Task LeaveSessionAsync(string sessionId, CancellationToken cancellationToken)
        => _cloud.LeaveSessionAsync(sessionId, cancellationToken);

}
