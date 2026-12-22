namespace Ripcord.Presentation.Sessions;

using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Resources;

/// <summary>
/// The session factory a reconnect uses: every open after the first asks the console to wake first.
/// <see cref="ConnectFlow"/> checks the power state only once, and a console going into rest as the connect
/// begins answers as awake, then refuses every retry.
/// </summary>
public static class WakeBeforeRetry
{
    /// <summary>
    /// Wrap <paramref name="open"/> so every call after the first wakes <paramref name="console"/> first,
    /// reporting the wake's lines to <paramref name="progress"/>.
    /// </summary>
    /// <remarks>
    /// A console that reported standby and never came up fails that open with <see cref="Strings.Connect_DidNotWakeDetail"/>,
    /// which the controller reports and retries like any other failed open. Every other outcome goes on to open.
    /// </remarks>
    public static Func<CancellationToken, Task<IStreamingSession>> Wrap(
        Func<CancellationToken, Task<IStreamingSession>> open,
        IConsoleWakeCoordinator wake,
        PairedConsole console,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(wake);
        ArgumentNullException.ThrowIfNull(console);

        int opens = 0;

        return async cancellationToken =>
        {
            // The controller opens one session at a time, so a plain counter is enough.
            if (opens++ > 0)
            {
                ConsoleWakeOutcome outcome = await wake.EnsureAwakeAsync(console, progress, cancellationToken)
                    .ConfigureAwait(false);

                if (outcome == ConsoleWakeOutcome.TimedOut)
                {
                    throw new InvalidOperationException(Strings.Connect_DidNotWakeDetail);
                }
            }

            return await open(cancellationToken).ConfigureAwait(false);
        };
    }
}
