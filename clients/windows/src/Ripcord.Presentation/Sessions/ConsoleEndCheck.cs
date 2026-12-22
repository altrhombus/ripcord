using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Sessions;

/// <summary>
/// After a console ends the stream, asks it up to four times whether it is awake and reports each answer
/// (<see cref="SessionViewModel.ReportConsoleAfterEnd"/>). More than once because a console on its way to rest
/// still answers as awake for several seconds. Stops at the first "resting" answer.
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
    /// Whether the console can be asked at all: it has an address, and that address is on one of this PC's
    /// networks. Not by the route the stream took: a console's first Play runs through the account even at
    /// home. Without <paramref name="isOnThisNetwork"/>, any address counts.
    /// </summary>
    public static bool CanAsk(PairedConsole console, Func<string, bool>? isOnThisNetwork)
    {
        ArgumentNullException.ThrowIfNull(console);
        return !string.IsNullOrEmpty(console.Host) && (isOnThisNetwork is null || isOnThisNetwork(console.Host));
    }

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
