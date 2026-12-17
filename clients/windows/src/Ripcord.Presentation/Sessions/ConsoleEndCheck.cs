using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Sessions;

/// <summary>
/// After a console ends the stream, asks it a few times whether it is awake, and reports each answer.
///
/// <para>
/// <b>Why more than once.</b> The console says the same thing ("Server shutting down") whether the player ended
/// the session from its controller or it went to rest, and a console on its way to rest still answers as awake
/// for several seconds (seen as "Going to sleep…" for up to about ten on hardware). One early ask would offer
/// Connect again to a console that is falling asleep. So: asked at once, then a few more times over about twelve
/// seconds, stopping as soon as it says it is resting. The screen follows each answer
/// (<see cref="SessionViewModel.ReportConsoleAfterEnd"/>).
/// </para>
///
/// <para>
/// A snapshot, not a poll: four asks, then it stops for good. Cancelled when the screen goes.
/// </para>
/// </summary>
public static class ConsoleEndCheck
{
    /// <summary>When to ask, measured from the end of the stream.</summary>
    public static readonly IReadOnlyList<TimeSpan> Schedule =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(7),
        TimeSpan.FromSeconds(12),
    ];

    /// <summary>
    /// Ask on <see cref="Schedule"/> and report every answer. Never throws: a probe that fails counts as
    /// silence, and cancellation ends it quietly.
    /// </summary>
    public static async Task WatchAsync(
        IConsoleReachabilityProbe probe,
        PairedConsole console,
        Action<bool?> report,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(report);
        delay ??= Task.Delay;

        TimeSpan elapsed = TimeSpan.Zero;
        try
        {
            foreach (TimeSpan at in Schedule)
            {
                await delay(at - elapsed, cancellationToken).ConfigureAwait(false);
                elapsed = at;

                bool? awake;
                try
                {
                    awake = await probe.ProbeAsync(console, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    awake = null;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                report(awake);
                if (awake is false)
                {
                    return; // resting: the answer that won't change by itself
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
