using Ripcord.Client;
using Ripcord.Core.Sessions;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Sessions;
using Ripcord.Presentation.Threading;
using Ripcord.Presentation.Resources;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>The streaming surface's wording and arithmetic.</summary>
public class SessionViewModelTests
{
    private static readonly RipcordSettings Defaults = new()
    {
        Width = 1920,
        Height = 1080,
        TargetFps = 60,
        BitrateKbps = 30_000,
        AdaptiveQuality = true,
        ReportConnectionQuality = true,
    };

    /// <summary>A pipeline stub whose clock the test drives, so sampling intervals are exact.</summary>
    private sealed class FakePipeline : IVideoPipelineStats
    {
        public bool IsReady { get; set; } = true;

        public string AdapterDescription { get; set; } = "Test GPU";

        public VideoPipelineSnapshot Snapshot { get; set; }

        public VideoPipelineSnapshot Read() => Snapshot;
    }

    private sealed class TestClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => Now += by;
    }

    private static (SessionViewModel Vm, FakePipeline Pipeline, TestClock Clock) Build(
        RipcordSettings? settings = null)
    {
        var pipeline = new FakePipeline();
        var clock = new TestClock();
        var vm = new SessionViewModel(
            pipeline, settings ?? Defaults, new ImmediateUiDispatcher(), () => clock.Now);

        return (vm, pipeline, clock);
    }

    private static SessionTelemetry Live(
        int bitrateKbps = 20_000,
        double lossRatio = 0,
        double rttMs = 10,
        BitrateDecision? recommended = null,
        string reason = "") =>
        new(
            HasSession: true,
            Statistics: new SessionStatistics(rttMs, bitrateKbps, 60, lossRatio, 5),
            RecommendedQuality: recommended,
            QualityReason: reason,
            MillisecondsSinceConnect: 5_000,
            MillisecondsSinceLastFrame: 16);

    // ---- status overlay ------------------------------------------------------------------------

    [Fact]
    public void ShowStatus_NonTerminal_StaysBusyAndOffersNothing()
    {
        (SessionViewModel vm, _, _) = Build();

        vm.ShowStatus("Connecting…", "Reaching the console.", terminal: false);

        Assert.True(vm.State.StatusVisible);
        Assert.True(vm.State.StatusBusy);
        Assert.False(vm.State.StatusActionsVisible);
    }

    [Fact]
    public void ShowStatus_Terminal_StopsBusyAndOffersActions()
    {
        // Terminal means the session will not leave this state by itself: no spinner, and something to press.
        (SessionViewModel vm, _, _) = Build();

        vm.ShowStatus("Video setup failed", "No device.", terminal: true);

        Assert.False(vm.State.StatusBusy);
        Assert.True(vm.State.StatusActionsVisible);
    }

    [Fact]
    public void ApplyLifecycle_Streaming_HidesTheOverlayAndMarksTheStreamLive()
    {
        (SessionViewModel vm, _, _) = Build();
        vm.ShowStatus("Connecting…", string.Empty, terminal: false);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        Assert.False(vm.State.StatusVisible);
        Assert.True(vm.State.IsStreamLive);
    }

    [Fact]
    public void ApplyLifecycle_EndedByTheConsole_SaysSoPlainly_AndLeadsBack()
    {
        // A power-menu rest: no console reason as the sentence, and no leading retry that would wake the console.
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Ended, "The console ended the session: Server shutting down"));

        Assert.True(vm.State.StatusActionsVisible);
        Assert.True(vm.State.StatusLeadsBack);
        Assert.DoesNotContain("Server shutting down", vm.State.StatusDetail);
        Assert.Contains("Server shutting down", vm.State.StatusTechnical);
    }

    [Fact]
    public void EndedByTheConsole_OffersWhatWillWork_AsTheConsoleAnswers()
    {
        // The offer follows the console's answer: awake, connect again; resting, wake and play; silent, try again.
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Ended, "The console ended the session: Server shutting down"));

        Assert.Equal(Strings.Session_ConsoleEndedChecking, vm.State.StatusDetail);
        Assert.Equal(Strings.Session_ConnectAgain, vm.State.StatusRetryLabel);

        vm.ReportConsoleAfterEnd(true);
        Assert.Equal(Strings.Session_ConsoleEndedAwake, vm.State.StatusDetail);
        Assert.Equal(Strings.Session_ConnectAgain, vm.State.StatusRetryLabel);

        vm.ReportConsoleAfterEnd(false);
        Assert.Equal(Strings.Session_ConsoleEndedResting, vm.State.StatusDetail);
        Assert.Equal(Strings.Console_WakeAndPlay, vm.State.StatusRetryLabel);

        vm.ReportConsoleAfterEnd(null);
        Assert.Equal(Strings.Session_ConsoleEndedSilent, vm.State.StatusDetail);
        Assert.Equal(Strings.Session_TryAgain, vm.State.StatusRetryLabel);
        Assert.True(vm.State.StatusLeadsBack);
    }

    [Fact]
    public void EndedByAConsoleThatCantBeAsked_SaysSo_AndOffersConnectAgain()
    {
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Ended, "ended"));

        vm.ReportConsoleEndedUnasked();

        Assert.Equal(Strings.Session_ConsoleEndedUnasked, vm.State.StatusDetail);
        Assert.Equal(Strings.Session_ConnectAgain, vm.State.StatusRetryLabel);

        // And, like an answer, it changes nothing once that screen has gone.
        vm.ShowStatus("Connecting…", "Starting a new session…", terminal: false);
        vm.ReportConsoleEndedUnasked();
        Assert.Equal("Starting a new session…", vm.State.StatusDetail);
    }

    [Fact]
    public void AFailureThatSaysToSignInAgain_OffersSettings_UntilTheNextStatus()
    {
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Failed, "Couldn't start a session: Not signed in."));

        Assert.Equal(Strings.Failure_ConnectSignIn, vm.State.StatusDetail);
        Assert.True(vm.State.StatusSignInVisible);

        vm.ShowStatus("Connecting…", "Starting a new session…", terminal: false);
        Assert.False(vm.State.StatusSignInVisible);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Failed, "Control setup timed out after 20s at: /sess/init."));
        Assert.False(vm.State.StatusSignInVisible);
    }

    [Fact]
    public void AnAnswerAfterTheEndedScreenHasGone_ChangesNothing()
    {
        // The check outlives the screen. Its late answer must not rewrite a new connect's status.
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Ended, "ended"));
        vm.ShowStatus("Connecting…", "Starting a new session…", terminal: false);

        vm.ReportConsoleAfterEnd(true);

        Assert.Equal("Starting a new session…", vm.State.StatusDetail);
        Assert.Equal(Strings.Session_TryAgain, vm.State.StatusRetryLabel);
    }

    [Fact]
    public void ApplyLifecycle_ReconnectingWithTheNetworkGone_SaysSo_AndKeepsTheSocketWordsSmall()
    {
        (SessionViewModel vm, _, _) = Build();
        const string raw = "opening the control connection: A socket operation was attempted to an unreachable host.";

        vm.ApplyLifecycle(new SessionStatus(
            SessionLifecycle.Reconnecting, "Connection failed. Retrying in 2s…", 1, TimeSpan.FromSeconds(2), raw));

        Assert.DoesNotContain("socket", vm.State.StatusDetail);
        Assert.Contains("network", vm.State.StatusDetail);
        Assert.Equal(raw, vm.State.StatusTechnical);
    }

    [Fact]
    public void ApplyLifecycle_ReconnectingForAnotherReason_LeadsWithTheControllersSentence()
    {
        (SessionViewModel vm, _, _) = Build();

        vm.ApplyLifecycle(new SessionStatus(
            SessionLifecycle.Reconnecting, "Attempt 2 of 6.", 2, null, "Control setup timed out after 20s."));

        Assert.Equal("Attempt 2 of 6.", vm.State.StatusDetail);
        Assert.Equal("Control setup timed out after 20s.", vm.State.StatusTechnical);
    }

    [Fact]
    public void StatusOverPicture_OnlyOnceAStreamHasShownOne()
    {
        // The first connect is over black and needs no plate. A reconnect is over the game's last frame and does.
        (SessionViewModel vm, _, _) = Build();

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Connecting, "Connecting"));
        Assert.False(vm.State.StatusOverPicture);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Assert.False(vm.State.StatusOverPicture);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Reconnecting, "Reconnecting"));
        Assert.True(vm.State.StatusOverPicture);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Assert.False(vm.State.StatusOverPicture);
    }

    [Fact]
    public void ApplyLifecycle_AFailure_StillLeadsWithTryingAgain()
    {
        (SessionViewModel vm, _, _) = Build();

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Failed, "Control setup timed out after 20s at: /sess/init."));

        Assert.True(vm.State.StatusActionsVisible);
        Assert.False(vm.State.StatusLeadsBack);
    }

    [Fact]
    public void ApplyLifecycle_Connecting_KeepsTheConnectNotice()
    {
        // The flow's last stage carries the note, and the session's own first status must not replace it unseen.
        (SessionViewModel vm, _, _) = Build();
        vm.SetConnectNotice("This stream uses H.264.");

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Connecting, "Opening the session."));

        Assert.Equal("Opening the session. This stream uses H.264.", vm.State.StatusDetail);
    }

    [Fact]
    public void ApplyLifecycle_Degraded_ReportsQuietlyAndKeepsTheStreamLive()
    {
        // Most stalls recover in under a second, so no overlay and no drop out of immersive mode.
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Degraded, "Frames stopped"));

        Assert.True(vm.State.IsStreamLive);
        Assert.Equal("Reconnecting the video…", vm.State.StatusHeadline);
        Assert.True(vm.State.StatusBusy);
    }

    [Fact]
    public void ApplyLifecycle_Failed_IsTerminalAndEndsTheStream()
    {
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Failed, "Console refused the session"));

        Assert.False(vm.State.IsStreamLive);
        Assert.True(vm.State.StatusActionsVisible);
        // Plain words lead; the controller's raw reason is kept beneath them for a bug report (FailureCopy).
        Assert.Contains("couldn't connect", vm.State.StatusDetail, StringComparison.Ordinal);
        Assert.Equal("Console refused the session", vm.State.StatusTechnical);
    }

    // ---- sampling ------------------------------------------------------------------------------

    [Fact]
    public void Sample_WithNoPipeline_IsSkipped()
    {
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.IsReady = false;

        Assert.False(vm.Sample(Live()));
    }

    [Fact]
    public void Sample_TwiceInQuickSuccession_SkipsTheSecond()
    {
        // A delayed timer fires again almost at once, and a burst over that gap reads as an impossible rate.
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();

        pipeline.Snapshot = new VideoPipelineSnapshot(0, 0, 0, 0, 2);
        vm.Sample(Live());

        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.Snapshot = new VideoPipelineSnapshot(30, 30, 0, 0, 2);
        Assert.True(vm.Sample(Live()));
        Assert.Equal("60", vm.State.Diagnostics.HeroFps);

        // 37 ms later, 60 more frames. Taken at face value that is 1621 fps.
        clock.Advance(TimeSpan.FromMilliseconds(37));
        pipeline.Snapshot = new VideoPipelineSnapshot(90, 90, 0, 0, 2);

        Assert.False(vm.Sample(Live()));
        Assert.Equal("60", vm.State.Diagnostics.HeroFps);
    }

    [Fact]
    public void Sample_AfterASkippedInterval_MeasuresFromTheLastGoodSample()
    {
        // Skipped, not clamped: the frames are still counted, over an honest window.
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();

        pipeline.Snapshot = new VideoPipelineSnapshot(0, 0, 0, 0, 2);
        vm.Sample(Live());

        clock.Advance(TimeSpan.FromMilliseconds(37));
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 0, 2);
        vm.Sample(Live());

        // One full second after the last good sample, 60 frames total: 60 fps, not 1621 and not 62.
        clock.Advance(TimeSpan.FromMilliseconds(963));
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 0, 2);
        vm.Sample(Live());

        Assert.Equal("60", vm.State.Diagnostics.HeroFps);
    }

    // ---- resolution wording --------------------------------------------------------------------

    [Fact]
    public void Resolution_BeforeAnyFrame_IsPending()
    {
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(0, 0, 0, 0, 2);

        vm.Sample(Live());

        Assert.Equal("—", vm.State.Diagnostics.HeroResolution);
    }

    [Fact]
    public void Decoder_ReportingFramesButNoGeometry_SaysSoRatherThanWaiting()
    {
        // Frames decoding with no reported size is a black screen, not a wait, and must say so.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(
            DecodedFrames: 120, PresentedFrames: 120, QueueDepth: 0, PipelineLatencyMs: 8, DecodeMode: 2,
            DecodedWidth: 0, DecodedHeight: 0);

        vm.Sample(Live());

        Assert.True(vm.State.Diagnostics.ReasonVisible);
        Assert.Contains("decoder reported no frame size", vm.State.Diagnostics.Reason);
    }

    [Fact]
    public void Reason_WhenTheConsoleChoseASmallerPicture_SaysWhyAndWhatToDo()
    {
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(
            DecodedFrames: 120, PresentedFrames: 120, QueueDepth: 0, PipelineLatencyMs: 8, DecodeMode: 2,
            DecodedWidth: 1280, DecodedHeight: 720);

        vm.Sample(Live());

        Assert.Contains("console chose 1280×720", vm.State.Diagnostics.Reason);
        Assert.Contains("raise it for more", vm.State.Diagnostics.Reason);
    }

    // ---- capability pills ----------------------------------------------------------------------

    [Fact]
    public void Pills_HdrOutput_IsTheOnlyThingThatLightsTheHdrPill()
    {
        // A PQ stream does not light the pill. Only HDR output does.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(
            DecodedFrames: 60, PresentedFrames: 60, QueueDepth: 0, PipelineLatencyMs: 8, DecodeMode: 2,
            Decoder: "HEVC (PQ transfer)", IsHdrOutput: false, IsTenBit: true);

        vm.Sample(Live());

        Assert.DoesNotContain(vm.State.Diagnostics.CapabilityPills, p => p.Label == "HDR");
        Assert.Contains(vm.State.Diagnostics.CapabilityPills, p => p.Label == "10-bit");
    }

    // ---- the tone-map's peak row -----------------------------------------------------------------

    [Fact]
    public void ToneMapPeak_ShowsTheCurveAndTheFrame_WhileRipcordToneMaps()
    {
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(
            DecodedFrames: 60, PresentedFrames: 60, QueueDepth: 0, PipelineLatencyMs: 8, DecodeMode: 2,
            ToneMapPeakNits: 326.6, FramePeakNits: 1012.4);

        vm.Sample(Live());

        Assert.Equal("327 nits · this frame 1012", vm.State.Diagnostics.ToneMapPeak);
    }

    [Fact]
    public void ToneMapPeak_IsEmpty_WhenRipcordIsNotToneMapping()
    {
        // Empty hides the row: HDR10 to an HDR display, SDR, or the driver's tone-map have no peak of ours to show.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(
            DecodedFrames: 60, PresentedFrames: 60, QueueDepth: 0, PipelineLatencyMs: 8, DecodeMode: 2,
            IsHdrOutput: true);

        vm.Sample(Live());

        Assert.Equal(string.Empty, vm.State.Diagnostics.ToneMapPeak);
    }

    [Fact]
    public void Pills_AreTheSameInstanceWhileTheSetIsUnchanged()
    {
        // A fresh list every tick would fail record equality and report a state change every tick.
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        var snapshot = new VideoPipelineSnapshot(
            DecodedFrames: 60, PresentedFrames: 60, QueueDepth: 0, PipelineLatencyMs: 8, DecodeMode: 2,
            Decoder: "HEVC", IsHdrOutput: true);

        pipeline.Snapshot = snapshot;
        vm.Sample(Live());
        IReadOnlyList<CapabilityPill> first = vm.State.Diagnostics.CapabilityPills;

        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.Snapshot = snapshot with { DecodedFrames = 90, PresentedFrames = 90 };
        vm.Sample(Live());

        Assert.Same(first, vm.State.Diagnostics.CapabilityPills);
    }

    // ---- adaptive quality ----------------------------------------------------------------------

    [Fact]
    public void Adaptive_WhenTheTargetMatchesTheRequest_SaysNothing()
    {
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 8, 2, DecodedWidth: 1920, DecodedHeight: 1080);

        vm.Sample(Live(recommended: new BitrateDecision(30_000, 1920, 1080, 60)));

        Assert.False(vm.State.Diagnostics.AdaptiveVisible);
    }

    [Fact]
    public void TheConsolesTarget_ShowsBesideTheCap_OnceItHasSaid()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 8, 2, DecodedWidth: 1920, DecodedHeight: 1080);

        vm.Sample(Live());
        Assert.DoesNotContain("console aims", vm.State.Diagnostics.Headroom);

        clock.Advance(TimeSpan.FromSeconds(1));
        vm.Sample(Live() with { Statistics = Live().Statistics with { ConsoleTargetBitrateKbps = 14_563 } });
        Assert.EndsWith("console aims for 14.6 Mbps", vm.State.Diagnostics.Headroom);
    }

    [Fact]
    public void Adaptive_IsNotShown_EvenWhenTheControllerWantsLess()
    {
        // Hidden: nothing acts on the recommendation, so neither it nor its reason is shown.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 8, 2, DecodedWidth: 1920, DecodedHeight: 1080);

        vm.Sample(Live(recommended: new BitrateDecision(2_000, 960, 540, 30), reason: "stepped down after 7.7% loss"));

        Assert.False(vm.State.Diagnostics.AdaptiveVisible);
        Assert.DoesNotContain("stepped down", vm.State.Diagnostics.Reason);
    }

    // ---- headroom and health -------------------------------------------------------------------

    [Fact]
    public void Headroom_IsClampedToTheCap()
    {
        // A stream briefly exceeding its own cap must not draw a bar wider than the row.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 8, 2, DecodedWidth: 1920, DecodedHeight: 1080);

        vm.Sample(Live(bitrateKbps: 45_000));

        Assert.Equal(1.0, vm.State.Diagnostics.HeadroomUsedFraction);
    }

    [Fact]
    public void Health_WithNoSession_DoesNotJudgeAStreamThatHasNotStarted()
    {
        // The assessor's inputs are all zero without a session.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(0, 0, 0, 0, 0);

        vm.Sample(SessionTelemetry.None);

        Assert.Equal("Not connected yet", vm.State.Diagnostics.Health);
    }

    [Fact]
    public void TraceSample_CarriesTheVerdictForItsOwnNumbers_NotThePreviousTicks()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();

        pipeline.Snapshot = new VideoPipelineSnapshot(0, 0, 0, 0, 2);
        vm.Sample(Live());

        // A calm second: no loss.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.Snapshot = new VideoPipelineSnapshot(30, 30, 0, 0, 2);
        vm.Sample(Live(lossRatio: 0));
        Assert.Equal(StreamHealthLevel.Healthy, vm.LastSample!.HealthLevel);

        // Then loss well past the critical threshold in the next sample. The row that records it must judge it.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 0, 2);
        vm.Sample(Live(lossRatio: 0.25));

        Assert.Equal(25.0, vm.LastSample!.LossPercent, 3);
        Assert.Equal(StreamHealthLevel.Critical, vm.LastSample.HealthLevel);
    }

    [Fact]
    public void Histories_AreNotRecordedWithoutASession()
    {
        // Otherwise the 30-second peaks open every session with zeroes.
        (SessionViewModel vm, FakePipeline pipeline, _) = Build();
        pipeline.Snapshot = new VideoPipelineSnapshot(0, 0, 0, 0, 0);

        vm.Sample(SessionTelemetry.None);

        Assert.Equal(0, vm.FpsHistory.Count);
    }

    // ---- attached controllers ------------------------------------------------------------------

    [Fact]
    public void Controllers_WithNoneAttached_SaysSo()
    {
        (SessionViewModel vm, _, _) = Build();

        Assert.Equal("none attached", vm.State.ConnectedControllers);
    }

    [Fact]
    public void Controllers_ReportEngineTransportAndId()
    {
        // All three, because the connection event carries all three.
        (SessionViewModel vm, _, _) = Build();

        vm.ApplyControllerConnection("pad-1", connected: true, ControllerLink.Bluetooth, "GameInput");

        Assert.Equal("pad-1 · Bluetooth · GameInput", vm.State.ConnectedControllers);
    }

    [Fact]
    public void Controllers_AreTrackedAsASet()
    {
        // Every engine runs at once and several pads can be attached.
        (SessionViewModel vm, _, _) = Build();

        vm.ApplyControllerConnection("pad-1", connected: true, ControllerLink.Usb, "GameInput");
        vm.ApplyControllerConnection("pad-2", connected: true, ControllerLink.Bluetooth, "DualSense");

        Assert.Equal(2, vm.State.ConnectedControllers.Split('\n').Length);

        vm.ApplyControllerConnection("pad-1", connected: false, ControllerLink.Usb, "GameInput");

        Assert.Equal("pad-2 · Bluetooth · DualSense", vm.State.ConnectedControllers);
    }

    // ---- rung 1: the notice over a running game ------------------------------------------------

    /// <summary>
    /// Runs a live stream for <paramref name="seconds"/>, sampling every half second at a healthy 60 fps, so the
    /// verdict is about the loss and not about a missing picture.
    /// </summary>
    private static void Stream(
        SessionViewModel vm, FakePipeline pipeline, TestClock clock, double seconds, double lossRatio)
    {
        long frames = pipeline.Snapshot.PresentedFrames;

        for (double elapsed = 0; elapsed < seconds; elapsed += 0.5)
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            frames += 30;
            pipeline.Snapshot = new VideoPipelineSnapshot(frames, frames, 0, 0, 2, 1920, 1080);
            vm.Sample(Live(lossRatio: lossRatio));
        }
    }

    [Fact]
    public void AHealthyStreamStaysSilentHoweverLongItRuns()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        Stream(vm, pipeline, clock, seconds: 60, lossRatio: 0);

        Assert.Equal(StreamHealthLevel.Healthy, vm.State.Diagnostics.HealthLevel);
        Assert.False(vm.State.AlertVisible);
    }

    [Fact]
    public void ABriefWobbleNeverReachesTheScreen()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Stream(vm, pipeline, clock, seconds: 10, lossRatio: 0);

        // Two seconds of loss: a blip.
        Stream(vm, pipeline, clock, seconds: 2, lossRatio: 0.05);

        Assert.Equal(StreamHealthLevel.Warning, vm.State.Diagnostics.HealthLevel);
        Assert.False(vm.State.AlertVisible);
    }

    [Fact]
    public void SustainedTroubleRaisesTheNotice()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        Stream(vm, pipeline, clock, seconds: 8, lossRatio: 0.05);

        Assert.True(vm.State.AlertVisible);

        // It says what the panel says.
        Assert.Equal(StreamHealthLevel.Warning, vm.State.Diagnostics.HealthLevel);
        Assert.False(string.IsNullOrWhiteSpace(vm.State.Diagnostics.Health));
    }

    [Fact]
    public void TheNoticeIsSuppressedWhileTheStatusOverlayIsUp()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Stream(vm, pipeline, clock, seconds: 8, lossRatio: 0.05);
        Assert.True(vm.State.AlertVisible);

        // The overlay is the stronger statement about the same situation.
        vm.ShowStatus("Reconnecting…", "Lost the console", terminal: false);

        Assert.True(vm.State.StatusVisible);
        Assert.False(vm.State.AlertVisible);
    }

    [Fact]
    public void AReconnectStartsWithNothingSustained()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Stream(vm, pipeline, clock, seconds: 8, lossRatio: 0.05);
        Assert.True(vm.State.AlertVisible);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Reconnecting, "Reconnecting"));
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Assert.False(vm.State.AlertVisible);

        // Reset, not merely hidden: fresh trouble has to earn the notice again from zero.
        Stream(vm, pipeline, clock, seconds: 2, lossRatio: 0.05);
        Assert.False(vm.State.AlertVisible);
    }

    // ---- instrument severities: a coloured stroke has to mean something ------------------------

    [Fact]
    public void AHealthyStreamPlotsEveryLineNeutral()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Stream(vm, pipeline, clock, seconds: 4, lossRatio: 0);

        Assert.Equal(MetricSeverity.Normal, vm.State.Diagnostics.LossSeverity);
        Assert.Equal(MetricSeverity.Normal, vm.State.Diagnostics.LatencySeverity);
        Assert.Equal(MetricSeverity.Normal, vm.State.Diagnostics.FramesSeverity);
    }

    [Theory]
    [InlineData(0.0, MetricSeverity.Normal)]
    [InlineData(0.019, MetricSeverity.Normal)]
    [InlineData(0.02, MetricSeverity.Warning)]
    [InlineData(0.05, MetricSeverity.Warning)]
    [InlineData(0.10, MetricSeverity.Critical)]
    [InlineData(0.40, MetricSeverity.Critical)]
    public void LossWearsTheAssessorsOwnThresholds(double lossRatio, MetricSeverity expected)
    {
        // The assessor's own constants, so the row and the verdict cannot disagree.
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Stream(vm, pipeline, clock, seconds: 2, lossRatio: lossRatio);

        Assert.Equal(expected, vm.State.Diagnostics.LossSeverity);
    }

    [Theory]
    [InlineData(10, MetricSeverity.Normal)]
    [InlineData(59, MetricSeverity.Normal)]
    [InlineData(60, MetricSeverity.Warning)]
    [InlineData(119, MetricSeverity.Warning)]
    [InlineData(120, MetricSeverity.Critical)]
    public void LatencyWearsTheAssessorsOwnThresholds(double rttMs, MetricSeverity expected)
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.Snapshot = new VideoPipelineSnapshot(30, 30, 0, 0, 2, 1920, 1080);
        vm.Sample(Live(rttMs: rttMs));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        pipeline.Snapshot = new VideoPipelineSnapshot(60, 60, 0, 0, 2, 1920, 1080);
        vm.Sample(Live(rttMs: rttMs));

        Assert.Equal(expected, vm.State.Diagnostics.LatencySeverity);
    }

    [Fact]
    public void FramesGoWarningBelowTheShortfallFactor()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));

        // 20 frames per half second is 40 fps against a 60 fps target - below 0.75x, so a shortfall.
        long frames = 0;
        for (int i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(500));
            frames += 20;
            pipeline.Snapshot = new VideoPipelineSnapshot(frames, frames, 0, 0, 2, 1920, 1080);
            vm.Sample(Live());
        }

        Assert.Equal(MetricSeverity.Warning, vm.State.Diagnostics.FramesSeverity);
    }

    [Fact]
    public void ThePlotsDeclareWhereTheirThresholdIsDrawn()
    {
        (SessionViewModel vm, _, _) = Build();

        // Loss and latency are scaled so full scale is the warn threshold.
        Assert.Equal(1, SessionViewModel.LossPlot.WarnFraction);
        Assert.Equal(1, SessionViewModel.LatencyPlot.WarnFraction);

        // Frames is scaled with headroom, so its shortfall rule sits partway down.
        Assert.NotNull(vm.FramesPlot.WarnFraction);
        Assert.InRange(vm.FramesPlot.WarnFraction!.Value, 0.6, 0.65);

        // Bitrate has no threshold to draw.
        Assert.Null(vm.BitratePlot.WarnFraction);
    }

    [Fact]
    public void ScalesAreFixedRatherThanDerivedFromTheSamples()
    {
        // The scale must not move when the data does.
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        double before = vm.FramesPlot.FullScale;

        Stream(vm, pipeline, clock, seconds: 6, lossRatio: 0.3);

        Assert.Equal(before, vm.FramesPlot.FullScale);
        Assert.Equal(SessionViewModel.LossPlot.FullScale, SessionViewModel.LossPlot.FullScale);
    }

    // ---- the rungs: one key, one meaning --------------------------------------------------------

    [Fact]
    public void TheKeyNeverRevealsMoreThanItHid()
    {
        // A toggle, not a cycle: a second press never covers more of the game.
        (SessionViewModel vm, _, _) = Build(Defaults with { ShowDiagnosticsOverlay = false });

        vm.ToggleDiagnostics();
        Assert.Equal(DiagnosticsRung.Summary, vm.State.Rung);

        vm.ToggleDiagnostics();
        Assert.Equal(DiagnosticsRung.Hidden, vm.State.Rung);
    }

    [Fact]
    public void SomeoneWhoLivesAtRungThreeGetsRungThreeBack()
    {
        (SessionViewModel vm, _, _) = Build(Defaults with { ShowDiagnosticsOverlay = false });

        vm.ToggleDiagnostics();
        vm.ShowDiagnosticsDetail();
        Assert.Equal(DiagnosticsRung.Full, vm.State.Rung);

        vm.ToggleDiagnostics();
        Assert.Equal(DiagnosticsRung.Hidden, vm.State.Rung);

        vm.ToggleDiagnostics();
        Assert.Equal(DiagnosticsRung.Full, vm.State.Rung);
    }

    [Fact]
    public void GoingDeeperAndComingBackIsASeparateControl()
    {
        (SessionViewModel vm, _, _) = Build(Defaults with { ShowDiagnosticsOverlay = false });

        vm.ToggleDiagnostics();
        vm.ShowDiagnosticsDetail();
        Assert.Equal(DiagnosticsRung.Full, vm.State.Rung);

        vm.HideDiagnosticsDetail();
        Assert.Equal(DiagnosticsRung.Summary, vm.State.Rung);

        // And it is not a way out of the HUD: Details goes between rungs, the key leaves.
        vm.HideDiagnosticsDetail();
        Assert.Equal(DiagnosticsRung.Summary, vm.State.Rung);
    }

    [Fact]
    public void TheSettingDecidesWhetherTheHudIsUpWhenAStreamStarts()
    {
        (SessionViewModel on, _, _) = Build(Defaults with { ShowDiagnosticsOverlay = true });
        Assert.Equal(DiagnosticsRung.Summary, on.State.Rung);

        (SessionViewModel off, _, _) = Build(Defaults with { ShowDiagnosticsOverlay = false });
        Assert.Equal(DiagnosticsRung.Hidden, off.State.Rung);
    }

    [Fact]
    public void ChangingTheSettingMidSessionDoesNotOpenThePanelOverTheGame()
    {
        // The setting is how much is up when a stream starts.
        (SessionViewModel vm, _, _) = Build(Defaults with { ShowDiagnosticsOverlay = false });
        Assert.Equal(DiagnosticsRung.Hidden, vm.State.Rung);

        vm.UseSettings(Defaults with { ShowDiagnosticsOverlay = true });

        Assert.Equal(DiagnosticsRung.Hidden, vm.State.Rung);
    }

    [Fact]
    public void LossIsStatedAtRungTwoRatherThanOnlyPlotted()
    {
        (SessionViewModel vm, FakePipeline pipeline, TestClock clock) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Streaming, "Streaming"));
        Stream(vm, pipeline, clock, seconds: 2, lossRatio: 0.034);

        Assert.Equal("3.4%", vm.State.Diagnostics.HeroLoss);
    }

    // ---- the connect trail's phase --------------------------------------------------------------

    [Fact]
    public void AConnectStageCarriesItsPhaseToTheTrail()
    {
        // The stage goes through ConnectGate, so it reaches the screen only after outliving the dwell.
        (SessionViewModel vm, _, TestClock clock) = Build();

        vm.ShowConnectStage(new ConnectStage("Waking", "standby", Terminal: false, ConnectPhase.Waking));

        clock.Advance(ConnectGate.Dwell);
        vm.TickConnect();

        Assert.Equal(ConnectPhase.Waking, vm.State.Phase);
        Assert.Equal("Waking", vm.State.StatusHeadline);
    }

    [Fact]
    public void AConnectStageOvertakenBeforeItCouldBeReadNeverReachesTheScreen()
    {
        // Three stages inside a second: only the last is shown.
        (SessionViewModel vm, _, TestClock clock) = Build();

        vm.ShowConnectStage(new ConnectStage("Preparing", "video", Terminal: false, ConnectPhase.Preparing));
        clock.Advance(TimeSpan.FromMilliseconds(80));
        vm.ShowConnectStage(new ConnectStage("Connecting", "handshake", Terminal: false, ConnectPhase.Connecting));

        clock.Advance(ConnectGate.Dwell);
        vm.TickConnect();

        Assert.Equal("Connecting", vm.State.StatusHeadline);
    }

    [Fact]
    public void AConnectOffersNoEscapeUntilItHasRunLongEnoughToFeelStuck()
    {
        (SessionViewModel vm, _, TestClock clock) = Build();

        vm.ResetConnect();
        vm.ShowConnectStage(new ConnectStage("Waking", "standby", Terminal: false, ConnectPhase.Waking));
        clock.Advance(ConnectGate.Dwell);
        vm.TickConnect();

        Assert.False(vm.State.ConnectEscapeVisible);

        clock.Advance(SessionViewModel.ConnectEscapeAfter);
        vm.TickConnect();

        Assert.True(vm.State.ConnectEscapeVisible);
    }

    [Fact]
    public void TheControllersFailureIsNotPaintedOverByTheLastConnectStage()
    {
        // The flow's last stage stays in the gate after the controller takes over. The tick must not hand it back.
        (SessionViewModel vm, _, TestClock clock) = Build();

        vm.ResetConnect();
        vm.ShowConnectStage(new ConnectStage("Connecting", "on your network", Terminal: false, ConnectPhase.Connecting));
        clock.Advance(ConnectGate.Dwell);
        vm.TickConnect();

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Connecting, "Connecting to your console…"));
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Failed, "Sign-in cancelled: no login passcode entered."));
        clock.Advance(TimeSpan.FromSeconds(1));
        vm.TickConnect();

        Assert.NotEqual("Connecting", vm.State.StatusHeadline);
        Assert.Equal("Sign-in cancelled: no login passcode entered.", vm.State.StatusDetail);
        Assert.True(vm.State.StatusActionsVisible);
        Assert.Null(vm.State.Phase);
    }

    [Fact]
    public void AFailedConnectOffersItsOwnActionsRatherThanTheEscape()
    {
        // A terminal stage brings retry and leave with it.
        (SessionViewModel vm, _, TestClock clock) = Build();

        vm.ResetConnect();
        vm.ShowConnectStage(new ConnectStage("No reply", "gone", Terminal: true, ConnectPhase.Connecting));
        clock.Advance(SessionViewModel.ConnectEscapeAfter);
        vm.TickConnect();

        Assert.False(vm.State.ConnectEscapeVisible);
        Assert.True(vm.State.StatusActionsVisible);
    }

    [Fact]
    public void ATerminalStageNeverWaits()
    {
        // A failure carries the reason and the retry actions, and is not delayed by the dwell.
        (SessionViewModel vm, _, _) = Build();

        vm.ShowConnectStage(new ConnectStage("Could not reach it", "no reply", Terminal: true, ConnectPhase.Connecting));

        Assert.Equal("Could not reach it", vm.State.StatusHeadline);
    }

    [Fact]
    public void AReconnect_IsTheHandshakeAgain_NotWhereverTheTrailLastStopped()
    {
        // A reconnect keeps the trail at the handshake's dash, not at its old position.
        (SessionViewModel vm, _, TestClock clock) = Build();
        vm.ShowConnectStage(new ConnectStage("Waking", "standby", Terminal: false, ConnectPhase.Waking));
        clock.Advance(ConnectGate.Dwell);
        vm.TickConnect();
        Assert.Equal(ConnectPhase.Waking, vm.State.Phase);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Reconnecting, "Lost the console"));

        Assert.Equal(ConnectPhase.Connecting, vm.State.Phase);
        Assert.Equal("Stop trying", vm.State.ConnectEscapeLabel);
    }

    [Fact]
    public void AStall_IsNotTheConnectSequence_AndClearsThePhase()
    {
        // A picture that stalls is not a step of connecting, so it gets the plain busy bar, not the trail.
        (SessionViewModel vm, _, _) = Build();
        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Connecting, "Connecting"));
        Assert.Equal("Back to consoles", vm.State.ConnectEscapeLabel);

        vm.ApplyLifecycle(new SessionStatus(SessionLifecycle.Degraded, "No video"));

        Assert.Null(vm.State.Phase);
    }

    [Fact]
    public void ALongWake_KeepsItsHeadline_AndSaysOnceThatItIsNormal()
    {
        (SessionViewModel vm, _, TestClock clock) = Build();
        vm.ShowConnectStage(new ConnectStage("Waking your console…", "If it's in rest mode, Ripcord wakes it first.", Terminal: false, ConnectPhase.Waking));
        clock.Advance(ConnectGate.Dwell);
        vm.TickConnect();
        string before = vm.State.StatusDetail;

        clock.Advance(SessionViewModel.WakeNoteAfter);
        vm.TickConnect();
        vm.TickConnect();

        Assert.Equal("Waking your console…", vm.State.StatusHeadline);
        Assert.StartsWith(before, vm.State.StatusDetail);
        Assert.Equal(1, CountOf(vm.State.StatusDetail, "a little longer"));
    }

    private static int CountOf(string text, string part)
        => (text.Length - text.Replace(part, string.Empty, StringComparison.Ordinal).Length) / part.Length;

    [Fact]
    public void AFailedConnectKeepsItsPhaseSoTheTrailStopsWhereItGotTo()
    {
        (SessionViewModel vm, _, _) = Build();

        vm.ShowConnectStage(new ConnectStage(
            "Console didn't wake", "it never came up", Terminal: true, ConnectPhase.Waking));

        Assert.Equal(ConnectPhase.Waking, vm.State.Phase);
        Assert.True(vm.State.StatusActionsVisible);
        Assert.False(vm.State.StatusBusy);
    }
}
