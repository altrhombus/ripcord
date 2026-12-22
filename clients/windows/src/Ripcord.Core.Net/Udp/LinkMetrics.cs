using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Ripcord.Core.Net.Udp;

/// <summary>Link measurements the console is told about in the launchSpec: round-trip time and MTU.</summary>
public static class LinkMetrics
{
    /// <summary>
    /// The MTU the vendor client declares on an ordinary 1500-byte Ethernet path, and the ceiling we keep: the
    /// console's behaviour above it is untested.
    /// </summary>
    public const int VendorMtu = 1454;

    /// <summary>
    /// Bytes of per-datagram overhead between the interface MTU and the MTU declared to the console.
    /// 1500 - 46 = 1454, the wire-confirmed vendor value (IPv4 header 20 + UDP 8 leaves 18 for the Takion framing).
    /// </summary>
    public const int MtuOverheadBytes = 46;

    /// <summary>
    /// Smallest MTU worth declaring. Keeps a nonsense value from an unusual adapter from reaching the console.
    /// </summary>
    public const int MinimumMtu = 576 - MtuOverheadBytes;

    /// <summary>
    /// The MTU to declare, given an interface MTU. Falls back to the vendor value when the interface reports
    /// nothing usable.
    /// </summary>
    public static int MtuToDeclare(int? interfaceMtu)
    {
        if (interfaceMtu is not int mtu || mtu <= 0)
        {
            return VendorMtu;
        }

        int usable = mtu - MtuOverheadBytes;

        // Clamped at the vendor value, so a jumbo-frame LAN does not advertise more. A VPN or PPPoE path reporting
        // less than 1500 is honoured.
        return Math.Clamp(usable, MinimumMtu, VendorMtu);
    }

    /// <summary>
    /// The round-trip time to declare from a set of samples: the minimum, which is the sample least contaminated
    /// by the console's own processing time. An empty set yields null, not 0.
    /// </summary>
    public static double? RoundTripToDeclare(IReadOnlyCollection<double> samplesMs)
    {
        if (samplesMs.Count == 0)
        {
            return null;
        }

        double min = double.MaxValue;
        foreach (double sample in samplesMs)
        {
            // Ignore non-finite and negative values.
            if (double.IsFinite(sample) && sample >= 0 && sample < min)
            {
                min = sample;
            }
        }

        return min is double.MaxValue ? null : min;
    }

    /// <summary>
    /// MTU of the interface that would be used to reach <paramref name="destination"/>, or null if it cannot be
    /// determined. Asks the OS routing table which local address it would use (connecting a UDP socket sends
    /// nothing) and matches that address to an adapter. This is the interface MTU, not a path MTU.
    /// </summary>
    public static int? InterfaceMtuTowards(IPAddress destination)
    {
        try
        {
            using var probe = new Socket(destination.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(destination, 9295); // no traffic: Connect on a UDP socket only sets the route
            if (probe.LocalEndPoint is not IPEndPoint local)
            {
                return null;
            }

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                IPInterfaceProperties properties = nic.GetIPProperties();
                bool matches = properties.UnicastAddresses.Any(a => a.Address.Equals(local.Address));
                if (!matches)
                {
                    continue;
                }

                int mtu = destination.AddressFamily == AddressFamily.InterNetworkV6
                    ? properties.GetIPv6Properties().Mtu
                    : properties.GetIPv4Properties().Mtu;

                return mtu > 0 ? mtu : null;
            }

            return null;
        }
        catch (Exception)
        {
            // Any failure means unknown, which the caller turns into the vendor default. Must never fail a connect.
            return null;
        }
    }
}
