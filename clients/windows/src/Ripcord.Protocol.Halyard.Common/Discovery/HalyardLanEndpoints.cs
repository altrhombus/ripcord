using System.Net;

namespace Ripcord.Protocol.Halyard.Common.Discovery;

/// <summary>
/// Where LAN discovery and wake datagrams go: the address a SRCH is sent to, and each family's ports.
///
/// <para>
/// The app always uses <see cref="Lan"/>: the broadcast address and the vendor's ports. A test points them at
/// scripted consoles on loopback instead, which is how the managed and native implementations are held to the
/// same console without a datagram leaving the machine.
/// </para>
/// </summary>
/// <param name="SearchAddress">Where a SRCH goes. The LAN broadcast address; a resting console answers only that.</param>
public sealed record HalyardLanEndpoints(
    IPAddress SearchAddress,
    HalyardDiscoveryProfile Ps5,
    HalyardDiscoveryProfile Ps4)
{
    public static HalyardLanEndpoints Lan { get; } =
        new(IPAddress.Broadcast, HalyardDiscoveryProfile.Ps5, HalyardDiscoveryProfile.Ps4);

    /// <summary>Both families, PS5 first, as <see cref="HalyardDiscoveryProfile.All"/> orders them.</summary>
    public IReadOnlyList<HalyardDiscoveryProfile> All => [Ps5, Ps4];

    /// <summary>The family for a persisted platform name, as <see cref="HalyardDiscoveryProfile.ForPlatformName"/>.</summary>
    public HalyardDiscoveryProfile ForPlatformName(string? platform)
        => HalyardDiscoveryProfile.ForPlatformName(platform) == HalyardDiscoveryProfile.Ps4 ? Ps4 : Ps5;
}
