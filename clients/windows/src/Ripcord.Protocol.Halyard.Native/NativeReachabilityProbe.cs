using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using Ripcord.Protocol.Halyard.Common.Discovery;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// Reachability by SRCH probe on the Rust engine: the console's own family, the same one-second window and the
/// same answers as the managed <c>HalyardReachabilityProbe</c> (true awake, false standby, null silent), with
/// the engine building the probe and reading the reply. Safe to call from any thread, several at once.
/// </summary>
/// <param name="endpoints">Where the probe goes: the LAN unless a test points it at a scripted console.</param>
public sealed class NativeReachabilityProbe(HalyardLanEndpoints? endpoints = null) : IConsoleReachabilityProbe
{
    private static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(1);

    private readonly HalyardLanEndpoints _endpoints = endpoints ?? HalyardLanEndpoints.Lan;

    public async Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);
        if (!IPAddress.TryParse(console.Host, out IPAddress? address))
        {
            return null;
        }

        var search = new HalyardSearchClient(
            _endpoints.ForPlatformName(console.Platform), NativeDiscoveryCodec.Instance, _endpoints.SearchAddress);
        HalyardSearchResult? result = await search
            .ProbeAsync(address, ProbeWindow, cancellationToken)
            .ConfigureAwait(false);
        return result?.IsAwake;
    }
}
