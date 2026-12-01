using Ripcord.Core.Discovery;
using Ripcord.Core.Reactive;
using Ripcord.Presentation.Pairing;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Ripcord.Protocol.Halyard.Discovery;

namespace Ripcord.Presentation.Halyard.Pairing;

/// <summary>
/// Searches every PlayStation family at once and merges the results into one stream.
///
/// <para>
/// One service per family is unavoidable: the two families listen on different ports with different protocol
/// versions (PS5 on 9302/00030010, PS4 on 987/00020020), so a single client can only ever see one of them.
/// </para>
///
/// <para>
/// An adapter here rather than an all-families <c>IConsoleDiscoveryService</c> in
/// <c>Ripcord.Protocol.Halyard</c> because there is one caller.
/// </para>
/// </summary>
/// <param name="endpoints">Where the probes go: the LAN unless a test points them at scripted consoles.</param>
public sealed class HalyardConsoleScanner(HalyardLanEndpoints? endpoints = null) : IConsoleScanner
{
    private readonly HalyardLanEndpoints _endpoints = endpoints ?? HalyardLanEndpoints.Lan;

    // One family failing to search must not sink the other, and the merged stream ends with the last family,
    // not the first: TolerantMerge's two rules.
    public IObservable<DiscoveredConsole> Scan(TimeSpan window, CancellationToken cancellationToken)
        => TolerantMerge.Create(
            _endpoints.All
                .Select(profile => new HalyardLanDiscoveryService(window, profile, searchAddress: _endpoints.SearchAddress)
                    .Discover(cancellationToken))
                .ToList());
}
