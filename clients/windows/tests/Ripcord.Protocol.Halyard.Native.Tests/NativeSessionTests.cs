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
        // The loopback console reads the DISCONNECT on its own thread, so give it a moment.
        await Until(() => console.SawGoodbye);
    }

    [Fact]
    public async Task ASubscriberThatThrowsEndsTheSession_NotTheProcess()
    {
        // The frame callback runs under the engine's call: an exception leaving it would end the process.
        using var console = new LoopbackConsole(passcode: "2468");
        await using var session = console.Session(Paired(), (_, _) => Task.FromResult<string?>("2468"));
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable video = session.VideoFrames.Subscribe(new Watch<EncodedVideoFrame>(
            _ => throw new InvalidOperationException("the decoder fell over"),
            () => ended.TrySetResult()));

        await session.ConnectAsync(Config, CancellationToken.None);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Until(() => session.State == SessionState.Closed);

        Assert.Equal(SessionEndKind.ConnectionFailed, session.EndKind);
        Assert.Equal("The session failed inside the app.", session.EndReason);
    }

    [Fact]
    public async Task APairingThatCannotBeRead_EndsTheSession_SoDisposalWaitsForNothing()
    {
        await using var session = new NativeStreamingSession(ConsoleId, IPAddress.Loopback, new UnreadableCredentials());

        await Assert.ThrowsAsync<IOException>(() => session.ConnectAsync(Config, CancellationToken.None));
        var clock = Stopwatch.StartNew();
        await session.DisposeAsync();

        Assert.Equal(SessionState.Closed, session.State);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), "no session thread started, so nothing is waited for");
    }

    private sealed class UnreadableCredentials : IConsoleCredentialStore
    {
        public Task SaveAsync(string consoleId, byte[] registrationKey, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<byte[]?> LoadAsync(string consoleId, CancellationToken cancellationToken)
            => Task.FromException<byte[]?>(new IOException("the store is locked"));

        public Task RemoveAsync(string consoleId, CancellationToken cancellationToken) => Task.CompletedTask;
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
    public void APs4ThatEndsTheSessionOverAResolutionAbove720p_SaysSo()
    {
        RipcordClientResult refused = Result(RipcordClientEnd.ConsoleClosed, RipcordClientStage.StreamKeys);

        Assert.Equal(
            (NativeStreamingSession.Ps4RefusedResolution, SessionFailureKind.Permanent),
            NativeStreamingSession.Failure(refused, ps4Above720p: true));
        Assert.Equal(SessionFailureKind.EndedByConsole, NativeStreamingSession.Failure(refused).Kind);
        Assert.Equal(
            SessionFailureKind.EndedByConsole,
            NativeStreamingSession.Failure(Result(RipcordClientEnd.ConsoleClosed, RipcordClientStage.SignedIn), ps4Above720p: true).Kind);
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

    // ---- the account route (seam 4) ----

    /// <summary>
    /// The account route against the engine's scripted 9303 console: the cloud half opens the association and
    /// registers through the link, the session connects over it (/sess/init, /sess/ctrl, sign-in), and the engine
    /// asks for the A/V leg. The scripted console offers none, so the cloud half answers "no media" and the session
    /// ends saying so, releasing what the cloud half kept alive.
    /// </summary>
    [Fact]
    public async Task TheAccountRouteRegistersConnectsAndAsksForTheAvLeg()
    {
        using var console = new ScriptedAccountConsole();
        string? registered = "not asked";
        RendezvousLeg? control = null, media = null;
        var kept = new Kept();

        await using NativeStreamingSession session = AccountSession(console, async (link, token) =>
        {
            control = link.ControlLeg;
            await link.BeginAsync(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId, token);
            registered = await link.RegisterAsync(ScriptedAccountConsole.Seed, "1234567890123456", token);
            link.Proceed(
                (leg, _) =>
                {
                    media = leg;
                    return Task.FromResult<Ripcord.Protocol.Halyard.Discovery.HalyardMediaEndpoint?>(null);
                },
                kept);
        });

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("The console didn't send a stream.", result.FailureReason);
        Assert.Equal(SessionFailureKind.Retryable, result.Kind);
        Assert.Null(registered);
        Assert.NotEqual(0, control?.LocalPort);
        Assert.NotNull(media);
        Assert.NotEqual(control?.LocalPort, media?.LocalPort);
        Assert.Equal(["/sess/rgst", "/sess/init", "/sess/ctrl"], console.Read().Paths);
        await Until(() => kept.Released);
        Assert.Equal(SessionState.Closed, session.State);
    }

    /// <summary>
    /// A console added from the account's list: no pairing stored and no address. The session registers on its
    /// own association, connects on what that returned (/sess/init and /sess/ctrl in the same session), and saves
    /// it, so one rendezvous pairs and streams.
    /// </summary>
    [Fact]
    public async Task AnUnpairedConsoleIsPairedAndConnectedInOneSession()
    {
        using var console = new ScriptedAccountConsole();
        var credentials = new Credentials();
        string? registered = "not asked";

        await using NativeStreamingSession session = AccountSession(console, async (link, token) =>
        {
            await link.BeginAsync(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId, token);
            registered = await link.RegisterAsync(ScriptedAccountConsole.Seed, "1234567890123456", token);
            link.Proceed((_, _) => Task.FromResult<Ripcord.Protocol.Halyard.Discovery.HalyardMediaEndpoint?>(null), new Kept());
        }, credentials, IPAddress.Any);

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.Equal("The console didn't send a stream.", result.FailureReason);
        Assert.Null(registered);
        Assert.Equal(["/sess/rgst", "/sess/init", "/sess/ctrl"], console.Read().Paths);
        HalyardPairingRecord saved = Assert.Single(credentials.Saved);
        Assert.NotEmpty(saved.RegistrationKey);
        Assert.Equal(16, saved.Companion.Length);
        Assert.Equal(HalyardConsolePlatform.Ps5, saved.Platform);
    }

    [Fact]
    public async Task AStoredPairingIsKept_AndTheRecordAConnectRegistersIsNot()
    {
        using var console = new ScriptedAccountConsole();
        var credentials = new Credentials(new HalyardPairingRecord(
            System.Text.Encoding.ASCII.GetBytes("1a2b3c4d"), new byte[16], KeyType: 2, Platform: HalyardConsolePlatform.Ps5));

        await using NativeStreamingSession session = AccountSession(console, async (link, token) =>
        {
            await link.BeginAsync(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId, token);
            await link.RegisterAsync(ScriptedAccountConsole.Seed, "1234567890123456", token);
            link.Proceed((_, _) => Task.FromResult<Ripcord.Protocol.Halyard.Discovery.HalyardMediaEndpoint?>(null), new Kept());
        }, credentials);

        await session.ConnectAsync(Config, CancellationToken.None);

        Assert.Empty(credentials.Saved);
    }

    [Fact]
    public async Task ACloudHalfThatGivesUpEndsTheSessionInItsWords()
    {
        using var console = new ScriptedAccountConsole();
        await using NativeStreamingSession session = AccountSession(console, (link, _) =>
        {
            link.Abandon("the console never joined the session");
            return Task.CompletedTask;
        });

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(SessionFailureKind.Retryable, result.Kind);
        Assert.Contains("the console never joined the session", result.FailureReason);
        Assert.Empty(console.Read().Paths);
    }

    [Fact]
    public async Task CancellingDuringTheRendezvousStopsTheCloudHalf()
    {
        using var console = new ScriptedAccountConsole();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stopped = false;
        await using NativeStreamingSession session = AccountSession(console, async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                stopped = true;
            }
        });

        using var cancel = new CancellationTokenSource();
        Task<SessionHandshakeResult> connecting = session.ConnectAsync(Config, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();
        SessionHandshakeResult result = await connecting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Succeeded);
        Assert.Equal("Connecting was cancelled.", result.FailureReason);
        await Until(() => stopped);
    }

    [Fact]
    public async Task TheLinkRefusesWorkOnceTheSessionHasMovedOn()
    {
        using var console = new ScriptedAccountConsole();
        NativeRendezvousLink? kept = null;
        await using NativeStreamingSession session = AccountSession(console, (link, _) =>
        {
            kept = link;
            link.Abandon("stop");
            return Task.CompletedTask;
        });

        await session.ConnectAsync(Config, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => kept!.BeginAsync(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId, CancellationToken.None));
        Assert.NotNull(await kept!.RegisterAsync(ScriptedAccountConsole.Seed, "1234567890123456", CancellationToken.None)
            .ContinueWith(t => t.IsFaulted ? "refused" : t.Result));
    }

    private static NativeStreamingSession AccountSession(
        ScriptedAccountConsole console,
        Func<NativeRendezvousLink, CancellationToken, Task> drive,
        Credentials? credentials = null,
        IPAddress? address = null)
        => new(
            ConsoleId,
            address ?? IPAddress.Loopback,
            credentials ?? new Credentials(new HalyardPairingRecord(
                System.Text.Encoding.ASCII.GetBytes("1a2b3c4d"), new byte[16], KeyType: 2, Platform: HalyardConsolePlatform.Ps5)),
            loginPin: null,
            trace: null,
            loopback: null,
            new NativeStreamingSession.AccountRoute(
                drive, [], TimeSpan.FromSeconds(10), IPAddress.Loopback, StageTimeoutMs: 3000, SigninWindowMs: 300));

    /// <summary>What a cloud half keeps alive for the stream, recording that the session let it go.</summary>
    private sealed class Kept : IAsyncDisposable
    {
        public volatile bool Released;

        public ValueTask DisposeAsync()
        {
            Released = true;
            return ValueTask.CompletedTask;
        }
    }

    // ---- helpers ----

    // ---- the v2 control plane ----

    private static HalyardPairingRecord PairedV2(byte[]? rolledToken = null)
        => Paired() with { SupportsGcm = true, RolledToken = rolledToken ?? [] };

    [Fact]
    public async Task AFirstV2SessionStreamsAndKeepsTheTokenItRolledTo()
    {
        using var console = new LoopbackConsole(token: null, refuseToken: false);
        var credentials = new Credentials(PairedV2());
        var trace = new List<string>();
        await using var session = console.Session(credentials, controlV2: true, trace);

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Contains(trace, l => l.Contains("ran the v2 control plane"));

        // The token kept is the one the console took in /sess/init2, and the rest of the pairing is as it was.
        HalyardPairingRecord kept = Assert.Single(credentials.Saved);
        Assert.Equal(console.VerifyKey, kept.RolledToken);
        Assert.Equal(PairedV2() with { RolledToken = kept.RolledToken }, kept, PairingComparer.Instance);
    }

    [Fact]
    public async Task ALaterV2SessionPresentsTheKeptTokenAndRollsOn()
    {
        byte[] token = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        using var console = new LoopbackConsole(token, refuseToken: false);
        var credentials = new Credentials(PairedV2(token));
        await using var session = console.Session(credentials, controlV2: true);

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason);
        HalyardPairingRecord kept = Assert.Single(credentials.Saved);
        Assert.Equal(console.VerifyKey, kept.RolledToken);
        Assert.NotEqual(token, kept.RolledToken);
    }

    [Fact]
    public async Task ATokenTheConsoleRefusesFallsBackToV1AndKeepsNothing()
    {
        byte[] token = Enumerable.Repeat((byte)0x5a, 16).ToArray();
        using var console = new LoopbackConsole(token, refuseToken: true);
        var credentials = new Credentials(PairedV2(token));
        var trace = new List<string>();
        await using var session = console.Session(credentials, controlV2: true, trace);

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Contains(trace, l => l.Contains("fell back to v1"));
        Assert.Empty(credentials.Saved);
    }

    [Fact]
    public async Task WithoutTheOptInAV2PairingStreamsAsV1AndKeepsNothing()
    {
        using var console = new LoopbackConsole(passcode: null);
        var credentials = new Credentials(PairedV2());
        var trace = new List<string>();
        await using var session = console.Session(credentials, controlV2: false, trace);

        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.DoesNotContain(trace, l => l.Contains("v2 control plane"));
        Assert.Empty(credentials.Saved);
    }

    /// <summary>Pairing records compared by what they hold; the record's byte arrays compare by reference.</summary>
    private sealed class PairingComparer : IEqualityComparer<HalyardPairingRecord>
    {
        public static readonly PairingComparer Instance = new();

        public bool Equals(HalyardPairingRecord? x, HalyardPairingRecord? y)
            => x is not null && y is not null && x.Serialize().AsSpan().SequenceEqual(y.Serialize());

        public int GetHashCode(HalyardPairingRecord obj) => 0;
    }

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
        /// <summary>What a session wrote back, in order.</summary>
        public List<HalyardPairingRecord> Saved { get; } = [];

        public Task SaveAsync(string consoleId, byte[] registrationKey, CancellationToken cancellationToken)
        {
            Assert.Equal(ConsoleId, consoleId);
            Assert.True(HalyardPairingRecord.TryDeserialize(registrationKey, out HalyardPairingRecord? saved));
            Saved.Add(saved!);
            return Task.CompletedTask;
        }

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

        /// <summary>A v2 console sharing <paramref name="token"/> (null: the bundled registration key).</summary>
        public LoopbackConsole(byte[]? token, bool refuseToken)
        {
            ushort control, senkusha, stream;
            fixed (byte* t = token)
            {
                _console = NativeMethods.ripcord_loopback_console_start_v2(t, refuseToken, &control, &senkusha, &stream);
            }

            Assert.True(_console is not null, "the v2 loopback console started");
            _ports = new NativeStreamingSession.LoopbackPorts(control, senkusha, stream);
        }

        /// <summary>The next token the client sent in /sess/init2, or null before one arrived.</summary>
        public byte[]? VerifyKey
        {
            get
            {
                byte[] key = new byte[16];
                fixed (byte* k = key)
                {
                    return NativeMethods.ripcord_loopback_console_v2_verify_key(_console, k) ? key : null;
                }
            }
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

        public NativeStreamingSession Session(Credentials credentials, bool controlV2, List<string>? trace = null)
            => new(ConsoleId, IPAddress.Loopback, credentials, loginPin: null,
                   trace: trace is null ? null : line => { lock (trace) { trace.Add(line); } },
                   _ports, account: null, controlV2: controlV2);

        public void Dispose() => NativeMethods.ripcord_loopback_console_stop(_console);
    }
}
