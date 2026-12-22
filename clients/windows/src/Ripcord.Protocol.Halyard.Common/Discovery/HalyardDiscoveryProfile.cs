using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Discovery;

/// <summary>
/// The per-family LAN discovery/wake parameters. PS5 and PS4 speak the same SRCH/WAKEUP protocol on
/// different UDP ports and with different version tokens, wire-confirmed for both (see
/// docs/protocol/ps5-local-discovery.md, PS4-family section). The control-listener-arming probe (SRC3/SRC2)
/// is <c>HalyardControlSearch</c>'s.
/// </summary>
/// <param name="DiscoveryPort">UDP port SRCH and WAKEUP are sent to (PS5 = 9302, PS4 = 987).</param>
/// <param name="ProtocolVersion">The <c>device-discovery-protocol-version</c> token (PS5 = 00030010, PS4 =
/// 00020020), sent in both SRCH and WAKEUP.</param>
/// <param name="WakeSourcePort">Source port for the WAKEUP datagram (PS5 = 9303, PS4 = 987).</param>
/// <param name="WakeSearchSourcePort">Source port for the SRCH poll during a wake; 0 = ephemeral. PS5 uses
/// 9303; PS4 polls from an ephemeral port. The status probe is always ephemeral.</param>
/// <param name="HostType">
/// The <c>host-type</c> token a console of this family reports in its SRCH reply ("PS5"/"PS4"). A required
/// on-wire value; it attributes a reply to a family.
/// </param>
public sealed record HalyardDiscoveryProfile(
    int DiscoveryPort,
    string ProtocolVersion,
    int WakeSourcePort,
    int WakeSearchSourcePort,
    string HostType = "PS5")
{
    /// <summary>PS5: SRCH/WAKEUP on UDP 9302, version 00030010, both from source port 9303.</summary>
    public static readonly HalyardDiscoveryProfile Ps5 = new(9302, "00030010", 9303, 9303, "PS5");

    /// <summary>PS4: SRCH/WAKEUP on UDP 987, version 00020020; WAKEUP from 987, SRCH ephemeral.</summary>
    public static readonly HalyardDiscoveryProfile Ps4 = new(987, "00020020", 987, 0, "PS4");

    /// <summary>Both families, for a search across both.</summary>
    public static readonly IReadOnlyList<HalyardDiscoveryProfile> All = [Ps5, Ps4];

    public static HalyardDiscoveryProfile For(HalyardConsolePlatform platform)
        => platform == HalyardConsolePlatform.Ps4 ? Ps4 : Ps5;

    /// <summary>Selects by the persisted platform name (the <see cref="HalyardConsolePlatform"/> enum's
    /// <c>ToString</c>, e.g. "Ps4"/"Ps5"); an unknown or absent value defaults to PS5.</summary>
    public static HalyardDiscoveryProfile ForPlatformName(string? platform)
        => string.Equals(platform, nameof(HalyardConsolePlatform.Ps4), StringComparison.OrdinalIgnoreCase)
            ? Ps4 : Ps5;
}
