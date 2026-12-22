using System.Globalization;
using Ripcord.Client;
using Ripcord.Core.Input;
using Ripcord.Core.Sessions;
using Ripcord.Core.Settings;
using Ripcord.Diagnostics;
using Ripcord.Presentation.Threading;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Sessions;

/// <summary>
/// What the streaming surface says: the status overlay's wording and the diagnostics readout's formatting,
/// arithmetic and threshold judgement. The device is read through <see cref="IVideoPipelineStats"/>; anything
/// touching a device, a presenter or a native handle stays in the front end.
/// </summary>
public sealed class SessionViewModel : ObservableState<SessionViewState>
{
    private readonly IVideoPipelineStats _pipeline;
    private readonly Func<DateTimeOffset> _clock;

    // Holds each connect line long enough to be read. See ShowConnectStage.
    private readonly ConnectGate _gate = new();

    private DateTimeOffset? _connectStartedAt;
    private bool _connectEscapeVisible;

    /// <summary>Decides which health verdicts raise the notice over the game.</summary>
    private readonly HealthAlertGate _alertGate = new();

    private bool _alertRaised;

    /// <summary>How the player is driving, for the rung-1 notice's hint. Starts as pointer.</summary>
    private InputMode _inputMode = InputMode.Pointer;

    private DiagnosticsRung _rung;

    private ConnectPhase? _phase;

    private DateTimeOffset? _traceStartedAt;

    /// <summary>Which rung the toggle comes back to.</summary>
    private DiagnosticsRung _lastShown = DiagnosticsRung.Summary;

    private RipcordSettings _settings;

    // ---- overlay ----
    private bool _statusVisible = true;
    private string _statusHeadline = Strings.Session_Starting;
    private string _statusDetail = string.Empty;
    private string _statusTechnical = string.Empty;
    private bool _statusBusy = true;
    private bool _statusTerminal;

    // The terminal status is the console ending the stream rather than a failure; see SessionViewState.StatusLeadsBack.
    private bool _statusEndedByConsole;

    // The failure shown says to sign in again; see SessionViewState.StatusSignInVisible.
    private bool _statusOffersSignIn;

    // After the console ended the stream: what it said when asked whether it is awake. Null while asking.
    // See ReportConsoleAfterEnd.
    private bool? _endedConsoleAwake;
    private bool _endedConsoleAnswered;
    private bool _isStreamLive;

    // A picture has been shown, so a frozen frame is what any later status sits on; see StatusOverPicture.
    private bool _hasShownPicture;

    // The session is reconnecting, which is when the way out reads "Stop trying" (design.md).
    private bool _reconnecting;

    // When the current wake began, for the one line a long wake earns; see TickConnect.
    private DateTimeOffset? _wakingSince;

    // ConnectPlan.Notice, shown under each "Connecting" and "Reconnecting" of this stream. Set on the UI thread
    // before the session starts, so the status callbacks that read it come after the write.
    private string? _connectNotice;

    // ---- diagnostics ----
    private SessionDiagnosticsState _diagnostics = SessionDiagnosticsState.Empty;

    // Rate sampling. Cumulative counters differenced against the previous sample, so the interval matters.
    private long _prevDecodedFrames;
    private long _prevPresentedFrames;
    private long _prevAudioFrames;
    private long _prevSampleTicks;

    // An unchanged pill set must keep the same list instance: record equality is reference equality for a
    // list, so a fresh list each tick would make every state "changed".
    private IReadOnlyList<CapabilityPill> _pills = [];
    private string _pillSignature = string.Empty;

    // Every currently-attached pad, keyed by id. Several can be attached at once.
    private readonly Dictionary<string, string> _controllers = [];

    /// <summary>
    /// Shortest sampling interval that yields a meaningful rate: half the stats timer's nominal 500 ms. A
    /// shorter one is a bunched tick and is skipped, not clamped, so the next interval is measured from the
    /// last good sample.
    /// </summary>
    public static readonly TimeSpan MinimumSampleInterval = TimeSpan.FromMilliseconds(250);

