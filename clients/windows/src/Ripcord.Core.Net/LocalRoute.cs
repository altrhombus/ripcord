using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ripcord.Core.Net;

/// <summary>Whether this machine has a network to send on at all.</summary>
public static class LocalRoute
{
    /// <summary>
    /// Whether the OS has a route off this machine: an interface that is up with an IPv4 gateway, and a UDP
    /// socket connected to a documentation address (RFC 5737, nothing is sent) that is given a real local
    /// address. Either alone says yes with the link down: a virtual adapter is up with no gateway behind it,
    /// and the connect can succeed bound to no address.
    /// </summary>
    public static bool Exists() => HasGateway() && RoutesOut();

    private static bool HasGateway()
    {
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (GatewayIPAddressInformation gateway in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily == AddressFamily.InterNetwork
                        && !gateway.Address.Equals(IPAddress.Any))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (NetworkInformationException)
        {
            // The table could not be read: let the socket decide.
            return true;
        }
    }

    private static bool RoutesOut()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(IPAddress.Parse("192.0.2.1"), 9);
            return probe.LocalEndPoint is IPEndPoint { Address: { } local }
                && !IPAddress.IsLoopback(local)
                && !local.Equals(IPAddress.Any);
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
