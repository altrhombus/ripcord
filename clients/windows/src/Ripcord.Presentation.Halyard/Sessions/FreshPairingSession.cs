using Ripcord.Core.Sessions;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// A session to a console paired moments ago, which tries once more if the console refuses it.
///
/// <para>
/// A console can answer a connect seconds after a pairing with a refusal (<c>/sess/init</c> 403, seen on hardware
/// on both engines in 2026-12), and a connect a few seconds later streams. A refusal is otherwise final, and the
/// session controller treats it so, which left the person to retry by hand. This waits <see cref="Pause"/> and
/// opens a fresh session for one more attempt, inside the one connect, so nothing above it changes: the controller
/// still sees a single attempt that either succeeded or failed.
/// </para>
///
/// <para>
/// Everything else is the current session's. The controller subscribes to a session's streams only after its
/// connect succeeds, so by then the current session is the one that connected.
/// </para>
/// </summary>
internal sealed class FreshPairingSession : IStreamingSession
{
    /// <summary>How long a console counts as just paired.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    /// <summary>How long to wait before the second attempt: "a few seconds later" streamed on hardware.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);

    private readonly Func<IStreamingSession> _open;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IProgress<string>? _progress;
    private IStreamingSession _current;

    public FreshPairingSession(
        IStreamingSession first,
        Func<IStreamingSession> open,
        IProgress<string>? progress = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _current = first ?? throw new ArgumentNullException(nameof(first));
        _open = open ?? throw new ArgumentNullException(nameof(open));
        _progress = progress;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Whether a console paired at <paramref name="pairedUtc"/> is still just paired at <paramref name="now"/>.</summary>
    public static bool IsFresh(DateTimeOffset? pairedUtc, DateTimeOffset now)
        => pairedUtc is { } paired && now - paired is var age && age >= TimeSpan.Zero && age < Window;

    public async Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        SessionHandshakeResult result = await _current.ConnectAsync(config, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded || !result.RefusedByConsole)
        {
            return result;
        }

        // Said as what is happening for the player, not as a refusal: the console is still taking the new
        // pairing in, and the retry is how Ripcord waits for it (docs/console-flow.md).
        _progress?.Report(Strings.Session_FinishingPairing);
        await _current.DisposeAsync().ConfigureAwait(false);
        await _delay(Pause, cancellationToken).ConfigureAwait(false);

        IStreamingSession next = _open();
        Volatile.Write(ref _current, next);
        return await next.ConnectAsync(config, cancellationToken).ConfigureAwait(false);
    }

    private IStreamingSession Current => Volatile.Read(ref _current);

    public IObservable<EncodedVideoFrame> VideoFrames => Current.VideoFrames;

    public IObservable<EncodedAudioFrame> AudioFrames => Current.AudioFrames;

    public IObservable<SessionStatistics> Statistics => Current.Statistics;

    public ISessionInputSink InputSink => Current.InputSink;

    public IBandwidthController BandwidthController => Current.BandwidthController;

    public SessionState State => Current.State;

    public string? EndReason => Current.EndReason;

    public SessionEndKind EndKind => Current.EndKind;

    public double? MillisecondsSinceConsoleActivity => Current.MillisecondsSinceConsoleActivity;

    public bool RestConsoleOnDisconnect
    {
        get => Current.RestConsoleOnDisconnect;
        set => Current.RestConsoleOnDisconnect = value;
    }

    public void RequestKeyFrame() => Current.RequestKeyFrame();

    public ValueTask DisposeAsync() => Current.DisposeAsync();
}
