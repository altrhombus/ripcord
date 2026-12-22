using Ripcord.Core.Discovery;

namespace Ripcord.Presentation.Pairing;

/// <summary>
/// Searches the network for consoles, publishing each one the moment it answers. An implementation is expected
/// to scan every family, not only the chosen one.
/// </summary>
public interface IConsoleScanner
{
    IObservable<DiscoveredConsole> Scan(TimeSpan window, CancellationToken cancellationToken);
}
