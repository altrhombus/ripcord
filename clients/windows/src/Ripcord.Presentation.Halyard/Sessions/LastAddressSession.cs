using Ripcord.Core.Sessions;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// A session to a console's last known address from a network it isn't on: tried once, and a failure said plainly.
///
/// <para>
/// The route is a last resort (<see cref="HalyardStreamingSessionSource.ChooseRouteAsync"/>): the console was paired
/// without an account, or this build has no account route, so there is nothing else to try. It can still work,
/// through a VPN or a route this PC has to the console's network, which is why it is tried at all. But a failure
/// is not one a retry fixes, and on hardware (2026-12-17, a PS4 from a hotspot) the session controller spent three
/// attempts of 20 s each on it before saying so. A failed connect is returned as permanent, with the failure it
/// was given in place of the transport's words, so the controller stops after one.
/// </para>
/// </summary>
public sealed class LastAddressSession(IStreamingSession inner, string failure) : IStreamingSession
{
    private readonly IStreamingSession _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly string _failure = failure ?? throw new ArgumentNullException(nameof(failure));

    /// <summary>The session it tries once.</summary>
    public IStreamingSession Inner => _inner;

    public async Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        SessionHandshakeResult result = await _inner.ConnectAsync(config, cancellationToken).ConfigureAwait(false);

        // A console that answered and refused, or ended the session, said something worth keeping: only silence
        // or a broken channel, what an unreachable address gives, is replaced.
        return result.Succeeded || result.RefusedByConsole || result.Kind == SessionFailureKind.EndedByConsole
            ? result
            : new SessionHandshakeResult(false, _failure, SessionFailureKind.Permanent);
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
}
