using System.Net;
using System.Net.Sockets;

namespace Ripcord.Core.Net;

/// <summary>Whether this machine has a network to send on at all.</summary>
public static class LocalRoute
{
    /// <summary>
    /// Whether the OS has a route off this machine. Asked by connecting a UDP socket to a documentation address
    /// (RFC 5737), which picks a route and sends nothing. The interface table is not asked: a virtual adapter
    /// is up with no network behind it.
    /// </summary>
    public static bool Exists()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(IPAddress.Parse("192.0.2.1"), 9);
            return probe.LocalEndPoint is IPEndPoint { Address: { } local } && !IPAddress.IsLoopback(local);
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
