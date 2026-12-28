using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Protocol.Halyard.Native;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// A PS4's session, asked for no more than the console is known to stream.
///
/// <para>
/// Nothing says which PS4 is a Pro before it is asked: one that is not ends the session when asked for more
/// than 720p (docs/protocol/failure-signatures.md). The first such refusal is remembered on the console's
/// record and returned as retryable, so the controller's next attempt opens a session that asks for 720p.
/// </para>
/// </summary>
public sealed class Ps4ResolutionSession(IStreamingSession inner, Func<bool> limited, Action remember) : IStreamingSession
{
    /// <summary>Said while the controller retries.</summary>
    public const string TryingAt720p = "This PS4 doesn't stream above 720p. Trying again at 720p.";

    private readonly IStreamingSession _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>The session it limits.</summary>
    public IStreamingSession Inner => _inner;

    public async Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.Height <= 720)
        {
            return await _inner.ConnectAsync(config, cancellationToken).ConfigureAwait(false);
        }

        if (limited())
        {
            return await _inner
                .ConnectAsync(config with { Width = 1280, Height = 720 }, cancellationToken)
                .ConfigureAwait(false);
        }

        SessionHandshakeResult result = await _inner.ConnectAsync(config, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded || result.FailureReason != NativeStreamingSession.Ps4RefusedResolution)
        {
            return result;
        }

        remember();
        return new SessionHandshakeResult(false, TryingAt720p, SessionFailureKind.Retryable);
    }

    public IObservable<EncodedVideoFrame> VideoFrames => _inner.VideoFrames;

    public IObservable<EncodedAudioFrame> AudioFrames => _inner.AudioFrames;

    public IObservable<SessionStatistics> Statistics => _inner.Statistics;

    public ISessionInputSink InputSink => _inner.InputSink;

    public IBandwidthController BandwidthController => _inner.BandwidthController;

    public SessionState State => _inner.State;

    public string? EndReason => _inner.EndReason;

    public SessionEndKind EndKind => _inner.EndKind;

    public double? MillisecondsSinceConsoleActivity => _inner.MillisecondsSinceConsoleActivity;

    public bool RestConsoleOnDisconnect
    {
        get => _inner.RestConsoleOnDisconnect;
        set => _inner.RestConsoleOnDisconnect = value;
    }

    public void RequestKeyFrame() => _inner.RequestKeyFrame();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    /// <summary>Whether the stored console is marked. Read from the store: the caller's copy predates a retry.</summary>
    public static bool IsLimited(IPairedConsoleStore consoles, string consoleId)
    {
        ArgumentNullException.ThrowIfNull(consoles);
        return consoles.Load().Any(c => c.StreamsNoHigherThan720p
            && string.Equals(c.Id, consoleId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Marks the stored console.</summary>
    public static void Remember(IPairedConsoleStore consoles, string consoleId)
    {
        ArgumentNullException.ThrowIfNull(consoles);
        consoles.Update(consoleId, stored => stored with { StreamsNoHigherThan720p = true });
    }
}
