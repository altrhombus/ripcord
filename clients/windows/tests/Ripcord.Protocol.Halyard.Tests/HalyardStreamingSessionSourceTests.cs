using Ripcord.Core.Discovery;
using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Halyard.Sessions;
using Ripcord.Presentation.Sessions;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Which route a console takes, and why. The reason string is asserted too: it is shown to the user.
/// </summary>
public class HalyardStreamingSessionSourceTests
{
    private static PairedConsole Console(string host, string? cloudId) =>
        new("console-1", "PS5-8A2F", host, "Ps5", "blob") { CloudDeviceId = cloudId };

    private static HalyardStreamingSessionSource Build(bool onThisNetwork, bool hasAccount)
        => new(
            (_, _, _) => throw new InvalidOperationException("These tests never open a session."),
            _ => throw new InvalidOperationException("These tests never open a session."),
            accountAvailable: () => hasAccount,
            hasInteropConstants: true,
            isOnThisNetwork: _ => onThisNetwork);

    [Fact]
    public async Task AConsoleOnThisNetwork_TakesTheLocalRoute()
    {
        // Even with an account available: the rendezvous is slower and buys nothing here.
        StreamingRouteChoice choice = await Build(onThisNetwork: true, hasAccount: true)
            .ChooseRouteAsync(Console("10.0.0.7", "duid"), CancellationToken.None);

        Assert.Equal(StreamingRoute.Local, choice.Route);
        Assert.Contains("on your network", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AConsoleElsewhere_TakesTheAccountRoute()
    {
        StreamingRouteChoice choice = await Build(onThisNetwork: false, hasAccount: true)
            .ChooseRouteAsync(Console("10.0.0.7", "duid"), CancellationToken.None);

        Assert.Equal(StreamingRoute.Account, choice.Route);
        Assert.Contains("account", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, StreamingRoute.Account)]
    [InlineData(false, StreamingRoute.Local)]
    public async Task APs4Elsewhere_TakesTheAccountRoute_ThoughTheAccountHasNoIdForIt(bool hasAccount, StreamingRoute expected)
    {
        var ps4 = new PairedConsole("console-2", "PS4-1B3C", "10.0.0.8", "Ps4", "blob");

        StreamingRouteChoice choice = await Build(onThisNetwork: false, hasAccount)
            .ChooseRouteAsync(ps4, CancellationToken.None);

        Assert.Equal(expected, choice.Route);
        Assert.DoesNotContain("without an account", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AConsolePairedByCode_FallsBackToLocalAndSaysWhy()
    {
        // No cloud id means the rendezvous cannot ask for this console, so the last known address is tried.
        StreamingRouteChoice choice = await Build(onThisNetwork: false, hasAccount: true)
            .ChooseRouteAsync(Console("10.0.0.7", cloudId: null), CancellationToken.None);

        Assert.Equal(StreamingRoute.Local, choice.Route);
        Assert.Contains("without an account", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithNoAccountTier_FallsBackToLocalAndSaysWhy()
    {
        StreamingRouteChoice choice = await Build(onThisNetwork: false, hasAccount: false)
            .ChooseRouteAsync(Console("10.0.0.7", "duid"), CancellationToken.None);

        Assert.Equal(StreamingRoute.Local, choice.Route);
        Assert.Contains("can't connect through an account", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConsoleAddedFromTheAccount_TakesTheAccountRouteToPairAsItConnects(bool onThisNetwork)
    {
        // Listed, not paired: only the account route can pair as it connects.
        PairedConsole unpaired = new("duid-lr", "PlayStation 5", "", "Ps5", "") { CloudDeviceId = "duid-lr" };

        StreamingRouteChoice choice = await Build(onThisNetwork, hasAccount: true)
            .ChooseRouteAsync(unpaired, CancellationToken.None);

        Assert.Equal(StreamingRoute.Account, choice.Route);
        Assert.Contains("first connect", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithoutTheControlConstants_StreamingReportsUnavailableWithTheDetail()
    {
        // The page renders this verbatim instead of connecting, so it names what is missing.
        var source = new HalyardStreamingSessionSource(
            (_, _, _) => throw new InvalidOperationException("This test never opens a session."),
            _ => null,
            accountAvailable: () => false,
            hasInteropConstants: false);

        Assert.False(source.Availability.Available);
        Assert.Contains("control-plane constants", source.Availability.Detail);
        Assert.Contains("BundleInteropConstants=false", source.Availability.Detail);
    }

    // ---- a console paired moments ago ----

    private static readonly DateTimeOffset Now = new(2026, 12, 16, 22, 0, 0, TimeSpan.Zero);

    private static readonly SessionConfig Config = new(1280, 720, 60, 10_000, VideoCodec.H264, LatencyMode.Lowest);

    private static SessionHandshakeResult Refused => new(false, "/sess/init rejected (403).", SessionFailureKind.Permanent)
    {
        RefusedByConsole = true,
    };

    private static (HalyardStreamingSessionSource Source, List<ScriptedSession> Opened) Scripted(
        params SessionHandshakeResult[] answers)
        => Scripted(onThisNetwork: true, answers);

    private static (HalyardStreamingSessionSource Source, List<ScriptedSession> Opened) Scripted(
        bool onThisNetwork, params SessionHandshakeResult[] answers)
        => Scripted(onThisNetwork, hasAccount: false, answers);

    private static (HalyardStreamingSessionSource Source, List<ScriptedSession> Opened) Scripted(
        bool onThisNetwork, bool hasAccount, params SessionHandshakeResult[] answers)
    {
        var opened = new List<ScriptedSession>();
        var source = new HalyardStreamingSessionSource(
            (_, _, _) =>
            {
                var session = new ScriptedSession(answers[Math.Min(opened.Count, answers.Length - 1)]);
                opened.Add(session);
                return session;
            },
            _ => null,
            accountAvailable: () => hasAccount,
            hasInteropConstants: true,
            isOnThisNetwork: _ => onThisNetwork,
            now: () => Now);
        return (source, opened);
    }

    private static PairedConsole PairedAgo(TimeSpan? ago)
        => Console("10.0.0.7", null) with { PairedUtc = ago is { } a ? Now - a : null };

    [Fact]
    public async Task AJustPairedConsoleThatRefusesIsAskedOnceMore()
    {
        (HalyardStreamingSessionSource source, List<ScriptedSession> opened) =
            Scripted(Refused, new SessionHandshakeResult(true, null));
        var lines = new List<string>();

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(TimeSpan.FromSeconds(10)), StreamingRoute.Local, null, new SyncProgress(lines), CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(2, opened.Count);
        Assert.True(opened[0].Disposed, "the refused session is let go before the next");
        Assert.Contains(lines, l => l.Contains("Finishing pairing"));

        // From here it is the second session the controller talks to.
        session.RequestKeyFrame();
        Assert.Equal(1, opened[1].KeyFrames);
        await session.DisposeAsync();
        Assert.True(opened[1].Disposed);
    }

    [Fact]
    public async Task OnlyOnceMore()
    {
        (HalyardStreamingSessionSource source, List<ScriptedSession> opened) = Scripted(Refused, Refused);

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(TimeSpan.FromSeconds(10)), StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.True(result.RefusedByConsole);
        Assert.Equal(2, opened.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(600)]
    public async Task AConsolePairedLongAgoTakesTheRefusalAsFinal(int? secondsAgo)
    {
        (HalyardStreamingSessionSource source, List<ScriptedSession> opened) = Scripted(Refused);

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(secondsAgo is { } s ? TimeSpan.FromSeconds(s) : null), StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Single(opened);
    }

    [Fact]
    public async Task AJustPairedConsoleIsNotRetriedForAnythingButARefusal()
    {
        (HalyardStreamingSessionSource source, List<ScriptedSession> opened) =
            Scripted(new SessionHandshakeResult(false, "The console stopped answering.", SessionFailureKind.Retryable));

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(TimeSpan.FromSeconds(10)), StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Single(opened);
    }

    // ---- the last address, from elsewhere ----

    [Fact]
    public async Task TheLastAddressFromElsewhere_IsTriedOnce_AndItsFailureSaidPlainly()
    {
        // A failure at the last address from elsewhere is permanent, so the controller makes one attempt.
        (HalyardStreamingSessionSource source, List<ScriptedSession> opened) = Scripted(
            onThisNetwork: false,
            new SessionHandshakeResult(false, "The connection to the console failed while starting.", SessionFailureKind.Retryable));

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(null), StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(SessionFailureKind.Permanent, result.Kind);
        Assert.Contains("paired without an account", result.FailureReason);
        Assert.Single(opened);
    }

    [Fact]
    public async Task ANetworkLostAfterTheRouteWasChosen_KeepsTheTransportsFailure()
    {
        // The account could have served this console, so "this build cannot connect through an account"
        // would be untrue: the local route was chosen while the console was still on this network.
        (HalyardStreamingSessionSource source, _) = Scripted(
            onThisNetwork: false,
            hasAccount: true,
            new SessionHandshakeResult(false, "The connection to the console failed while starting.", SessionFailureKind.Retryable));

        IStreamingSession session = await source.OpenAsync(
            Console("10.0.0.7", "duid"), StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.Equal(SessionFailureKind.Retryable, result.Kind);
        Assert.Contains("failed while starting", result.FailureReason);
    }

    [Fact]
    public async Task APs4TheAccountCannotWake_GoesToItsLastAddressAndSaysWhy()
    {
        (HalyardStreamingSessionSource source, _) = Scripted(
            onThisNetwork: false,
            hasAccount: true,
            new SessionHandshakeResult(false, "The connection to the console failed while starting.", SessionFailureKind.Retryable));
        PairedConsole ps4 = Console("10.0.0.7", null) with { Platform = "Ps4", AccountCannotWake = true };

        StreamingRouteChoice choice = await source.ChooseRouteAsync(ps4, CancellationToken.None);
        IStreamingSession session = await source.OpenAsync(ps4, choice.Route, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.Equal(StreamingRoute.Local, choice.Route);
        Assert.Contains("activated as your primary PS4", result.FailureReason);
        Assert.Empty(Ripcord.Presentation.FailureCopy.ForConnect(result.FailureReason).Technical);
    }

    [Fact]
    public async Task APs4ThatRefusesMoreThan720p_IsRememberedAndAskedFor720pFromThenOn()
    {
        var store = new InMemoryPairedConsoleStore();
        PairedConsole ps4 = Console("10.0.0.7", null) with { Platform = "Ps4" };
        store.Add(ps4);
        var opened = new List<ScriptedSession>();
        var source = new HalyardStreamingSessionSource(
            (_, _, _) =>
            {
                var session = new ScriptedSession(opened.Count == 0
                    ? new SessionHandshakeResult(
                        false, Ripcord.Protocol.Halyard.Native.NativeStreamingSession.Ps4RefusedResolution, SessionFailureKind.Permanent)
                    : new SessionHandshakeResult(true, null));
                opened.Add(session);
                return session;
            },
            _ => null,
            accountAvailable: () => false,
            hasInteropConstants: true,
            isOnThisNetwork: _ => true,
            now: () => Now,
            ps4LimitedTo720p: id => Ps4ResolutionSession.IsLimited(store, id),
            ps4RefusedAbove720p: id => Ps4ResolutionSession.Remember(store, id));
        SessionConfig fullHd = Config with { Width = 1920, Height = 1080 };

        // The controller holds the record it started with, so the second attempt is given the unmarked copy.
        IStreamingSession first = await source.OpenAsync(ps4, StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult refused = await first.ConnectAsync(fullHd, CancellationToken.None);
        IStreamingSession second = await source.OpenAsync(ps4, StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult retried = await second.ConnectAsync(fullHd, CancellationToken.None);

        Assert.Equal((Ps4ResolutionSession.TryingAt720p, SessionFailureKind.Retryable), (refused.FailureReason, refused.Kind));
        Assert.True(retried.Succeeded);
        Assert.Equal((1920, 1080), (opened[0].Asked!.Width, opened[0].Asked!.Height));
        Assert.Equal((1280, 720), (opened[1].Asked!.Width, opened[1].Asked!.Height));
        Assert.True(Assert.Single(store.Load()).StreamsNoHigherThan720p);
    }

    [Fact]
    public async Task APs5IsAskedForWhatWasChosen()
    {
        (HalyardStreamingSessionSource source, List<ScriptedSession> opened) = Scripted(new SessionHandshakeResult(true, null));
        PairedConsole ps5 = Console("10.0.0.7", null) with { StreamsNoHigherThan720p = true };

        IStreamingSession session = await source.OpenAsync(ps5, StreamingRoute.Local, null, null, CancellationToken.None);
        await session.ConnectAsync(Config with { Width = 1920, Height = 1080 }, CancellationToken.None);

        Assert.Equal(1080, opened[0].Asked!.Height);
    }

    [Fact]
    public void OnlyAPs4WhoseServerTypeSaysPro_IsGivenAModel()
    {
        var store = new InMemoryPairedConsoleStore();
        store.Add(new PairedConsole("a", "PS4", "10.0.0.7", "Ps4", "blob"));
        store.Add(new PairedConsole("b", "PS4", "10.0.0.8", "Ps4", "blob"));
        store.Add(new PairedConsole("c", "PS5", "10.0.0.9", "Ps5", "blob"));

        ConsoleModel.Record(store, "a", serverType: 1);
        ConsoleModel.Record(store, "b", serverType: 0);
        ConsoleModel.Record(store, "c", serverType: 1);

        Assert.Equal(["PS4 Pro", null, null], store.Load().OrderBy(c => c.Id).Select(c => c.Model));
    }

    [Fact]
    public void APs4ReachedThroughTheAccount_MarksTheOtherPs4s_UntilItsRouteFails()
    {
        var store = new InMemoryPairedConsoleStore();
        store.Add(new PairedConsole("a", "PS4", "10.0.0.7", "Ps4", "blob"));
        store.Add(new PairedConsole("b", "PS4", "10.0.0.8", "Ps4", "blob"));
        store.Add(new PairedConsole("c", "PS5", "10.0.0.9", "Ps5", "blob"));

        PrimaryPs4.Record(store, "a", connected: true);
        Assert.Equal(["b"], store.Load().Where(c => c.AccountCannotWake).Select(c => c.Id));

        PrimaryPs4.Record(store, "a", connected: false);
        Assert.DoesNotContain(store.Load(), c => c.AccountCannotWake);
    }

    [Fact]
    public async Task TheLastAddressFromElsewhere_StillStreamsWhenItCan()
    {
        // A VPN, or a route to the console's network: one try.
        (HalyardStreamingSessionSource source, _) = Scripted(onThisNetwork: false, new SessionHandshakeResult(true, null));

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(null), StreamingRoute.Local, null, null, CancellationToken.None);

        Assert.True((await session.ConnectAsync(Config, CancellationToken.None)).Succeeded);
    }

    [Fact]
    public async Task TheLastAddressFromElsewhere_KeepsAConsolesOwnRefusal()
    {
        // The console answered, so its refusal is reported, not that it couldn't be reached.
        (HalyardStreamingSessionSource source, _) = Scripted(onThisNetwork: false, Refused);

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(null), StreamingRoute.Local, null, null, CancellationToken.None);
        SessionHandshakeResult result = await session.ConnectAsync(Config, CancellationToken.None);

        Assert.True(result.RefusedByConsole);
        Assert.Contains("/sess/init", result.FailureReason);
    }

    [Fact]
    public async Task OnThisNetwork_AFailureStaysRetryable()
    {
        (HalyardStreamingSessionSource source, _) = Scripted(
            onThisNetwork: true,
            new SessionHandshakeResult(false, "The console stopped answering.", SessionFailureKind.Retryable));

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(null), StreamingRoute.Local, null, null, CancellationToken.None);

        Assert.Equal(SessionFailureKind.Retryable, (await session.ConnectAsync(Config, CancellationToken.None)).Kind);
    }

    /// <summary>Reports on the caller's thread, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class SyncProgress(List<string> lines) : IProgress<string>
    {
        public void Report(string value) => lines.Add(value);
    }

    /// <summary>A session whose connect answers as scripted.</summary>
    private sealed class ScriptedSession(SessionHandshakeResult answer) : IStreamingSession
    {
        public bool Disposed { get; private set; }

        public int KeyFrames { get; private set; }

        public SessionConfig? Asked { get; private set; }

        public Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
        {
            Asked = config;
            return Task.FromResult(answer);
        }

        public IObservable<EncodedVideoFrame> VideoFrames => throw new NotSupportedException();

        public IObservable<EncodedAudioFrame> AudioFrames => throw new NotSupportedException();

        public IObservable<SessionStatistics> Statistics => throw new NotSupportedException();

        public ISessionInputSink InputSink => throw new NotSupportedException();

        public IBandwidthController BandwidthController => throw new NotSupportedException();

        public SessionState State => answer.Succeeded ? SessionState.Streaming : SessionState.Closed;

        public string? EndReason => null;

        public SessionEndKind EndKind => SessionEndKind.Unknown;

        public double? MillisecondsSinceConsoleActivity => null;

        public bool RestConsoleOnDisconnect { get; set; }

        public void RequestKeyFrame() => KeyFrames++;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NullCredentialStore : IConsoleCredentialStore
    {
        public Task<byte[]?> LoadAsync(string consoleId, CancellationToken cancellationToken)
            => Task.FromResult<byte[]?>(null);

        public Task SaveAsync(string consoleId, byte[] credential, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RemoveAsync(string consoleId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
