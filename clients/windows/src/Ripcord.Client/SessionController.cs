using System.Diagnostics;
using Ripcord.Core.Input;
using Ripcord.Core.Power;
using Ripcord.Diagnostics;
using Ripcord.Core.Reactive;
using Ripcord.Core.Sessions;

namespace Ripcord.Client;

/// <summary>
/// Owns a streaming session's whole life: connect, watch, degrade, reconnect, tear down. It assigns
/// <see cref="SessionState.Degraded"/> and <see cref="SessionState.Reconnecting"/>.
///
/// <para>
/// Threading: <see cref="StartAsync"/> launches one background loop. All state transitions happen on that loop
/// or under <see cref="_gate"/>. <see cref="Status"/> observers are notified from whichever thread caused the
/// change, so a UI consumer must marshal to its own dispatcher.
/// </para>
/// </summary>
public sealed class SessionController : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<IStreamingSession>> _sessionFactory;
    private readonly IVideoDecodePipeline _pipeline;
    private readonly IObservable<ControllerStateFrame>? _controllerInput;
    private readonly IPowerThermalMonitor _power;
    private readonly SessionControllerOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private readonly Subject<SessionStatus> _status = new();
    private readonly Lock _gate = new();

    private CancellationTokenSource? _cts;
    private Task? _runLoop;
    private SessionConfig? _config;

    // The live session and its subscriptions, replaced wholesale on each reconnect.
    private IStreamingSession? _session;
    private IDisposable? _videoSub;
    private IDisposable? _audioSub;
    private IDisposable? _inputSub;
    private IDisposable? _statsSub;

    private long _lastFrameTicks;      // UtcTicks of the newest video frame; 0 = none this session
    private int _keyFrameSeen;         // 1 once this session has delivered a keyframe
    private long _lastBlindKeyFrameAskTicks;   // UtcTicks of the last ask while no keyframe had arrived
    private long _connectedAtTicks;    // UtcTicks of the last successful handshake
    private SessionStatistics? _lastStats;

    /// <param name="sessionFactory">
    /// Opens a session, once per connect attempt including reconnects. The token is the connect's own, so
    /// cancelling it abandons the attempt. The controller disposes what it returns, so the session must own
    /// everything it holds open (an association, a push channel) and dispose it with itself.
    /// </param>
    public SessionController(
        Func<CancellationToken, Task<IStreamingSession>> sessionFactory,
        IVideoDecodePipeline pipeline,
        IObservable<ControllerStateFrame>? controllerInput = null,
        IPowerThermalMonitor? power = null,
        SessionControllerOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _controllerInput = controllerInput;
        _power = power ?? new UnknownPowerThermalMonitor();
        _options = options ?? new SessionControllerOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Current lifecycle state.</summary>
    public SessionLifecycle Lifecycle { get; private set; } = SessionLifecycle.Idle;

    /// <summary>Latest status, also pushed to <see cref="Status"/> observers on every change.</summary>
    public SessionStatus CurrentStatus { get; private set; } =
        new(SessionLifecycle.Idle, "Not connected.");

    /// <summary>Status changes. Late subscribers should read <see cref="CurrentStatus"/> for the current value.</summary>
    public IObservable<SessionStatus> Status => _status;

    /// <summary>Most recent wire statistics, or null before the first sample.</summary>
    public SessionStatistics? LastStatistics => _lastStats;

    /// <summary>
    /// Whether the session asks the console to rest when it ends. Forwarded to the live session and remembered,
    /// so a reconnected session inherits the choice.
    /// </summary>
    public bool RestConsoleOnDisconnect
    {
        get
        {
            lock (_gate)
            {
                return _session?.RestConsoleOnDisconnect ?? _restConsoleOnDisconnect;
            }
        }
        set
        {
            lock (_gate)
            {
                _restConsoleOnDisconnect = value;
                if (_session is not null)
                {
                    _session.RestConsoleOnDisconnect = value;
                }
            }
        }
    }

    private bool _restConsoleOnDisconnect;

    /// <summary>
    /// Set by <see cref="StopAsync"/>, the one disconnect a person asks for. Only that teardown may rest the
    /// console; the others replace a stalled or dropped session.
    /// </summary>
    private volatile bool _stopRequested;

    /// <summary>
    /// While true, controller frames are dropped instead of forwarded to the console, for when an in-app overlay
    /// takes the pad. Setting it true also sends one neutral frame, so a gesture held when the overlay opened is
    /// released on the console.
    /// </summary>
    public bool SuspendInputForwarding
    {
        get => Volatile.Read(ref _inputSuspended) != 0;
        set
        {
            Volatile.Write(ref _inputSuspended, value ? 1 : 0);

            if (!value)
            {
                return;
            }

            IStreamingSession? session;
            lock (_gate)
            {
                session = _session;
            }

            try
            {
                session?.InputSink.SubmitControllerState(default);
            }
            catch (Exception)
            {
                // best-effort neutralization; a dropped release frame self-corrects on the next real one
            }
        }
    }

    private int _inputSuspended;

    /// <summary>
    /// How many statistics samples have arrived this session. Lets the UI tell a near-zero RTT from an RTT
    /// metric that is not being fed.
    /// </summary>
    public long StatisticsSampleCount => _statsSampleCount;

    private long _statsSampleCount;

    /// <summary>
    /// Why the controller last changed or capped quality, or empty with no live session. Paired with
    /// <see cref="RecommendedQuality"/>, so a target that differs from the request is attributed.
    /// </summary>
    public string QualityReason
    {
        get
        {
            IStreamingSession? session;
            lock (_gate)
            {
                session = _session;
            }

            try
            {
                return session?.BandwidthController.LastDecisionReason ?? string.Empty;
            }
            catch (InvalidOperationException)
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// What the adaptive controller thinks the quality should be, or null with no live session. A recommendation:
    /// the bitrate reaches the console via CONNECTION_QUALITY, but resolution and frame rate are fixed by the
    /// launchSpec at session start and change only on a reconnect.
    /// </summary>
    public BitrateDecision? RecommendedQuality
    {
        get
        {
            IStreamingSession? session;
            lock (_gate)
            {
                session = _session;
            }

            try
            {
                return session?.BandwidthController.RecommendBitrate();
            }
            catch (InvalidOperationException)
            {
                return null; // torn down between the read and the call
            }
        }
    }

    /// <summary>Milliseconds since the newest video frame, or null if none has arrived this session.</summary>
    public double? MillisecondsSinceLastFrame
    {
        get
        {
            long ticks = Volatile.Read(ref _lastFrameTicks);
            return ticks == 0 ? null : (_clock().UtcTicks - ticks) / (double)TimeSpan.TicksPerMillisecond;
        }
    }

    /// <summary>Milliseconds since the last successful handshake, or 0 if never connected.</summary>
    public double MillisecondsSinceConnect
    {
        get
        {
            long ticks = Volatile.Read(ref _connectedAtTicks);
            return ticks == 0 ? 0 : (_clock().UtcTicks - ticks) / (double)TimeSpan.TicksPerMillisecond;
        }
    }

    /// <summary>Begin connecting and keep the session alive until stopped or the retry budget runs out.</summary>
    public Task StartAsync(SessionConfig config, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_runLoop is not null)
            {
                throw new InvalidOperationException("This controller has already been started.");
            }

            _config = config;
            _restConsoleOnDisconnect = config.RestConsoleOnDisconnect;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runLoop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <summary>Stop deliberately. Idempotent; safe to call from a UI teardown path.</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _runLoop;
        }

        // Before the cancel: the loop's own teardown runs as soon as it sees it, and must know this is a stop.
        _stopRequested = true;
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (loop is not null)
        {
            // The loop swallows cancellation, so this completes rather than throwing.
            try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        await TeardownSessionAsync().ConfigureAwait(false);
        Transition(SessionLifecycle.Closed, "Disconnected.");
    }

    /// <summary>
    /// The lifecycle loop: connect, watch until the session ends, then decide whether to reconnect.
    /// </summary>
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        int attempt = 0;

        // Why the last attempt stopped, so the next attempt's status can say what failed.
        string? lastReason = null;

        // Whether this controller has streamed at all. Until it has, a retry is still the first connect: it says
        // "Connecting", not "Reconnecting", and it has the smaller budget (MaxFirstConnectAttempts).
        bool everStreamed = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                bool isRetry = attempt > 0;
                if (!everStreamed)
                {
                    Transition(
                        SessionLifecycle.Connecting,
                        isRetry
                            ? $"Trying again ({attempt} of {_options.MaxFirstConnectAttempts})…"
                            : "Connecting to your console…",
                        attempt);
                }
                else
                {
                    Transition(
                        isRetry ? SessionLifecycle.Reconnecting : SessionLifecycle.Connecting,
                        isRetry
                            ? $"Attempt {attempt} of {_options.MaxReconnectAttempts}."
                            : "Connecting to your console…",
                        isRetry ? attempt : 0,
                        reason: isRetry ? lastReason : null);
                }

                ConnectOutcome outcome = isRetry && everStreamed && _options.HasNetwork?.Invoke() == false
                    ? new ConnectOutcome(false, Retryable: true, NoNetwork)
                    : await ConnectWithinDeadlineAsync(cancellationToken).ConfigureAwait(false);

                if (outcome.Connected)
                {
                    everStreamed = true;
                    Transition(SessionLifecycle.Streaming, "Connected.");
                    DateTimeOffset streamingSince = _clock();

                    // Returns when the session ends or stalls past the reconnect threshold. Read why before the
                    // teardown drops the session: a session that closed itself can say (IStreamingSession.EndReason).
                    await WatchSessionAsync(cancellationToken).ConfigureAwait(false);
                    (string? endReason, SessionEndKind endKind) = CurrentEnd();
                    await TeardownSessionAsync().ConfigureAwait(false);

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    // The console ended it on purpose: no reconnect and no wake. Every reconnect wakes the console
                    // first (WakeBeforeRetry), which would undo a rest the console chose.
                    if (endKind == SessionEndKind.EndedByConsole
                        || (endKind == SessionEndKind.Unknown && IsEndedByConsole(endReason)))
                    {
                        Transition(SessionLifecycle.Ended, endReason!);
                        return;
                    }

                    // Only a session that lasted resets the budget. A console entering rest mode completes the
                    // handshake and drops it at once, so resetting on connect would loop forever.
                    if (_clock() - streamingSince >= _options.MinimumHealthySession)
                    {
                        attempt = 1;
                        lastReason = endReason;
                        continue;
                    }

                    attempt++;
                    if (attempt > _options.MaxReconnectAttempts)
                    {
                        Transition(
                            SessionLifecycle.Failed,
                            $"The console accepted {_options.MaxReconnectAttempts} connections and dropped each "
                            + "one immediately. It may be going into rest mode — wake it and try again.");
                        return;
                    }

                    // Back off on a flap too, so a console that is shutting down is not retried in a tight loop.
                    lastReason = endReason ?? "The stream dropped as soon as it started.";

                    TimeSpan flapBackoff = BackoffFor(attempt);
                    Transition(
                        SessionLifecycle.Reconnecting,
                        $"The stream dropped straight away. Retrying in {Math.Ceiling(flapBackoff.TotalSeconds)}s…",
                        attempt,
                        flapBackoff);

                    try
                    {
                        await _delay(flapBackoff, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                await TeardownSessionAsync().ConfigureAwait(false);

                // An unretryable failure is not retried. Nor is a console that ended the session while it was
                // starting: retrying would wake it to ask again.
                if (!outcome.Retryable || outcome.EndedByConsole)
                {
                    Transition(SessionLifecycle.Failed, outcome.Detail);
                    return;
                }

                attempt++;
                int budget = everStreamed ? _options.MaxReconnectAttempts : _options.MaxFirstConnectAttempts;
                if (attempt > budget)
                {
                    // A first connect's failure is its own cause; "couldn't reconnect" is not true of it.
                    Transition(
                        SessionLifecycle.Failed,
                        everStreamed
                            ? $"Couldn't reconnect after {budget} attempts. {outcome.Detail}"
                            : outcome.Detail);
                    return;
                }

                lastReason = outcome.Detail;

                TimeSpan backoff = BackoffFor(attempt);
                if (everStreamed)
                {
                    Transition(
                        SessionLifecycle.Reconnecting,
                        $"Connection failed. Retrying in {Math.Ceiling(backoff.TotalSeconds)}s…",
                        attempt,
                        backoff,
                        reason: outcome.Detail);
                }
                else
                {
                    Transition(
                        SessionLifecycle.Connecting,
                        $"That didn't work. Trying again in {Math.Ceiling(backoff.TotalSeconds)}s…",
                        attempt,
                        backoff);
                }

                try
                {
                    await _delay(backoff, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // deliberate stop
        }
        catch (Exception ex)
        {
            // The loop must never fault silently, or the UI would show "Connecting…" forever.
            Transition(SessionLifecycle.Failed, $"Unexpected error: {ex.Message}");
        }
    }

    /// <summary>
    /// Exponential backoff for an attempt, capped at <see cref="SessionControllerOptions.MaxBackoff"/>.
    /// Deterministic, with no jitter.
    /// </summary>
    public TimeSpan BackoffFor(int attempt)
    {
        double seconds = _options.InitialBackoff.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromSeconds(Math.Min(seconds, _options.MaxBackoff.TotalSeconds));
    }

    /// <summary>
    /// The token a live session was opened with: armed to cancel if the attempt overruns, disarmed once it
    /// succeeds. Disposed after the session, which outlives the attempt.
    /// </summary>
    private CancellationTokenSource? _attemptLifetime;

    /// <summary>
    /// One connect attempt, with a deadline it cannot exceed.
    ///
    /// <para>
    /// The deadline cancels the attempt; it does not just stop waiting for it. An account-route attempt left
    /// running stays joined to its cloud session, and a cloud session nobody is in makes a console refuse every
    /// later connection until it is restarted.
    /// </para>
    ///
    /// <para>
    /// The session keeps the token it was opened with for its whole lifetime, so the deadline is armed for the
    /// attempt, disarmed the moment it succeeds, and disposed with the session.
    /// </para>
    /// </summary>
    private async Task<ConnectOutcome> ConnectWithinDeadlineAsync(CancellationToken cancellationToken)
    {
        var attemptLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ArmDeadline(attemptLifetime);

        ConnectOutcome outcome;
        try
        {
            outcome = await TryConnectAsync(attemptLifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Ours, not the caller's: the deadline fired.
            ForgetDeadline();
            attemptLifetime.Dispose();
            return Overran();
        }
        catch
        {
            ForgetDeadline();
            attemptLifetime.Dispose();
            throw;
        }

        ForgetDeadline();

        if (!outcome.Connected)
        {
            attemptLifetime.Dispose();
            return outcome;
        }

        // Disarm, then check: the timer can fire between the attempt reporting success and this line, and a
        // session opened on a cancelled token is not connected.
        attemptLifetime.CancelAfter(Timeout.InfiniteTimeSpan);

        if (attemptLifetime.IsCancellationRequested)
        {
            attemptLifetime.Dispose();
            await TeardownSessionAsync().ConfigureAwait(false);
            return Overran();
        }

        // The session owns this now. Released by TeardownSessionAsync, which runs on every path out.
        _attemptLifetime = attemptLifetime;
        return outcome;

        ConnectOutcome Overran() => new(
            false,
            Retryable: true,
            $"The console didn't answer within {Math.Round(_options.ConnectTimeout.TotalSeconds)}s.");
    }

    /// <summary>Why a reconnect attempt was not made.</summary>
    public const string NoNetwork = "This PC has no network connection.";

    private readonly record struct ConnectOutcome(bool Connected, bool Retryable, string Detail, bool EndedByConsole = false);

    // The armed deadline, so a hold can pause it. All four under _deadlineGate, its own lock because a hold is
    // taken and released on the UI thread and must not contend with anything else here.
    private readonly Lock _deadlineGate = new();
    private CancellationTokenSource? _deadlineCts;
    private TimeSpan _deadlineLeft;
    private long _deadlineRunningSince;
    private int _deadlineHolds;

    /// <summary>The least a released hold leaves the attempt, so a passcode typed at the last moment can land.</summary>
    private static readonly TimeSpan DeadlineFloorAfterHold = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Pause the connect attempt's deadline while a person is answering it, the login passcode prompt being the
    /// case. Disposing the returned hold restarts the deadline with what was left, and never less than a short
    /// floor. A no-op when no attempt is armed. Safe from any thread.
    /// </summary>
    public IDisposable HoldConnectDeadline()
    {
        CancellationTokenSource? cts;
        lock (_deadlineGate)
        {
            cts = _deadlineCts;
            if (cts is null)
            {
                return new DeadlineHold(null, null);
            }

            if (_deadlineHolds++ == 0)
            {
                _deadlineLeft -= Stopwatch.GetElapsedTime(_deadlineRunningSince);
                cts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        return new DeadlineHold(this, cts);
    }

    private void ReleaseDeadlineHold(CancellationTokenSource cts)
    {
        lock (_deadlineGate)
        {
            // An attempt that has ended since is not this hold's to re-arm.
            if (!ReferenceEquals(_deadlineCts, cts) || --_deadlineHolds > 0)
            {
                return;
            }

            TimeSpan floor = DeadlineFloorAfterHold < _options.ConnectTimeout ? DeadlineFloorAfterHold : _options.ConnectTimeout;
            if (_deadlineLeft < floor)
            {
                _deadlineLeft = floor;
            }

            _deadlineRunningSince = Stopwatch.GetTimestamp();
            cts.CancelAfter(_deadlineLeft);
        }
    }

    private void ArmDeadline(CancellationTokenSource cts)
    {
        lock (_deadlineGate)
        {
            _deadlineCts = cts;
            _deadlineLeft = _options.ConnectTimeout;
            _deadlineRunningSince = Stopwatch.GetTimestamp();
            _deadlineHolds = 0;
            cts.CancelAfter(_options.ConnectTimeout);
        }
    }

    /// <summary>Forget the armed deadline, before anything disarms or disposes it, so no hold can re-arm it.</summary>
    private void ForgetDeadline()
    {
        lock (_deadlineGate)
        {
            _deadlineCts = null;
            _deadlineHolds = 0;
        }
    }

    private sealed class DeadlineHold(SessionController? owner, CancellationTokenSource? cts) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (owner is not null && Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseDeadlineHold(cts!);
            }
        }
    }

    private (string? Reason, SessionEndKind Kind) CurrentEnd()
    {
        lock (_gate)
        {
            return _session?.State == SessionState.Closed
                ? (_session.EndReason, _session.EndKind)
                : (null, SessionEndKind.Unknown);
        }
    }

    /// <summary>Build a session, run the handshake, and wire up media/input/stats on success.</summary>
    private async Task<ConnectOutcome> TryConnectAsync(CancellationToken cancellationToken)
    {
        IStreamingSession session;
        try
        {
            session = await _sessionFactory(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Retryable: opening a session reaches the network, and a rendezvous that timed out or a busy console
            // can clear. Except an explicit refusal: on the account route a console that answers 401 or 403 has
            // said no. Only those two codes. Nor a missing sign-in, which no second try supplies.
            bool refused = ex.Message.Contains("(HTTP 403", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("(HTTP 401", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Sign in to your PlayStation Network account", StringComparison.OrdinalIgnoreCase);

            return new ConnectOutcome(false, Retryable: !refused, $"Couldn't start a session: {ex.Message}");
        }

        lock (_gate)
        {
            _session = session;
        }

        try
        {
            SessionHandshakeResult result = await session
                .ConnectAsync(_config!, cancellationToken)
                .ConfigureAwait(false);

            if (!result.Succeeded)
            {
                string reason = result.FailureReason ?? "unknown reason";

                // The session's own word on it when it gives one; the reason's text only when it doesn't.
                return result.Kind switch
                {
                    SessionFailureKind.Retryable => new ConnectOutcome(false, Retryable: true, reason),
                    SessionFailureKind.Permanent => new ConnectOutcome(false, Retryable: false, reason),
                    SessionFailureKind.EndedByConsole => new ConnectOutcome(false, Retryable: false, reason, EndedByConsole: true),
                    _ => new ConnectOutcome(false, IsRetryable(reason), reason, IsEndedByConsole(reason)),
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ConnectOutcome(false, Retryable: true, ex.Message);
        }

        Volatile.Write(ref _connectedAtTicks, _clock().UtcTicks);
        Volatile.Write(ref _lastFrameTicks, 0);
        Volatile.Write(ref _keyFrameSeen, 0);
        Volatile.Write(ref _lastBlindKeyFrameAskTicks, 0);
        Subscribe(session);
        return new ConnectOutcome(true, Retryable: true, "Connected.");
    }

    /// <summary>
    /// Whether a session ended because the console ended it: its goodbye ("The console ended the session…") or its
    /// control connection closing cleanly. Not "The control connection failed…", which is a network fault and
    /// reconnects. Matched on the session's own words, as <see cref="IsRetryable"/> is.
    /// </summary>
    internal static bool IsEndedByConsole(string? endReason)
        => endReason is not null
           && (endReason.StartsWith("The console ended the session", StringComparison.Ordinal)
               || endReason.StartsWith("The console closed the control connection", StringComparison.Ordinal));

    /// <summary>
    /// Whether a handshake failure is worth retrying: yes, unless the reason clearly names a problem repetition
    /// cannot fix (missing pairing, rejected credentials).
    /// </summary>
    private static bool IsRetryable(string reason)
    {
        string[] permanent =
        [
            "not paired", "registration", "registkey", "credential", "unauthor",
            "rejected (403", "rejected (401", "control secrets",

            // The session's own wording is "/sess/init rejected (HTTP 403, …)", which the two above do not match.
            // [X]: whether a console still waking can answer 403 is unchecked.
            "rejected (http 403", "rejected (http 401",

            // A pairing with no companion key can't derive the control key however often it is tried.
            "pair the console again",

            // The login passcode: cancelled, impossible to enter here, or wrong too many times.
            // "Accepted the passcode but didn't start a session" is deliberately not here: it clears on a
            // reconnect.
            "sign-in cancelled", "no passcode entry is available", "rejected the passcode",
        ];

        foreach (string marker in permanent)
        {
            if (reason.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Route media and input, and stamp frame arrivals for the watchdog.</summary>
    private void Subscribe(IStreamingSession session)
    {
        _videoSub = session.VideoFrames.Subscribe(new Sink<EncodedVideoFrame>(frame =>
        {
            Volatile.Write(ref _lastFrameTicks, _clock().UtcTicks);
            if (frame.IsKeyFrame)
            {
                Volatile.Write(ref _keyFrameSeen, 1);
            }

            _pipeline.SubmitEncodedVideo(frame);
        }));

        _audioSub = session.AudioFrames.Subscribe(new Sink<EncodedAudioFrame>(_pipeline.SubmitEncodedAudio));

        _statsSub = session.Statistics.Subscribe(new Sink<SessionStatistics>(s =>
        {
            _lastStats = s;
            Interlocked.Increment(ref _statsSampleCount);
            RipcordEventSource.Log.NetworkSample(s.BitrateKbps, s.PacketLossRatio, s.RoundTripTimeMs, s.ReceiveQueueDepth);
            TraceQualityChanges(session);
        }));

        if (_controllerInput is not null)
        {
            _inputSub = _controllerInput.Subscribe(new Sink<ControllerStateFrame>(frame =>
            {
                // Dropped, not queued, while an overlay owns the pad (SuspendInputForwarding).
                if (Volatile.Read(ref _inputSuspended) == 0)
                {
                    session.InputSink.SubmitControllerState(frame);
                }
            }));
        }

        // Give the session's rate controller the device's power and thermal state, and keep it current.
        session.BandwidthController.ReportThermalPowerState(_power.Current);
        _power.Changed += OnPowerChanged;

        // When the decoder cannot catch up, the session asks the console for a fresh IDR.
        _pipeline.KeyFrameRequested += OnKeyFrameRequested;
    }

    /// <summary>
    /// Emit a trace event when the bandwidth controller's decision changes. Traced here because Ripcord.Core has
    /// no project references.
    /// </summary>
    private void TraceQualityChanges(IStreamingSession session)
    {
        try
        {
            BitrateDecision decision = session.BandwidthController.RecommendBitrate();
            if (decision == _lastTracedQuality)
            {
                return;
            }

            _lastTracedQuality = decision;
            RipcordEventSource.Log.QualityChanged(
                decision.Width,
                decision.Height,
                decision.Fps,
                decision.BitrateKbps,
                session.BandwidthController.LastDecisionReason);
        }
        catch (InvalidOperationException)
        {
            // Session torn down between the sample and the read.
        }
    }

    private BitrateDecision? _lastTracedQuality;

    /// <summary>
    /// The first-keyframe latch (<see cref="SessionControllerOptions.FirstKeyFrameGrace"/>): until this session has
    /// delivered a keyframe, ask for one once the grace has passed and again every retry interval.
    /// </summary>
    private void AskForAFirstKeyFrameIfDue(IStreamingSession session)
    {
        if (Volatile.Read(ref _keyFrameSeen) != 0)
        {
            return;
        }

        long now = _clock().UtcTicks;
        long connectedAt = Volatile.Read(ref _connectedAtTicks);
        long lastAsk = Volatile.Read(ref _lastBlindKeyFrameAskTicks);
        if (connectedAt == 0 || now - connectedAt < _options.FirstKeyFrameGrace.Ticks
            || (lastAsk != 0 && now - lastAsk < _options.FirstKeyFrameRetryInterval.Ticks))
        {
            return;
        }

        Volatile.Write(ref _lastBlindKeyFrameAskTicks, now);
        RipcordEventSource.Log.KeyFrameRequested("no keyframe since the stream started");
        try
        {
            session.RequestKeyFrame();
        }
        catch (Exception)
        {
            // Best-effort: the next tick asks again.
        }
    }

    private void OnKeyFrameRequested()
    {
        IStreamingSession? session;
        lock (_gate)
        {
            session = _session;
        }

        RipcordEventSource.Log.KeyFrameRequested("decoder backlog resynchronisation");

        try
        {
            session?.RequestKeyFrame();
        }
        catch (Exception)
        {
            // Best-effort recovery hint; never let it disturb the decode path.
        }
    }

    private void OnPowerChanged(PowerState state)
    {
        IStreamingSession? session;
        lock (_gate)
        {
            session = _session;
        }

        try
        {
            session?.BandwidthController.ReportThermalPowerState(state);
        }
        catch (InvalidOperationException)
        {
            // Session torn down between the read and the call; nothing to report to.
        }
    }

    /// <summary>
    /// Watch a live session. Returns when it needs replacing: the session closed itself, or video has been absent
    /// past the reconnect threshold.
    /// </summary>
    private async Task WatchSessionAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _delay(_options.WatchdogInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            IStreamingSession? session;
            lock (_gate)
            {
                session = _session;
            }

            if (session is null || session.State == SessionState.Closed)
            {
                return; // the session gave up on its own; the loop decides whether to reconnect
            }

            AskForAFirstKeyFrameIfDue(session);

            double sinceFrame = SinceLastFrameOrConnectMs();

            // A stalled picture is not a stalled session: a static scene gives the encoder nothing to send while
            // the console is healthy. Only inbound datagrams prove the far end is alive; our own loss-report loop
            // is timer-driven and produces statistics regardless.
            double? sinceConsole = session.MillisecondsSinceConsoleActivity;
            bool consoleStillTalking =
                sinceConsole is double quiet && quiet < _options.StallTimeout.TotalMilliseconds;

            if (consoleStillTalking)
            {
                // Healthy but idle. Recover the lifecycle if a previous dip had degraded it, then keep watching.
                // Must be continue, not return: returning tells the outer loop to replace the session.
                if (Lifecycle == SessionLifecycle.Degraded)
                {
                    Transition(SessionLifecycle.Streaming, "Connected.");
                }

                continue;
            }

            if (sinceFrame >= _options.ReconnectAfterStall.TotalMilliseconds)
            {
                // Too long for a dropped IDR: replace the session.
                return;
            }

            if (sinceFrame >= _options.StallTimeout.TotalMilliseconds)
            {
                if (Lifecycle != SessionLifecycle.Degraded)
                {
                    Transition(SessionLifecycle.Degraded, "Video has stopped — trying to recover…");
                }
            }
            else if (Lifecycle == SessionLifecycle.Degraded)
            {
                // Recovered without a reconnect.
                Transition(SessionLifecycle.Streaming, "Connected.");
            }
        }
    }

    /// <summary>
    /// Time to measure a stall against: since the last frame or, before any frame, since the handshake, so a
    /// session that connects but never delivers video is still caught.
    /// </summary>
    private double SinceLastFrameOrConnectMs()
    {
        long frameTicks = Volatile.Read(ref _lastFrameTicks);
        long baseline = frameTicks != 0 ? frameTicks : Volatile.Read(ref _connectedAtTicks);
        return baseline == 0 ? 0 : (_clock().UtcTicks - baseline) / (double)TimeSpan.TicksPerMillisecond;
    }

    private async Task TeardownSessionAsync()
    {
        IStreamingSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
        }

        _power.Changed -= OnPowerChanged;
        _pipeline.KeyFrameRequested -= OnKeyFrameRequested;

        _inputSub?.Dispose();
        _videoSub?.Dispose();
        _audioSub?.Dispose();
        _statsSub?.Dispose();
        _inputSub = _videoSub = _audioSub = _statsSub = null;

        if (session is not null)
        {
            // Rest only on a person's stop, and then as they last chose. A replacement session is seeded from the
            // connect-time config, so the choice is applied here.
            session.RestConsoleOnDisconnect = _stopRequested && _restConsoleOnDisconnect;

            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* teardown races are not worth failing a reconnect over */ }
        }

        // The disarmed deadline. Disposed after the session, whose teardown may still use the token.
        CancellationTokenSource? lifetime = _attemptLifetime;
        _attemptLifetime = null;
        lifetime?.Dispose();
    }

    private void Transition(
        SessionLifecycle lifecycle, string detail, int attempt = 0, TimeSpan? nextRetry = null, string? reason = null)
    {
        Lifecycle = lifecycle;
        var status = new SessionStatus(lifecycle, detail, attempt, nextRetry, reason);
        CurrentStatus = status;

        // Trace every transition, with the reason beside the detail.
        string traced = reason is null ? detail : $"{detail} ({reason})";
        RipcordEventSource.Log.SessionStateChanged(lifecycle.ToString(), traced);
        if (lifecycle == SessionLifecycle.Failed)
        {
            RipcordEventSource.Log.SessionFailed(traced);
        }
        else if (lifecycle == SessionLifecycle.Reconnecting && nextRetry is { } delay)
        {
            RipcordEventSource.Log.ReconnectScheduled(attempt, delay.TotalMilliseconds, traced);
        }

        _status.OnNext(status);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        lock (_gate)
        {
            _cts?.Dispose();
            _cts = null;
            _runLoop = null;
        }

        _status.OnCompleted();
    }

    private sealed class Sink<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }
}
