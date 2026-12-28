using Ripcord.Core.Sessions;

namespace Ripcord.Client;

/// <summary>
/// Where a managed session is in its life. Unlike <see cref="SessionState"/>, which describes one
/// <see cref="IStreamingSession"/>, the controller outlives individual sessions, so it adds <see cref="Idle"/>
/// and <see cref="Failed"/>.
/// </summary>
public enum SessionLifecycle
{
    /// <summary>Nothing running, and nothing attempted.</summary>
    Idle,

    /// <summary>First connection attempt in progress.</summary>
    Connecting,

    /// <summary>Connected with video flowing.</summary>
    Streaming,

    /// <summary>Connected, but video has stopped arriving. May recover without a reconnect.</summary>
    Degraded,

    /// <summary>The session was torn down and a new one is being established, with backoff.</summary>
    Reconnecting,

    /// <summary>Given up: either not retryable, or the retry budget is exhausted. Terminal until restarted.</summary>
    Failed,

    /// <summary>Stopped deliberately. Terminal.</summary>
    Closed,

    /// <summary>
    /// The console ended the stream itself: it said goodbye, or closed its control connection. Terminal, and never
    /// retried: a reconnect wakes the console first, which would undo a rest the console chose. A network fault
    /// is not this; it reconnects.
    /// </summary>
    Ended,
}

/// <summary>
/// A snapshot of the controller's state for display. Front ends render <see cref="Detail"/> verbatim.
/// </summary>
/// <param name="Lifecycle">Current lifecycle state.</param>
/// <param name="Detail">Plain-language description of what is happening and, on failure, what to do.</param>
/// <param name="ReconnectAttempt">1-based attempt number while reconnecting; 0 otherwise.</param>
/// <param name="NextRetryIn">How long until the next attempt, when reconnecting and waiting.</param>
/// <param name="Reason">
/// The raw reason behind a retry, kept apart from <paramref name="Detail"/>. Null when there is none.
/// </param>
public sealed record SessionStatus(
    SessionLifecycle Lifecycle,
    string Detail,
    int ReconnectAttempt = 0,
    TimeSpan? NextRetryIn = null,
    string? Reason = null)
{
    /// <summary>True while a stream is, or should be, on screen.</summary>
    public bool IsLive => Lifecycle is SessionLifecycle.Streaming or SessionLifecycle.Degraded;

    /// <summary>True once the controller has stopped trying.</summary>
    public bool IsTerminal => Lifecycle is SessionLifecycle.Failed or SessionLifecycle.Closed or SessionLifecycle.Ended;
}

/// <summary>Tunables for the lifecycle policy. Defaults suit LAN remote play.</summary>
public sealed record SessionControllerOptions
{
    /// <summary>No video for this long while streaming means <see cref="SessionLifecycle.Degraded"/>.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// No video for this long means tear down and reconnect. Longer than <see cref="StallTimeout"/> because most
    /// stalls recover on their own, and a reconnect drops the session on the console.
    /// </summary>
    public TimeSpan ReconnectAfterStall { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>How often the watchdog evaluates liveness.</summary>
    public TimeSpan WatchdogInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>First reconnect delay; doubles each attempt up to <see cref="MaxBackoff"/>.</summary>
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Ceiling on the backoff delay.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Consecutive failed attempts before giving up.</summary>
    public int MaxReconnectAttempts { get; init; } = 6;

    /// <summary>
    /// Retries of a connect that has never streamed, before giving up. Smaller than
    /// <see cref="MaxReconnectAttempts"/>. [X]: chosen.
    /// </summary>
    public int MaxFirstConnectAttempts { get; init; } = 2;

    /// <summary>
    /// The longest a single connect attempt may take before it counts as failed. A backstop against an attempt
    /// that never returns. It must exceed the account rendezvous's own budget: thirty seconds each for the
    /// console to join, publish its seed and offer its candidates.
    /// </summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a session must last before it earns a fresh retry budget. A console entering rest mode completes
    /// a handshake and drops it at once; without this every such attempt would reset the budget and the client
    /// would reconnect forever.
    /// </summary>
    public TimeSpan MinimumHealthySession { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after a connect, with no keyframe yet, to ask the console for one; and then how often to ask
    /// again until one arrives. A lost first keyframe trips neither the decoder's backlog trigger nor the stall
    /// watchdog. The first ask waits so the keyframe a console sends at the start of every stream is not
    /// pre-empted.
    /// </summary>
    public TimeSpan FirstKeyFrameGrace { get; init; } = TimeSpan.FromSeconds(1);

    /// <inheritdoc cref="FirstKeyFrameGrace"/>
    public TimeSpan FirstKeyFrameRetryInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether this machine has a network to connect over. While it has none, a reconnect attempt is counted
    /// without being made, so a lost link is given up on in the backoffs' time. Null means always yes.
    /// </summary>
    public Func<bool>? HasNetwork { get; init; }
}
