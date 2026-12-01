using System.Net;
using System.Text;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Discovery;

/// <summary>
/// The bytes of LAN discovery and wake: the SRCH probe, the reading of a console's reply, and the WAKEUP
/// datagram. The sockets around them are <see cref="HalyardSearchClient"/>'s and <see cref="HalyardWakeClient"/>'s.
///
/// <para>
/// A seam because there are two implementations: <see cref="HalyardDiscoveryCodec.Managed"/>, the dotnet
/// client's own, and the Rust engine's, which <c>Ripcord.Protocol.Halyard.Native</c> supplies behind
/// <c>RIPCORD_ENGINE=rust</c>. The engine's C ABI leaves these sockets to the host on purpose (its discovery
/// calls build and parse datagrams only), so both implementations share the same socket handling and differ
/// only in what they put on the wire and how they read what comes back.
/// </para>
/// </summary>
public interface IHalyardDiscoveryCodec
{
    /// <summary>The SRCH datagram for a family.</summary>
    byte[] BuildSearch(HalyardDiscoveryProfile profile);

    /// <summary>A console's reply, or null for anything that is not one.</summary>
    HalyardSearchResult? ParseReply(ReadOnlySpan<byte> datagram, IPAddress source);

    /// <summary>The WAKEUP datagram for a pairing, or null when its registration key gives no wake credential.</summary>
    byte[]? BuildWake(HalyardDiscoveryProfile profile, HalyardPairingRecord record);
}

/// <summary>The dotnet client's own discovery codec.</summary>
public sealed class HalyardDiscoveryCodec : IHalyardDiscoveryCodec
{
    public static HalyardDiscoveryCodec Managed { get; } = new();

    private HalyardDiscoveryCodec()
    {
    }

    public byte[] BuildSearch(HalyardDiscoveryProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Encoding.ASCII.GetBytes(
            $"SRCH * HTTP/1.1\r\ndevice-discovery-protocol-version:{profile.ProtocolVersion}\r\n\r\n");
    }

    public HalyardSearchResult? ParseReply(ReadOnlySpan<byte> datagram, IPAddress source)
        => HalyardSearchClient.TryParse(datagram, source, out HalyardSearchResult? result) ? result : null;

    public byte[]? BuildWake(HalyardDiscoveryProfile profile, HalyardPairingRecord record)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(record);
        return record.TryGetWakeCredential(out string? credential)
            ? HalyardWakeClient.BuildWakePayload(credential!, profile.ProtocolVersion)
            : null;
    }
}
