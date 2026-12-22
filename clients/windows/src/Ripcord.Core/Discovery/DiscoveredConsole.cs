using System.Net;

namespace Ripcord.Core.Discovery;

public enum DiscoveryTransport
{
    LanBroadcast,
    Mdns,
    WanRelay,
}

/// <param name="Id">The console's own stable identifier, where the transport supplies one.</param>
/// <param name="SystemVersion">
/// The firmware version the console reported, or null for a transport that does not carry it. Informational
/// only.
/// </param>
public sealed record DiscoveredConsole(
    string Id,
    string DisplayName,
    ConsolePlatform Platform,
    IPAddress IpAddress,
    bool IsAwake,
    DiscoveryTransport DiscoveryTransport,
    string? SystemVersion = null);
