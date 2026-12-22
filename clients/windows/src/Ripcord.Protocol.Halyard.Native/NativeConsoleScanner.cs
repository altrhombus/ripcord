using Ripcord.Core.Discovery;
using Ripcord.Core.Reactive;
using Ripcord.Presentation.Pairing;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Ripcord.Protocol.Halyard.Discovery;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// LAN discovery on the Rust engine: every family searched at once and merged, with the engine building each
/// SRCH and reading each reply.
///
/// <para>
/// Threading: each family's search runs on the thread pool, on .NET's sockets. Replies are published as they
/// arrive, one at a time, from whichever thread received them; the portable layer marshals. The engine calls
/// take no handle and make no callbacks.
/// </para>
/// </summary>
/// <param name="endpoints">Where the probes go: the LAN unless a test points them at scripted consoles.</param>
public sealed class NativeConsoleScanner(HalyardLanEndpoints? endpoints = null) : IConsoleScanner
{
    private readonly HalyardLanEndpoints _endpoints = endpoints ?? HalyardLanEndpoints.Lan;

    public IObservable<DiscoveredConsole> Scan(TimeSpan window, CancellationToken cancellationToken)
        => TolerantMerge.Create(
            _endpoints.All
                .Select(profile => new HalyardLanDiscoveryService(
                        window, profile, NativeDiscoveryCodec.Instance, _endpoints.SearchAddress)
                    .Discover(cancellationToken))
                .ToList());
}
