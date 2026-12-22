using Ripcord.Core.Consoles;

namespace Ripcord.Presentation.Sessions;

/// <summary>What happened when we tried to make sure the console was awake.</summary>
public enum ConsoleWakeOutcome
{
    /// <summary>It was already on. Nothing was sent.</summary>
    AlreadyAwake,

    /// <summary>It was in standby, was sent a wake packet, and came up.</summary>
    Woken,

    /// <summary>It reported standby and did not come up within the coordinator's budget.</summary>
    TimedOut,

    /// <summary>
    /// The power state could not be told, most often because the stored pairing has no usable wake credential.
    /// Not a reason to stop the connect.
    /// </summary>
    Unknown,

    /// <summary>
    /// The account service accepted a wake request for this console; whether it came up is unverified.
    /// Acceptance only means the request was queued. Like <see cref="Unknown"/>, not a reason to stop.
    /// </summary>
    AskedRemotely,
}

/// <summary>
/// Makes sure a console is awake before a connect is attempted. The mechanism is family-specific and needs
/// the console's stored credential, so it is implemented on the protocol side.
/// </summary>
public interface IConsoleWakeCoordinator
{
    /// <summary>Wake <paramref name="console"/> if it is resting, reporting progress as it goes.</summary>
    /// <param name="progress">Receives short lines to show a waiting user. Optional.</param>
    Task<ConsoleWakeOutcome> EnsureAwakeAsync(
        PairedConsole console,
        IProgress<string>? progress,
        CancellationToken cancellationToken);
}
