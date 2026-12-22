using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Discovery;

namespace Ripcord.Protocol.Halyard.Transport;

/// <summary>
/// The account ("web"/no-PIN) route's registration transport: the same HTTP request the PIN route sends,
/// carried over the UDP 9303 chunk framing instead of TCP 9295. A console reached through the cloud rendezvous
/// serves <c>rgst</c>, <c>init</c> and <c>ctrl</c> on 9303 and answers a TCP 9295 registration with
/// <c>HTTP 403 / RP-Application-Reason 80108bff</c>.
///
/// <para>
/// The prelude names both peers by the <c>localHashedId</c> each published in its signaling OFFER, so account
/// registration depends on the candidate exchange having happened, not only on holding the delivered seed.
/// </para>
/// </summary>
public sealed class HalyardDatagramRegistrationTransport : IHalyardRegistrationTransport, IAsyncDisposable
{
    /// <summary>The account route's control port. A required on-wire value.</summary>
    public const int Port = 9303;

    private readonly IPEndPoint _console;
    private readonly ReadOnlyMemory<byte> _localHashedId;
    private readonly ReadOnlyMemory<byte> _consoleHashedId;
    private readonly HalyardDatagramControlOptions _options;
    private readonly Func<IPEndPoint, IHalyardDatagramTransport> _transportFactory;
    private HalyardDatagramControlChannel? _channel;

    /// <param name="console">
    /// Where to reach the console: its OFFER's <c>LOCAL</c> candidate on a shared network, or its reflexive
    /// one otherwise.
    /// </param>
    /// <param name="transportFactory">
    /// Makes the socket. Defaults to a real one; a test supplies a scripted peer.
    /// </param>
    public HalyardDatagramRegistrationTransport(
        IPEndPoint console,
        ReadOnlyMemory<byte> localHashedId,
        ReadOnlyMemory<byte> consoleHashedId,
        HalyardDatagramControlOptions? options = null,
        Func<IPEndPoint, IHalyardDatagramTransport>? transportFactory = null)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _localHashedId = localHashedId;
        _consoleHashedId = consoleHashedId;
        _options = options ?? new HalyardDatagramControlOptions();
        _transportFactory = transportFactory ?? (endpoint => new HalyardUdpDatagramTransport(endpoint));
    }

    /// <summary>
    /// The association's channel, once <see cref="PrepareAsync"/> has run. Null before that. A connect reuses
    /// it: the console serves <c>/sess/init</c> and <c>/sess/ctrl</c> on the association that carried
    /// <c>/sess/rgst</c>.
    /// </summary>
    public HalyardDatagramControlChannel? Channel => _channel;

    /// <summary>
    /// Put our opening Init on the wire, so that when the console reacts to our ACCEPT it finds an association
    /// we opened and does not open its own. Does not wait for an answer.
    /// </summary>
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        _channel ??= new HalyardDatagramControlChannel(
            _transportFactory(_console), _console, _localHashedId, _consoleHashedId, _options);

        await _channel.BeginAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> ExchangeAsync(
        HalyardRegistrationRequest request, byte[] encryptedBody, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The HOST header is the client's own address, as on the TCP path; the console validates it as a
        // dotted quad. There is no connect to learn it from here, so ask the routing table.
        string clientIp = LocalAddressFor(_console.Address);
        byte[] requestBytes = HalyardRegistrationMessage.BuildRequest(request, clientIp, encryptedBody, request.RegistrationHmacBase64);

        // Already begun if the caller prepared us. Beginning again is harmless: the association opens once.
        await PrepareAsync(cancellationToken).ConfigureAwait(false);

        return await _channel!.ExchangeAsync(requestBytes, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether <paramref name="address"/> is on a network this machine is attached to, and so whether the
    /// console's <c>LOCAL</c> candidate can be reached directly. Compares against each interface's own IPv4
    /// mask, not against the private ranges.
    /// </summary>
    public static bool SharesSubnetWithLocalInterface(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        uint target = ToUInt32(address);
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (UnicastIPAddressInformation info in nic.GetIPProperties().UnicastAddresses)
            {
                if (info.Address.AddressFamily != AddressFamily.InterNetwork
                    || info.IPv4Mask is null)
                {
                    continue;
                }

                uint mask = ToUInt32(info.IPv4Mask);
                if (mask != 0 && (ToUInt32(info.Address) & mask) == (target & mask))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static uint ToUInt32(IPAddress address)
        => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    /// <summary>
    /// This PC's address on its default route: our LOCAL candidate when there is no console address to route
    /// toward (pairing with a console on another network). Asked by connecting a UDP socket to a documentation
    /// address (RFC 5737), which picks the route and sends nothing.
    /// </summary>
    public static string DefaultRouteAddress() => LocalAddressFor(IPAddress.Parse("192.0.2.1"));

    /// <summary>
    /// Which of this machine's addresses would be used to reach <paramref name="console"/>. Connecting a UDP
    /// socket sends nothing; it makes the OS pick the interface it would route from. Falls back to loopback,
    /// which fails visibly at the console.
    /// </summary>
    public static string LocalAddressFor(IPAddress console)
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(console, Port);
            IPAddress? local = (probe.LocalEndPoint as IPEndPoint)?.Address;
            if (local is not null && local.IsIPv4MappedToIPv6)
            {
                local = local.MapToIPv4();
            }

            return local?.ToString() ?? IPAddress.Loopback.ToString();
        }
        catch (SocketException)
        {
            return IPAddress.Loopback.ToString();
        }
    }
}
