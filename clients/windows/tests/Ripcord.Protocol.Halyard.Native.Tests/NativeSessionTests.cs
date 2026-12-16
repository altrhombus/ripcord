using System.Diagnostics;
using System.Net;
using Ripcord.Core.Discovery;
using Ripcord.Core.Input;
using Ripcord.Core.Sessions;
using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// Seam 3, <see cref="NativeStreamingSession"/>: whole LAN sessions against the engine's loopback console
/// (<c>ripcord_loopback_console_*</c>, test-support builds only), driven through <see cref="IStreamingSession"/>
/// exactly as <c>SessionController</c> drives one. Nothing leaves the machine.
/// </summary>
public sealed class NativeSessionTests
{
    private const string ConsoleId = "loopback-console";

    private static readonly SessionConfig Config = new(1280, 720, 60, 10_000, VideoCodec.H264, LatencyMode.Lowest);

    [Fact]
    public async Task ASessionStreamsTakesInputAndSaysGoodbye()
    {
        using var console = new LoopbackConsole(passcode: "2468");
        int asked = 0;
        await using var session = console.Session(Paired(), (retry, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult<string?>("2468");
        });

        int frames = 0, keyframes = 0, stats = 0;
        bool completed = false;
        var allFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable video = session.VideoFrames.Subscribe(new Watch<EncodedVideoFrame>(
            frame =>
            {
                Assert.False(frame.Payload.IsEmpty);
                keyframes += frame.IsKeyFrame ? 1 : 0;
                if (++frames == 15)
                {
                    allFrames.TrySetResult();
                }
            },
            () => completed = true));
        using IDisposable statistics = session.Statistics.Subscribe(new Watch<SessionStatistics>(_ => stats++));

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(SessionState.Streaming, session.State);
        Assert.Equal(1, asked);
        session.InputSink.SubmitControllerState(Pad(ControllerButtons.South, leftStickY: 1f));
        session.RequestKeyFrame();

        // As SessionController reports it after connect; the session thread hands it to the engine.
        session.BandwidthController.ReportThermalPowerState(new PowerState(PowerSource.Battery, 20, ThermalThrottling: true));

        await allFrames.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(keyframes >= 1, "the first frame is a keyframe");
        await Until(() => stats > 0 && session.MillisecondsSinceConsoleActivity is not null);

        await session.DisposeAsync();

        Assert.Equal(SessionState.Closed, session.State);
        Assert.True(completed, "the frames complete when the session ends");
        Assert.Null(session.EndReason);
        // The loopback console reads the DISCONNECT on its own thread, so give it a moment, as the Rust test does.
        await Until(() => console.SawGoodbye);
    }

    [Fact]
    public void ThePowerStateReachesTheEngineOnceAndTheNewestWins()
    {
        var config = new SessionConfig(1920, 1080, 60, 15_000, VideoCodec.H264, LatencyMode.Lowest);
        var controller = new EngineBandwidthController(new AdaptiveBandwidthController(config));
        Assert.Null(controller.TakePendingPower());

        var mains = new PowerState(PowerSource.ExternalPower, null, ThermalThrottling: false);
        var battery = new PowerState(PowerSource.Battery, 15, ThermalThrottling: false, BatteryCritical: true);
        controller.ReportThermalPowerState(mains);
        controller.ReportThermalPowerState(battery);

        Assert.Same(battery, controller.TakePendingPower());
        Assert.Null(controller.TakePendingPower());
    }

