using System.Net;
using System.Text;
using Ripcord.Core.Net.Udp;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Discovery;

/// <summary>
/// Wakes a console from rest mode over the LAN, with no cloud involvement (see
/// docs/protocol/ps5-local-discovery.md).
///
/// <para>
/// A <c>WAKEUP * HTTP/1.1</c> datagram is sent to the same UDP port as discovery (<see cref="DiscoveryPort"/>,
/// 9302), not the <c>host-request-port</c> the standby reply advertises. The only per-console value is the
/// credential, derived from the stored registration key
/// (<see cref="HalyardPairingRecord.TryGetWakeCredential"/>).
/// </para>
///
/// <para>
/// The console does not acknowledge the WAKEUP. The caller observes readiness with
/// <see cref="HalyardSearchClient"/>: a sleeping console answers SRCH with <c>620 Server Standby</c> and an
/// awake one with <c>200 Ok</c>.
/// </para>
/// </summary>
public sealed class HalyardWakeClient
{
    /// <summary>The PS5 discovery port, the default when no profile is supplied.</summary>
    public const int DiscoveryPort = HalyardSearchClient.DiscoveryPort;

    /// <summary>
    /// The PS5 wake source port. PS4 uses 987; both come from the profile. If the port is already bound the
    /// wake goes from an ephemeral one.
    /// </summary>
    public const int SourcePort = 9303;

    private readonly HalyardDiscoveryProfile _profile;
    private readonly IHalyardDiscoveryCodec _codec;

    /// <param name="profile">The family to wake; defaults to PS5.</param>
    /// <param name="codec">Builds the WAKEUP; defaults to the managed codec.</param>
    public HalyardWakeClient(HalyardDiscoveryProfile? profile = null, IHalyardDiscoveryCodec? codec = null)
    {
        _profile = profile ?? HalyardDiscoveryProfile.Ps5;
        _codec = codec ?? HalyardDiscoveryCodec.Managed;
    }

    /// <summary>
    /// Builds the exact WAKEUP payload for a console. The fields, their order and the value tokens are
    /// verbatim from a capture, including the single-letter values (<c>client-type:vr</c>, <c>model:w</c>,
    /// etc.), whose meaning is not derived. Lines are LF-terminated, not CRLF, unlike SRCH.
    /// </summary>
    public static byte[] BuildWakePayload(string credential, string protocolVersion = HalyardSearchClient.ProtocolVersion)
    {
        // \n per the capture. Do not change to \r\n.
        string payload =
            "WAKEUP * HTTP/1.1\n" +
            "client-type:vr\n" +
            "auth-type:R\n" +
            "model:w\n" +
            "app-type:r\n" +
            $"user-credential:{credential}\n" +
            $"device-discovery-protocol-version:{protocolVersion}\n";
        return Encoding.ASCII.GetBytes(payload);
    }

    /// <summary>
    /// Sends one WAKEUP to <paramref name="consoleAddress"/> using the credential from
    /// <paramref name="record"/>, and returns once it is sent. Throws if the record yields no wake credential.
    /// </summary>
    public async Task WakeAsync(IPAddress consoleAddress, HalyardPairingRecord record, CancellationToken cancellationToken)
    {
        byte[] payload = _codec.BuildWake(_profile, record)
            ?? throw new InvalidOperationException(
                "The pairing record's registration key is not a 32-bit hex value, so there is no wake credential. "
                + "Pair the console again.");
        var endpoint = new IPEndPoint(consoleAddress, _profile.DiscoveryPort);

        using UdpChannel udp = OpenWakeSocket();
        await udp.SendAsync(payload, endpoint, cancellationToken).ConfigureAwait(false);
    }

    private UdpChannel OpenWakeSocket()
    {
        try
        {
            return new UdpChannel(_profile.WakeSourcePort, enableBroadcast: false);
        }
        catch (System.Net.Sockets.SocketException)
        {
            return new UdpChannel(localPort: 0, enableBroadcast: false);
        }
    }
}
