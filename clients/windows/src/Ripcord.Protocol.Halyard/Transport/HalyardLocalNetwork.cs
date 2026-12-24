using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ripcord.Protocol.Halyard.Transport;

/// <summary>What this machine's interfaces and routes say about reaching a console.</summary>
public static class HalyardLocalNetwork
{
    /// <summary>The account route's control port. A required on-wire value.</summary>
    public const int Port = 9303;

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
