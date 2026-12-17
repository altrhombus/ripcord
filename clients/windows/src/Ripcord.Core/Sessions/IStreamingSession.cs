namespace Ripcord.Core.Sessions;

public enum SessionState
{
    Connecting,
    Streaming,
    Degraded,
    Reconnecting,
    Closed,
}

/// <summary>
/// What a failed handshake means for trying again, said as a value rather than in the reason's words. A backend
/// that says nothing leaves it <see cref="Unknown"/>, and the controller judges the reason's text instead; that
/// text is matched in English, so a reworded message changes the behaviour.
/// </summary>
public enum SessionFailureKind
{
    Unknown,

    /// <summary>Worth another attempt: a timeout, a moment with no route.</summary>
    Retryable,

    /// <summary>An answer, not a fault: trying again asks the same question (a refusal, a cancelled passcode).</summary>
    Permanent,

    /// <summary>The console ended the session while it was starting. Final, and the console is not woken again.</summary>
    EndedByConsole,
}

public sealed record SessionHandshakeResult(
    bool Succeeded, string? FailureReason, SessionFailureKind Kind = SessionFailureKind.Unknown)
{
    /// <summary>
    /// The console itself refused the session (managed: its <c>/sess/init</c> answered 401 or 403; the Rust engine
    /// reports any of its refusals, /sess or SESSION_REPLY, the same way): an answer, not a fault,
    /// and usually final. The one known exception is a console paired moments ago, which can refuse for a few
    /// seconds before it accepts, so a caller that knows of a fresh pairing may try once more.
    /// </summary>
    public bool RefusedByConsole { get; init; }
}

/// <summary>How a running session ended, as a value; see <see cref="SessionFailureKind"/> for why.</summary>
public enum SessionEndKind
{
    Unknown,

    /// <summary>The console ended it: its goodbye, or its control connection closing cleanly. No reconnect.</summary>
    EndedByConsole,

    /// <summary>The connection to the console failed. Worth reconnecting.</summary>
    ConnectionFailed,
}

/// <param name="BitrateKbps">
/// The <em>measured</em> incoming bitrate over the last sampling window, not the requested rate. 0 before the
/// first sample.
/// </param>
public sealed record SessionStatistics(
    double RoundTripTimeMs,
    int BitrateKbps,
    double Fps,
    double PacketLossRatio,
    double DecodeTimeMs,
    int ReceiveQueueDepth = 0,
    /// <summary>MTU declared to the console in the launchSpec, measured where possible. Session-constant rather
    /// than per-sample, but carried here because this is the record that already reaches the overlay.</summary>
    int DeclaredMtu = 0,
    /// <summary>Round-trip time declared at launch, or null if the bring-up could not measure one. Distinct from
    /// <see cref="RoundTripTimeMs"/>, which is the live per-sample figure.</summary>
    double? DeclaredRttMs = null,
    /// <summary>Whether the declared MTU was VERIFIED by the senkusha probe on the real path, as opposed to
    /// inferred from the local interface. Surfaced because a measurement and an assumption should not read
    /// identically.</summary>
    bool MtuConfirmed = false,
    /// <summary>The bitrate the console says it is aiming for, in kbps; 0 until it says. Beside
    /// <see cref="BitrateKbps"/>, the rate that arrived, it shows whether the console is holding back.</summary>
    int ConsoleTargetBitrateKbps = 0);

/// <summary>
/// The seam every protocol backend implements. This must stay free of any platform-specific
/// concept - it's what lets a second console family's backend slot in later without rearchitecting
/// the first one.
/// </summary>
public interface IStreamingSession : IAsyncDisposable
{
    Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken);

    IObservable<EncodedVideoFrame> VideoFrames { get; }

    IObservable<EncodedAudioFrame> AudioFrames { get; }

    ISessionInputSink InputSink { get; }

    IBandwidthController BandwidthController { get; }

    SessionState State { get; }

    /// <summary>
    /// Why the session closed on its own, in words a person can read, or null when it has not, or when the
    /// backend cannot say. Read by <c>SessionController</c> once the session reaches
    /// <see cref="SessionState.Closed"/>, so a reconnect can say what it is reconnecting from.
    /// </summary>
    string? EndReason => null;

    /// <summary>What kind of ending <see cref="EndReason"/> describes, or <see cref="SessionEndKind.Unknown"/>.</summary>
    SessionEndKind EndKind => SessionEndKind.Unknown;

    /// <summary>
    /// Milliseconds since ANYTHING arrived from the console, or null if nothing has yet.
    ///
    /// <para>
    /// Deliberately separate from video-frame liveness. A static scene gives the encoder nothing to encode, so
    /// frames stop while the session is healthy — a stall watchdog that cannot tell those apart will reconnect a
    /// working session because the user paused their game.
    /// </para>
    /// </summary>
    double? MillisecondsSinceConsoleActivity { get; }

    IObservable<SessionStatistics> Statistics { get; }

    /// <summary>
    /// Whether to ask the console to enter rest mode when this session ends. Seeded from
    /// <see cref="SessionConfig.RestConsoleOnDisconnect"/> at connect, but settable right up until teardown —
    /// the user makes this choice at the disconnect prompt, not at connect — and read once, during disposal.
    /// A backend with no rest concept may leave this a no-op.
    /// </summary>
    bool RestConsoleOnDisconnect { get; set; }

    /// <summary>
    /// Ask the console for a fresh key frame (IDR). Used to resynchronise after frames have been dropped: the
    /// reference chain is broken at that point, so a clean restart point is the fastest route back to a correct
    /// picture. Best-effort and expected to be rate-limited by the implementation — callers may invoke it
    /// whenever they detect corruption without worrying about flooding the uplink.
    /// </summary>
    void RequestKeyFrame();
}