    public SessionViewModel(
        IVideoPipelineStats pipeline,
        RipcordSettings settings,
        IUiDispatcher dispatcher,
        Func<DateTimeOffset>? clock = null)
        : base(dispatcher)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        // Read once: the setting is how much of the HUD is up when a stream starts.
        _rung = _settings.DiagnosticsRungOnConnect;
    }

    /// <summary>
    /// Rolling history for the sparklines. 60 samples at the 500 ms cadence is 30 seconds. Outside the state
    /// record: the front end plots it by walking the samples.
    /// </summary>
    public MetricHistory FpsHistory { get; } = new(60);

    /// <summary>
    /// The most recent sample as raw numbers, for the session trace. Null until a live sample has been
    /// taken. Outside the state record, like the histories: the front end reads it on the tick that produced it.
    /// </summary>
    public SessionSample? LastSample { get; private set; }

    public MetricHistory LossHistory { get; } = new(60);

    public MetricHistory RttHistory { get; } = new(60);

    public MetricHistory BitrateHistory { get; } = new(60);

    /// <summary>
    /// Full scale for the bitrate plot: a little above the configured cap, so a stream at its ceiling draws
    /// near the top.
    /// </summary>
    public double BitrateFullScaleMbps => Math.Max(1, _settings.BitrateKbps / 1000.0 * 1.2);

    /// <summary>The bitrate plot. No threshold rule and no severity.</summary>
    public MetricPlot BitratePlot => new(BitrateFullScaleMbps, WarnFraction: null);

    /// <summary>
    /// The frame-rate plot, scaled to the requested rate with headroom. The one plot whose threshold is not
    /// its ceiling: the rule is drawn where a shortfall begins.
    /// </summary>
    public MetricPlot FramesPlot => new(
        FramesFullScale,
        WarnFraction: StreamHealthAssessor.FpsShortfallFactor / FramesHeadroom);

    /// <summary>The latency plot. Full scale is the warn threshold, so the rule sits along the top.</summary>
    public static MetricPlot LatencyPlot { get; } = new(RttFullScaleMs, WarnFraction: 1);

    /// <summary>The loss plot. Full scale is the warn threshold, so the rule sits along the top.</summary>
    public static MetricPlot LossPlot { get; } = new(LossFullScalePercent, WarnFraction: 1);

    /// <summary>Headroom above the requested frame rate, so a stream exactly at target is not drawn clipped.</summary>
    private const double FramesHeadroom = 1.2;

    private double FramesFullScale => Math.Max(1, _settings.TargetFps * FramesHeadroom);

    /// <summary>
    /// Full scale for the loss plot: the health assessor's warn threshold, so the line touching the top means
    /// "loss is now a problem" and a small loss is still visible.
    /// </summary>
    public static double LossFullScalePercent => StreamHealthAssessor.LossWarnRatio * 100.0;

    /// <summary>Full scale for the latency plot, on the same principle as loss.</summary>
    public static double RttFullScaleMs => StreamHealthAssessor.RttWarnMs;

    // ---- transitions ---------------------------------------------------------------------------

    /// <summary>
    /// Show the HUD at the rung it was last on, or hide it. A toggle, never a cycle: it does not go a rung
    /// deeper (<see cref="ShowDiagnosticsDetail"/> does).
    /// </summary>
    public void ToggleDiagnostics() => Mutate(() =>
    {
        if (_rung == DiagnosticsRung.Hidden)
        {
            _rung = _lastShown;
        }
        else
        {
            _lastShown = _rung;
            _rung = DiagnosticsRung.Hidden;
        }
    });

    /// <summary>Tell the surface how the player is driving. The front end's input-mode tracker decides and debounces.</summary>
    public void SetInputMode(InputMode mode) => Mutate(() => _inputMode = mode);

    /// <summary>
    /// Which hint rung 1 may offer, given the input in the player's hands. None for a controller: nothing in
    /// the stream layer takes gamepad input.
    /// </summary>
    private static AlertHint HintFor(InputMode mode) => mode switch
    {
        InputMode.Touch => AlertHint.Tap,
        InputMode.Controller => AlertHint.None,
        _ => AlertHint.Key,
    };

    /// <summary>Go one rung deeper, from the summary strip to the full instrument panel.</summary>
    public void ShowDiagnosticsDetail() => Mutate(() => _rung = DiagnosticsRung.Full);

    /// <summary>Come back up to the summary strip.</summary>
    public void HideDiagnosticsDetail() => Mutate(() => _rung = DiagnosticsRung.Summary);

    /// <summary>Settings can change under a live session (the user has another window open).</summary>
    public void UseSettings(RipcordSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Mutate(() => _settings = settings);
    }

    /// <summary>
    /// Something this connect changed from what the user chose (<see cref="ConnectPlan.Notice"/>), or null. Call it
    /// on the UI thread before the session starts.
    /// </summary>
    public void SetConnectNotice(string? notice) => _connectNotice = notice;

    /// <summary>
    /// Say what is happening. <paramref name="terminal"/> means the session will not leave this state on its
    /// own, so the busy indicator goes away and the user is offered something to do.
    /// </summary>
    public void ShowStatus(string headline, string detail, bool terminal) => Mutate(() =>
    {
        _statusVisible = true;
        _statusHeadline = headline ?? string.Empty;
        _statusDetail = detail ?? string.Empty;
        _statusTechnical = string.Empty;
        _statusOffersSignIn = false;
        _statusBusy = !terminal;
        _statusTerminal = terminal;
        _statusEndedByConsole = false;

        // A reconnect, a stall and a close all come through here, and none is a connect phase.
        _phase = null;
    });

    /// <summary>
    /// Show one step of the connect sequence. Unlike <see cref="ShowStatus"/>, it carries a phase
    /// (<see cref="SessionViewState.Phase"/>).
    /// </summary>
    public void ShowConnectStage(ConnectStage stage)
    {
        ArgumentNullException.ThrowIfNull(stage);

        // Offered to the gate, not shown directly. Null means nothing is due yet, so what is up stays up.
        if (_gate.Offer(stage, _clock()) is { } shown)
        {
            Apply(shown);
        }
    }

    /// <summary>
    /// Let the connect gate see the clock, so a stage that hangs is shown. Call it from the timer that samples
    /// telemetry.
    /// </summary>
    public void TickConnect()
    {
        if (_gate.Tick(_clock()) is { } shown && shown.Headline != _statusHeadline)
        {
            Apply(shown);
        }

        // One line, once, on a wake that has run long: the headline stays and the detail says the wait is
        // expected.
        string note = Strings.Connect_WakeTakesAWhile;
        if (_phase == ConnectPhase.Waking
            && !_statusTerminal
            && _wakingSince is { } since
            && _clock() - since >= WakeNoteAfter
            && !_statusDetail.Contains(note, StringComparison.Ordinal))
        {
            string detail = $"{_statusDetail} {note}".Trim();
            Mutate(() => _statusDetail = detail);
        }

        // The way out, once a connect has run long enough to feel stuck. Not offered on entry.
        bool escape = _statusVisible
                      && !_statusTerminal
                      && _connectStartedAt is { } started
                      && _clock() - started >= ConnectEscapeAfter;

        if (escape != _connectEscapeVisible)
        {
            Mutate(() => _connectEscapeVisible = escape);
        }
    }

    /// <summary>How long a connect runs before it offers a way out of itself.</summary>
    public static readonly TimeSpan ConnectEscapeAfter = TimeSpan.FromSeconds(3);

    /// <summary>Forget the previous attempt and restart the connect clock.</summary>
    public void ResetConnect()
    {
        _gate.Reset();
        Mutate(() =>
        {
            _connectStartedAt = _clock();
            _connectEscapeVisible = false;
        });
    }

    private void Apply(ConnectStage stage)
    {
        // Decided here, not in the posted closure: freshness is decided before posting.
        DateTimeOffset now = _clock();
        DateTimeOffset? wakingSince = stage.Phase == ConnectPhase.Waking && !stage.Terminal
            ? _wakingSince ?? now
            : null;

        Mutate(() => ApplyStage(stage, wakingSince));
    }

    private void ApplyStage(ConnectStage stage, DateTimeOffset? wakingSince)
    {
        _wakingSince = wakingSince;
        _statusVisible = true;
        _statusHeadline = stage.Headline;
        _statusDetail = stage.Detail;
        _statusTechnical = stage.Technical;
        _statusBusy = !stage.Terminal;
        _statusTerminal = stage.Terminal;
        _statusEndedByConsole = false;
        _phase = stage.Phase;
    }

    /// <summary>How long a wake runs before the screen says that is normal.</summary>
    public static readonly TimeSpan WakeNoteAfter = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What the console said, asked after it ended the stream: true awake, false in rest mode, null silent. The
    /// ended screen then offers Connect again, Wake &amp; play, or Try again (docs/console-flow.md). Each answer
    /// replaces the last. Ignored unless the console ended the stream and that screen is still up.
    /// </summary>
    public void ReportConsoleAfterEnd(bool? awake) => Mutate(() =>
    {
        if (!_statusEndedByConsole || !_statusTerminal)
        {
            return;
        }

        _endedConsoleAwake = awake;
        _endedConsoleAnswered = true;
        _statusDetail = awake switch
        {
            true => Strings.Session_ConsoleEndedAwake,
            false => Strings.Session_ConsoleEndedResting,
            null => Strings.Session_ConsoleEndedSilent,
        };
    });

    /// <summary>
    /// The console ended the stream and can't be asked whether it is awake (<see cref="ConsoleEndCheck.CanAsk"/>):
    /// the ended screen says so and offers Connect again. Ignored as <see cref="ReportConsoleAfterEnd"/> is.
    /// </summary>
    public void ReportConsoleEndedUnasked() => Mutate(() =>
    {
        if (!_statusEndedByConsole || !_statusTerminal)
        {
            return;
        }

        _endedConsoleAwake = null;
        _endedConsoleAnswered = false;
        _statusDetail = Strings.Session_ConsoleEndedUnasked;
    });

    public void HideStatus() => Mutate(() =>
    {
        _statusVisible = false;
        _statusBusy = false;
    });

    /// <summary>
    /// Translate a lifecycle change into what the overlay says. <see cref="SessionLifecycle.Degraded"/> shows
    /// a non-terminal status and keeps the stream considered live.
    /// </summary>
    public void ApplyLifecycle(SessionStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);

        // The controller has the screen from its first real status on. Without the reset, TickConnect would
        // put the flow's last stage back over any status with a different headline.
        if (status.Lifecycle != SessionLifecycle.Idle)
        {
            _gate.Reset();
        }

        switch (status.Lifecycle)
        {
            case SessionLifecycle.Streaming:
                Mutate(() =>
                {
                    _isStreamLive = true;
                    _hasShownPicture = true;
                    _reconnecting = false;
                    _statusVisible = false;
                    _statusBusy = false;
                });
                break;

            case SessionLifecycle.Degraded:
                ShowStatus(Strings.Session_ReconnectingVideo, status.Detail, terminal: false);
                break;

            case SessionLifecycle.Connecting:
            case SessionLifecycle.Reconnecting:
                // A fresh attempt starts with no notice raised.
                Mutate(() =>
                {
                    _alertGate.Reset();
                    _alertRaised = false;
                });
                // The controller's sentence leads and its raw reason is kept as the technical line. When this
                // PC has no network, the detail says that in place of the socket's wording.
                string detail = IsOffline(status.Reason)
                    ? Strings.Session_Offline
                    : status.Detail;

                ShowStatus(
                    status.Lifecycle == SessionLifecycle.Connecting
                        ? Strings.Session_Connecting
                        : Strings.Session_Reconnecting,
                    _connectNotice is null ? detail : $"{detail} {_connectNotice}".Trim(),
                    terminal: false);
                // The trail stays up at its third phase: the session's "Connecting" is the handshake the
                // connect sequence led to, and a reconnect is that handshake again.
                bool reconnecting = status.Lifecycle == SessionLifecycle.Reconnecting;
                Mutate(() =>
                {
                    _statusTechnical = status.Reason ?? string.Empty;
                    _phase = ConnectPhase.Connecting;
                    _reconnecting = reconnecting;
                });
                break;

            case SessionLifecycle.Failed:
                Mutate(() =>
                {
                    _isStreamLive = false;
                    _statusVisible = true;
                    _statusHeadline = Strings.Session_CouldNotConnect;

                    // Plain words first; the controller's raw reason kept, small, for a bug report (FailureCopy).
                    PlainFailure failure = FailureCopy.ForConnect(status.Detail);
                    _statusDetail = failure.Message;
                    _statusTechnical = failure.Technical;
                    _statusOffersSignIn = failure.OffersSignIn;
                    _statusBusy = false;
                    _statusTerminal = true;
                    _statusEndedByConsole = false;

                    // A failure is not a step of the connect sequence, so the trail goes (SessionViewState.Phase).
                    _phase = null;
                });
                break;

            case SessionLifecycle.Ended:
                // Terminal like a failure, but worded as the console's choice. Its own reason is kept as the
                // technical line, and going back leads (SessionViewState.StatusLeadsBack).
                Mutate(() =>
                {
                    _isStreamLive = false;
                    _statusVisible = true;
                    _statusHeadline = Strings.Session_ConsoleEnded;

                    // The console's reason does not say whether it went to rest, so the detail waits for its
                    // answer (ReportConsoleAfterEnd).
                    _statusDetail = Strings.Session_ConsoleEndedChecking;
                    _endedConsoleAwake = null;
                    _endedConsoleAnswered = false;
                    _statusTechnical = status.Detail ?? string.Empty;
                    _statusBusy = false;
                    _statusTerminal = true;
                    _statusEndedByConsole = true;
                    _phase = null;
                });
                break;

            case SessionLifecycle.Closed:
                Mutate(() =>
                {
                    _isStreamLive = false;
                    _statusVisible = false;
                    _statusBusy = false;
                });
                break;
        }
    }

    /// <summary>
    /// A pad was attached or detached. Records the device id, the transport and the engine. The front end maps
    /// its own transport enum onto <see cref="ControllerLink"/>.
    /// </summary>
    public void ApplyControllerConnection(string controllerId, bool connected, ControllerLink link, string? engine)
    {
        ArgumentException.ThrowIfNullOrEmpty(controllerId);

        Mutate(() =>
        {
            if (!connected)
            {
                _controllers.Remove(controllerId);
                return;
            }

            string transport = link switch
            {
                ControllerLink.Usb => "USB",
                ControllerLink.Bluetooth => "Bluetooth",
                _ => "transport n/a",
            };

            _controllers[controllerId] =
                $"{controllerId} · {transport} · {(string.IsNullOrEmpty(engine) ? "?" : engine)}";
        });
    }

    /// <summary>
    /// Take one diagnostics sample. Returns false when the histories did not change, so a caller can skip
    /// redrawing graphs: no pipeline yet, less than <see cref="MinimumSampleInterval"/> since the last sample,
    /// or no session.
    /// </summary>
    public bool Sample(SessionTelemetry telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        if (!_pipeline.IsReady)
        {
            return false;
        }

        VideoPipelineSnapshot s = _pipeline.Read();
        DateTimeOffset now = _clock();
        long nowTicks = now.UtcTicks;
        double seconds = _prevSampleTicks == 0
            ? 0
            : (nowTicks - _prevSampleTicks) / (double)TimeSpan.TicksPerSecond;

        if (_prevSampleTicks != 0 && seconds < MinimumSampleInterval.TotalSeconds)
        {
            return false;
        }

        double decodeFps = seconds > 0 ? (s.DecodedFrames - _prevDecodedFrames) / seconds : 0;
        double presentFps = seconds > 0 ? (s.PresentedFrames - _prevPresentedFrames) / seconds : 0;
        double audioFps = seconds > 0 ? (s.AudioFramesDecoded - _prevAudioFrames) / seconds : 0;

        _prevDecodedFrames = s.DecodedFrames;
        _prevPresentedFrames = s.PresentedFrames;
        _prevAudioFrames = s.AudioFramesDecoded;
        _prevSampleTicks = nowTicks;

        SessionStatistics stats = telemetry.Statistics;

        if (telemetry.HasSession)
        {
            // Recorded before composing, so the newest sample is in the history the front end is about to plot.
            FpsHistory.Add(presentFps);
            LossHistory.Add(stats.PacketLossRatio * 100.0);
            RttHistory.Add(stats.RoundTripTimeMs);
            BitrateHistory.Add(stats.BitrateKbps / 1000.0);
        }

        Mutate(() =>
        {
            _diagnostics = ComposeDiagnostics(s, telemetry, decodeFps, presentFps, audioFps);

            // The same numbers, unformatted, for the trace. Must come after the recompose above: before it,
            // _diagnostics.HealthLevel is still the previous tick's verdict.
            if (telemetry.HasSession)
            {
                _traceStartedAt ??= now;
                LastSample = new SessionSample(
                    ElapsedSeconds: (now - _traceStartedAt.Value).TotalSeconds,
                    PresentFps: presentFps,
                    DecodeFps: decodeFps,
                    LossPercent: stats.PacketLossRatio * 100.0,
                    RttMs: stats.RoundTripTimeMs,
                    BitrateMbps: stats.BitrateKbps / 1000.0,
                    ReceiveQueueDepth: stats.ReceiveQueueDepth,
                    DecodeQueueDepth: s.QueueDepth,
                    PipelineLatencyMs: s.PipelineLatencyMs,
                    DecodeMode: s.DecodeMode,
                    HealthLevel: _diagnostics.HealthLevel,
                    ConsoleTargetKbps: stats.ConsoleTargetBitrateKbps);
            }

            // The panel shows the live verdict; the notice over the game goes through the gate.
            _alertRaised = _alertGate.Update(_diagnostics.HealthLevel, now);
        });
        return telemetry.HasSession;
    }

    // ---- diagnostics composition ---------------------------------------------------------------

    private SessionDiagnosticsState ComposeDiagnostics(
        VideoPipelineSnapshot s,
        SessionTelemetry telemetry,
        double decodeFps,
        double presentFps,
        double audioFps)
    {
        SessionStatistics stats = telemetry.Statistics;

        UpdatePills(s);

        // "pending" and "unknown" are different faults: with frames decoded but no size, the screen is black
        // while every counter looks healthy.
        string resolution = (s.DecodedWidth, s.DecodedHeight, s.DecodedFrames) switch
        {
            ( > 0, > 0, _) => $"{s.DecodedWidth}×{s.DecodedHeight}",
            (_, _, > 0) => "resolution unknown",
            _ => "resolution pending",
        };

        // The raw decode counters are shown only while the decoded size is unknown.
        bool geometryUnknown = s.DecodedWidth == 0 || s.DecodedHeight == 0;
        string decoder = string.IsNullOrEmpty(s.Decoder)
            ? "—"
            : geometryUnknown && !string.IsNullOrEmpty(s.DecoderDiagnostic)
                ? $"{s.Decoder}\n{s.DecoderDiagnostic}"
                : s.Decoder;

        // The controller's recommendation is not shown: nothing acts on it.
        const string adaptive = "";
        const bool adaptiveVisible = false;
        string reason = ComposeReason(s);

        // "probed" is a measurement of the real path in both directions; "assumed" is the local interface's
        // MTU minus an allowance.
        string declaredRtt = stats.DeclaredRttMs is double d ? $"{d:F1} ms" : "not measured";
        string link = stats.DeclaredMtu > 0
            ? $"MTU {stats.DeclaredMtu} ({(stats.MtuConfirmed ? "probed" : "assumed")}) · handshake {declaredRtt}"
            : "—";

        // Headroom against the cap.
        double capMbps = Math.Max(0.1, _settings.BitrateKbps / 1000.0);
        double usedFraction = Math.Clamp(stats.BitrateKbps / 1000.0 / capMbps, 0, 1);

        (string health, string healthTip, string healthNotice, StreamHealthLevel level) =
            ComposeHealth(s, telemetry, decodeFps, presentFps);

        return new SessionDiagnosticsState(
            Adapter: _pipeline.AdapterDescription,

            Colour: Dash(s.ColorMatrix),
            VideoFormat: Dash(s.VideoFormat),
            HdrOutput: Dash(s.HdrOutput),
            ToneMapPeak: ToneMapPeak(s),
            HeroResolution: resolution.StartsWith("resolution", StringComparison.Ordinal) ? "—" : resolution,
            HeroFps: $"{presentFps:F0}",
            HeroBitrate: stats.BitrateKbps > 0 ? $"{stats.BitrateKbps / 1000.0:F1}" : "—",
            CapabilityPills: _pills,
            CapabilityPillSignature: _pillSignature,
            Decoder: decoder,

            Requested: $"{_settings.Width}×{_settings.Height} @ {_settings.TargetFps}",
            Adaptive: adaptive,
            AdaptiveVisible: adaptiveVisible,
            Reason: reason,
            ReasonVisible: !string.IsNullOrWhiteSpace(reason),

            Link: link,
            HeadroomUsedFraction: usedFraction,
            // And what the console is aiming for, when it has said: the cap is ours, the target is its choice.
            Headroom: $"{usedFraction * 100:F0}% of {capMbps:F0} Mbps"
                      + (stats.ConsoleTargetBitrateKbps > 0
                          ? $" · console aims for {stats.ConsoleTargetBitrateKbps / 1000.0:F1} Mbps"
                          : string.Empty),
            Power: ComposePower(telemetry.Power),

            // 480 samples at 48 kHz is about 100 frames/s: well below that is audio falling behind, zero is
            // audio stopped.
            Audio: s.AudioFramesDecoded == 0 && s.AudioFramesSkipped == 0
                ? s.AudioFormat
                : $"{s.AudioFormat} · {audioFps:F0}/s"
                  + (s.AudioFramesSkipped > 0 ? $" · {s.AudioFramesSkipped} skipped" : string.Empty),

            // No rtt or loss here: each has its own sparkline.
            Decode: $"{decodeFps:F0} fps · {s.PipelineLatencyMs:F0} ms end to end",
            Queues: $"decode {s.QueueDepth} · receive {stats.ReceiveQueueDepth}",
            Path: DescribeDecodePath(s.DecodeMode),

            Health: health,
            HealthTip: healthTip,

            // The rung-1 line: the same verdict plus the one clause a player can act on.
            HealthNotice: healthNotice,
            HealthLevel: level,
            HeroLoss: $"{stats.PacketLossRatio * 100:F1}%",
            VideoWidth: s.DecodedWidth,
            VideoHeight: s.DecodedHeight,

            FramesSeverity: FramesSeverityFor(presentFps),
            LatencySeverity: LatencySeverityFor(stats.RoundTripTimeMs),
            LossSeverity: LossSeverityFor(stats.PacketLossRatio));
    }

    /// <summary>
    /// Where the frame rate stands against the assessor's shortfall factor. Warning only; this row has no
    /// critical level.
    /// </summary>
    private MetricSeverity FramesSeverityFor(double presentFps)
        => presentFps < _settings.TargetFps * StreamHealthAssessor.FpsShortfallFactor
            ? MetricSeverity.Warning
            : MetricSeverity.Normal;

    /// <summary>
    /// Where latency stands. The thresholds are the assessor's and must not be restated here, so the row and
    /// the verdict agree.
    /// </summary>
    private static MetricSeverity LatencySeverityFor(double rttMs) => rttMs switch
    {
        >= StreamHealthAssessor.RttBadMs => MetricSeverity.Critical,
        >= StreamHealthAssessor.RttWarnMs => MetricSeverity.Warning,
        _ => MetricSeverity.Normal,
    };

    /// <summary>Where loss stands, on the assessor's thresholds.</summary>
    private static MetricSeverity LossSeverityFor(double lossRatio) => lossRatio switch
    {
        >= StreamHealthAssessor.LossBadRatio => MetricSeverity.Critical,
        >= StreamHealthAssessor.LossWarnRatio => MetricSeverity.Warning,
        _ => MetricSeverity.Normal,
    };

    /// <summary>
    /// Which capabilities the picture currently has. The HDR pill comes from the output flag, never from the
    /// decoder description, which says "PQ" even while the picture is tone-mapped to SDR.
    /// </summary>
    private void UpdatePills(VideoPipelineSnapshot s)
    {
        var pills = new List<CapabilityPill>(3);

        if (s.IsHdrOutput)
        {
            pills.Add(new CapabilityPill("HDR", Accent: true));
        }
        else if (s.IsTenBit)
        {
            // 10-bit without HDR still gets a pill.
            pills.Add(new CapabilityPill("10-bit", Accent: false));
        }

        if ((s.Decoder ?? string.Empty).Contains("HEVC", StringComparison.OrdinalIgnoreCase))
        {
            pills.Add(new CapabilityPill("HEVC", Accent: false));
        }

        if (s.DecodeMode == 2)
        {
            pills.Add(new CapabilityPill("Zero-copy", Accent: false));
        }

        string signature = string.Join("|", pills.Select(p => p.Label + (p.Accent ? "*" : string.Empty)));
        if (signature == _pillSignature)
        {
            return; // keep the existing instance; see the field's note
        }

        _pillSignature = signature;
        _pills = pills;
    }

    /// <summary>
    /// Why the picture is not what was asked for: the console choosing a lower rung to fit the bitrate budget, or
    /// the decoder failing to report a frame size at all.
    /// </summary>
    private string ComposeReason(VideoPipelineSnapshot s)
    {
        // Frames but no geometry outranks everything else: the screen is black while every other number looks
        // healthy.
        if (s.DecodedWidth == 0 && s.DecodedFrames > 0)
        {
            return "decoder reported no frame size — see the video row below";
        }

        string why = string.Empty;

        if (s.DecodedHeight > 0 && s.DecodedHeight < _settings.Height)
        {
            string chose = $"console chose {s.DecodedWidth}×{s.DecodedHeight} to fit the "
                           + $"{_settings.BitrateKbps / 1000.0:F0} Mbps cap — raise it for more";
            why = string.IsNullOrWhiteSpace(why) ? chose : $"{why}\n{chose}";
        }

        return why;
    }

    private (string Health, string Tip, string Notice, StreamHealthLevel Level) ComposeHealth(
        VideoPipelineSnapshot s,
        SessionTelemetry telemetry,
        double decodeFps,
        double presentFps)
    {
        if (!telemetry.HasSession)
        {
            // Without a session the assessor's inputs are all zero and its verdict would mislead.
            return (Strings.Session_NotConnectedYet, Strings.Session_WaitingToStart,
                Strings.Session_NotConnectedYet, StreamHealthLevel.Info);
        }

        SessionStatistics stats = telemetry.Statistics;

        StreamHealthVerdict verdict = StreamHealthAssessor.Assess(new StreamHealthSignals(
            DecodeFps: decodeFps,
            PresentFps: presentFps,
            TargetFps: _settings.TargetFps,
            ReceiveQueueDepth: stats.ReceiveQueueDepth,
            DecodeQueueDepth: s.QueueDepth,
            PipelineLatencyMs: s.PipelineLatencyMs,
            DecodeMode: s.DecodeMode,
            PacketLossRatio: stats.PacketLossRatio,
            HasReceivedFrames: telemetry.MillisecondsSinceLastFrame is not null,
            MillisecondsSinceConnect: telemetry.MillisecondsSinceConnect,
            MillisecondsSinceLastFrame: telemetry.MillisecondsSinceLastFrame ?? 0,
            RoundTripTimeMs: stats.RoundTripTimeMs));

        return (verdict.Headline, verdict.Tip, verdict.Notice, verdict.Level);
    }

    /// <summary>Power state as the monitor sees it; empty when there is none.</summary>
    private static string ComposePower(PowerState? power) => power is null
        ? string.Empty
        : (power.Source == PowerSource.Battery ? "battery" : "mains")
          + (power.BatteryPercent is int pct ? $" {pct}%" : string.Empty)
          + (power.EnergySaverActive ? " · energy saver" : string.Empty)
          + (power.BatteryCritical ? " · critical" : string.Empty)
          + (power.ThermalThrottling ? " · throttling" : string.Empty);

    private static string DescribeDecodePath(int decodeMode) => decodeMode switch
    {
        2 => "zero-copy",
        1 => "readback",
        _ => "software",
    };

    private static string Dash(string? value) => string.IsNullOrEmpty(value) ? "—" : value;

    /// <summary>
    /// Whether a retry's reason is the network itself being unreachable: Windows' socket wording for no route to
    /// the host or the network, or a network that is down.
    /// </summary>
    internal static bool IsOffline(string? reason)
        => reason is not null
           && (reason.Contains("unreachable host", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("unreachable network", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("network is unreachable", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("dead network", StringComparison.OrdinalIgnoreCase)
               || reason.Contains("No route to host", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The peak row: what the tone-map's curve starts from, and what this frame measured. Empty when there is
    /// no tone-map peak.
    /// </summary>
    internal static string ToneMapPeak(VideoPipelineSnapshot s) => s.ToneMapPeakNits > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{s.ToneMapPeakNits:F0} nits · this frame {s.FramePeakNits:F0}")
        : string.Empty;

    protected override SessionViewState Compose() => new(
        StatusVisible: _statusVisible,
        StatusHeadline: _statusHeadline,
        StatusDetail: _statusDetail,
        StatusTechnical: _statusTechnical,
        StatusBusy: _statusBusy,
        StatusActionsVisible: _statusTerminal,
        StatusLeadsBack: _statusTerminal && _statusEndedByConsole,
        StatusSignInVisible: _statusTerminal && _statusOffersSignIn,
        StatusSignInLabel: Strings.Session_OpenSettings,
        StatusRetryLabel: !_statusEndedByConsole || (_endedConsoleAnswered && _endedConsoleAwake is null)
            ? Strings.Session_TryAgain
            : _endedConsoleAwake is false ? Strings.Console_WakeAndPlay : Strings.Session_ConnectAgain,
        StatusOverPicture: _statusVisible && _hasShownPicture,
        ConnectEscapeLabel: _reconnecting ? Strings.Session_StopTrying : Strings.Session_BackToConsoles,
        ConnectEscapeVisible: _connectEscapeVisible,
        IsStreamLive: _isStreamLive,

        // Suppressed while the status overlay is up and once the HUD is open: each already says the same thing.
        AlertVisible: _alertRaised && !_statusVisible && _rung == DiagnosticsRung.Hidden,

        AlertHint: HintFor(_inputMode),
        Rung: _rung,
        Phase: _phase,

        // All of them, one per line.
        ConnectedControllers: _controllers.Count switch
        {
            0 => Strings.Session_NoControllers,
            1 => _controllers.Values.First(),
            _ => string.Join("\n", _controllers.Values.Order()),
        },

        Diagnostics: _diagnostics);
}
