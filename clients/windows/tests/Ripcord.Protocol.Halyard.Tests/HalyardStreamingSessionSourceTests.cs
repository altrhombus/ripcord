using Ripcord.Core.Discovery;
using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Halyard.Sessions;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Which route a console takes, and why.
///
/// <para>
/// Worth testing on its own because every wrong answer here is expensive in a different way: sending a
/// same-network console out through the cloud adds tens of seconds to a connect that should be instant, and
/// sending a distant one at its last known LAN address fails after a timeout with nothing useful said. The
/// reason string is asserted too — it is shown to the user, and a route decision the UI cannot explain is how
/// a slow connect becomes a bug report.
/// </para>
/// </summary>
public class HalyardStreamingSessionSourceTests
{
    private static PairedConsole Console(string host, string? cloudId) =>
        new("console-1", "PS5-8A2F", host, "Ps5", "blob") { CloudDeviceId = cloudId };

    private static HalyardStreamingSessionSource Build(bool onThisNetwork, bool hasAccount)
        => new(
            new HalyardSessionFactory(null, new NullCredentialStore()),
            _ => throw new InvalidOperationException("These tests never open a session."),
            accountAvailable: () => hasAccount,
            cryptoSource: "test",
            isOnThisNetwork: _ => onThisNetwork);

    [Fact]
    public async Task AConsoleOnThisNetwork_TakesTheLocalRoute()
    {
        // Even with an account available: the rendezvous is strictly slower and buys nothing here.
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

    [Fact]
    public async Task AConsolePairedByCode_FallsBackToLocalAndSaysWhy()
    {
        // No cloud id means the account service has no name for this console, so the rendezvous cannot ask for
        // it. Trying the last known address and failing says more than refusing up front would.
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
        // Listed, not paired (Add from away): only the account route can pair as it connects, here too.
        PairedConsole unpaired = new("duid-lr", "PlayStation 5", "", "Ps5", "") { CloudDeviceId = "duid-lr" };

        StreamingRouteChoice choice = await Build(onThisNetwork, hasAccount: true)
            .ChooseRouteAsync(unpaired, CancellationToken.None);

        Assert.Equal(StreamingRoute.Account, choice.Route);
        Assert.Contains("first connect", choice.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithoutTheControlConstants_StreamingReportsUnavailableWithTheDetail()
    {
        // The page renders this verbatim instead of connecting, so it has to name what is missing.
        StreamingAvailability availability = Build(onThisNetwork: true, hasAccount: false).Availability;

        Assert.False(availability.Available);
        Assert.Contains("control-plane constants", availability.Detail);
        Assert.Contains("test", availability.Detail);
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
    {
        var opened = new List<ScriptedSession>();
        var source = new HalyardStreamingSessionSource(
            new HalyardSessionFactory(null, new NullCredentialStore()),
            _ => null,
            accountAvailable: () => false,
            cryptoSource: "test",
            isOnThisNetwork: _ => onThisNetwork,
            localSession: (_, _, _) =>
            {
                var session = new ScriptedSession(answers[Math.Min(opened.Count, answers.Length - 1)]);
                opened.Add(session);
                return session;
            },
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
        // Hardware, 2026-12-17: a code-paired PS4 from a hotspot took three attempts of 20 s each to fail. The
        // controller stops at a permanent failure, so this is what makes it one attempt.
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
    public async Task TheLastAddressFromElsewhere_StillStreamsWhenItCan()
    {
        // A VPN, or a route to the console's network: worth the one try.
        (HalyardStreamingSessionSource source, _) = Scripted(onThisNetwork: false, new SessionHandshakeResult(true, null));

        IStreamingSession session = await source.OpenAsync(
            PairedAgo(null), StreamingRoute.Local, null, null, CancellationToken.None);

        Assert.True((await session.ConnectAsync(Config, CancellationToken.None)).Succeeded);
    }

    [Fact]
    public async Task TheLastAddressFromElsewhere_KeepsAConsolesOwnRefusal()
    {
        // The console answered, so what it said is the news, not that it couldn't be reached.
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

        public Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
            => Task.FromResult(answer);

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