    [Fact]
    public async Task AConsoleWithNoPairingFailsAtOnceAndForGood()
    {
        await using var session = new NativeStreamingSession(ConsoleId, IPAddress.Loopback, new Credentials());

        var clock = Stopwatch.StartNew();
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);
        await session.DisposeAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(SessionFailureKind.Permanent, result.Kind);
        Assert.Contains("isn't paired", result.FailureReason);
        Assert.Equal(SessionState.Closed, session.State);
        Assert.True(clock.Elapsed < NativeStreamingSession.GoodbyeBudget, "nothing native ran, so nothing is waited for");
    }

    [Fact]
    public async Task ACancelledPasscodeEndsTheConnectAsTheManagedSessionDoes()
    {
        using var console = new LoopbackConsole(passcode: "2468");
        await using var session = console.Session(Paired(), (_, _) => Task.FromResult<string?>(null));

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(SessionFailureKind.Permanent, result.Kind);
        Assert.Equal("Sign-in cancelled: no login passcode entered.", result.FailureReason);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task ConnectingTwiceIsRefused()
    {
        await using var session = new NativeStreamingSession(ConsoleId, IPAddress.Loopback, new Credentials());
        await session.ConnectAsync(Config, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ConnectAsync(Config, CancellationToken.None));
    }

    [Fact]
    public void FailuresSayWhatWasHappeningAndWhetherToRetry()
    {
        (string reason, SessionFailureKind kind) = NativeStreamingSession.Failure(Result(RipcordClientEnd.Timeout, RipcordClientStage.SessionReady));
        Assert.Equal("The console stopped answering while measuring the link.", reason);
        Assert.Equal(SessionFailureKind.Retryable, kind);

        Assert.Equal(SessionFailureKind.Permanent, NativeStreamingSession.Failure(Result(RipcordClientEnd.Refused)).Kind);
        Assert.Equal(SessionFailureKind.Permanent, NativeStreamingSession.Failure(Result(RipcordClientEnd.SigninRejected)).Kind);
        Assert.Equal(SessionFailureKind.EndedByConsole, NativeStreamingSession.Failure(Result(RipcordClientEnd.ConsoleClosed)).Kind);
        Assert.Equal(SessionFailureKind.Retryable, NativeStreamingSession.Failure(Result(RipcordClientEnd.ChannelError)).Kind);

        // Every end reason has words, so none falls through to an empty message.
        foreach (RipcordClientEnd end in Enum.GetValues<RipcordClientEnd>())
        {
            Assert.False(string.IsNullOrWhiteSpace(NativeStreamingSession.Failure(Result(end)).Reason));
        }
    }

    [Fact]
    public unsafe void AnEndingNamesTheConsolesReasonAndOursIsNoFailure()
    {
        RipcordClientResult closed = Result(RipcordClientEnd.ConsoleClosed);
        "Server shutting down"u8.CopyTo(new Span<byte>(closed.console_disconnect_reason, 64));
        Assert.Equal(("The console ended the session: Server shutting down.", SessionEndKind.EndedByConsole), NativeStreamingSession.Ending(closed));

        Assert.Equal(("The console ended the session.", SessionEndKind.EndedByConsole), NativeStreamingSession.Ending(Result(RipcordClientEnd.ConsoleClosed)));
        Assert.Equal(SessionEndKind.ConnectionFailed, NativeStreamingSession.Ending(Result(RipcordClientEnd.Timeout)).Kind);
        Assert.Equal((null, SessionEndKind.Unknown), NativeStreamingSession.Ending(Result(RipcordClientEnd.UserDisconnect)));
    }

    [Fact]
    public unsafe void AReasonFillingItsWholeFieldIsReadWithinIt()
    {
        RipcordClientResult closed = Result(RipcordClientEnd.ConsoleClosed);
        new Span<byte>(closed.console_disconnect_reason, 64).Fill((byte)'x');

        Assert.Equal($"The console ended the session: {new string('x', 64)}.", NativeStreamingSession.Ending(closed).Reason);
    }

    [Fact]
    public unsafe void EveryNeutralButtonHasItsOwnPadBitAndTheTriggersGoAsLevels()
    {
        ControllerButtons[] neutral = [.. Enum.GetValues<ControllerButtons>().Where(b => b != ControllerButtons.None)];
        Assert.Equal(neutral.Order(), NativeInputSink.Map.Select(m => m.Neutral).Order());
        Assert.Equal(NativeInputSink.Map.Length, NativeInputSink.Map.Select(m => m.Pad).Distinct().Count());

        Assert.Equal(1u << 15, NativeInputSink.Buttons(ControllerButtons.LeftStick));
        Assert.Equal(1u << 17, NativeInputSink.Buttons(ControllerButtons.TouchpadClick));
        Assert.Equal((1u << 0) | (1u << 14), NativeInputSink.Buttons(ControllerButtons.South | ControllerButtons.Guide));

        RipcordInputState wire = NativeInputSink.ToWire(Pad(ControllerButtons.None, leftStickY: 1f, rightTrigger: 1f));
        Assert.Equal(-32767, wire.left_y);
        Assert.Equal(255, wire.right_trigger);
        Assert.Equal(0u, wire.buttons & ((1u << 10) | (1u << 11)));
        Assert.False(wire.has_motion);
        Assert.Equal(0x7fff, wire.motion[0]);

        RipcordInputState moving = NativeInputSink.ToWire(Pad(ControllerButtons.None) with { Gyro = new GyroSample(1f, 0f, -1f) });
        Assert.True(moving.has_motion);
        Assert.Equal(0xfffe, moving.motion[0]);
        Assert.Equal(0x7fff, moving.motion[1]);
        Assert.Equal(0, moving.motion[2]);
        Assert.Equal(0x7fff, moving.motion[3]);
    }

    [Fact]
    public unsafe void TheSinkReportsNoControllerUntilAFrameArrives()
    {
        var sink = new NativeInputSink();
        RipcordInputState state;
        Assert.False(sink.TryRead(&state));

        sink.SubmitControllerState(Pad(ControllerButtons.East));
        Assert.True(sink.TryRead(&state));
        Assert.Equal(1u << 1, state.buttons);
    }

    // ---- helpers ----

    private static HalyardPairingRecord Paired()
        => new(Enumerable.Repeat((byte)0xab, 8).ToArray(), LoopbackConsole.Companion, KeyType: 2, Platform: HalyardConsolePlatform.Ps5);

    private static ControllerStateFrame Pad(ControllerButtons buttons, float leftStickY = 0f, float rightTrigger = 0f)
        => new(0, buttons, 0f, leftStickY, 0f, 0f, 0f, rightTrigger, null, null, null);

    private static RipcordClientResult Result(RipcordClientEnd end, RipcordClientStage stage = RipcordClientStage.ControlOpen)
        => new() { end_reason = end, stage = stage };

    private static async Task Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "timed out");
            await Task.Delay(10);
        }
    }

    private sealed class Watch<T>(Action<T> next, Action? completed = null) : IObserver<T>
    {
        public void OnNext(T value) => next(value);

        public void OnCompleted() => completed?.Invoke();

        public void OnError(Exception error) => throw error;
    }

    /// <summary>A credential store holding at most the one console's record.</summary>
    private sealed class Credentials(HalyardPairingRecord? record = null) : IConsoleCredentialStore
    {
        public Task SaveAsync(string consoleId, byte[] registrationKey, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<byte[]?> LoadAsync(string consoleId, CancellationToken cancellationToken)
            => Task.FromResult(consoleId == ConsoleId ? record?.Serialize() : null);

        public Task RemoveAsync(string consoleId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The engine's scripted LAN console on loopback sockets.</summary>
    private sealed unsafe class LoopbackConsole : IDisposable
    {
        private readonly RipcordLoopbackConsole* _console;
        private readonly NativeStreamingSession.LoopbackPorts _ports;

        public LoopbackConsole(string? passcode)
        {
            ushort control, senkusha, stream;
            byte[]? pin = passcode is null ? null : [.. System.Text.Encoding.ASCII.GetBytes(passcode), 0];
            fixed (byte* p = pin)
            {
                _console = NativeMethods.ripcord_loopback_console_start(p, &control, &senkusha, &stream);
            }

            Assert.True(_console is not null, "the loopback console started");
            _ports = new NativeStreamingSession.LoopbackPorts(control, senkusha, stream);
        }

        public static byte[] Companion
        {
            get
            {
                byte[] companion = new byte[16];
                fixed (byte* c = companion)
                {
                    Assert.Equal(RipcordStatus.Ok, NativeMethods.ripcord_loopback_console_companion(c));
                }

                return companion;
            }
        }

        public bool SawGoodbye => NativeMethods.ripcord_loopback_console_saw_goodbye(_console);

        public NativeStreamingSession Session(HalyardPairingRecord pairing, Func<bool, CancellationToken, Task<string?>> loginPin)
            => new(ConsoleId, IPAddress.Loopback, new Credentials(pairing), loginPin, trace: null, _ports);

        public void Dispose() => NativeMethods.ripcord_loopback_console_stop(_console);
    }
}
