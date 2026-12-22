using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using Ripcord.Protocol.Halyard.Common.Discovery;

namespace Ripcord.Presentation.Halyard.Consoles;

/// <summary>
/// Reachability by SRCH probe, on the console's own family port and protocol version: a PS4 answers on UDP 987
/// with <c>device-discovery-protocol-version:00020020</c>, a PS5 on 9302 with <c>00030010</c>. The profile is
/// resolved per console, so a mixed PS4/PS5 list works.
/// </summary>
/// <param name="endpoints">Where the probe goes: the LAN unless a test points it at a scripted console.</param>
public sealed class HalyardReachabilityProbe(HalyardLanEndpoints? endpoints = null) : IConsoleReachabilityProbe
{
    private readonly HalyardLanEndpoints _endpoints = endpoints ?? HalyardLanEndpoints.Lan;

    /// <summary>How long to wait for an answer.</summary>
    private static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(1);

    public async Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);

        // A stored host that will not parse is reported as no reply, not thrown.
        if (!IPAddress.TryParse(console.Host, out IPAddress? address))
        {
            return null;
        }

        var search = new HalyardSearchClient(
            _endpoints.ForPlatformName(console.Platform), searchAddress: _endpoints.SearchAddress);
        HalyardSearchResult? result = await search
            .ProbeAsync(address, ProbeWindow, cancellationToken)
            .ConfigureAwait(false);

        // null = no reply at all; otherwise 200 (awake) vs 620 (standby).
        return result?.IsAwake;
    }
}
