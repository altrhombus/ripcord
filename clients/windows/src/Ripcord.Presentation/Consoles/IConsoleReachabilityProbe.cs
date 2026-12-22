using Ripcord.Core.Consoles;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Asks one console whether it is there, and whether it is awake. Turning the answer into a
/// <see cref="ConsoleReachability"/> is the portable layer's job, not the probe's.
/// </summary>
public interface IConsoleReachabilityProbe
{
    /// <summary>
    /// True when the console answered and is awake, false when it answered from standby, null when it did not
    /// answer at all (powered off, off the network, or its stored address has moved).
    /// </summary>
    /// <remarks>
    /// Takes the whole record because the probe must speak the console's own family: a PS4 answers on a
    /// different port with a different protocol version.
    /// </remarks>
    Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken);
}
