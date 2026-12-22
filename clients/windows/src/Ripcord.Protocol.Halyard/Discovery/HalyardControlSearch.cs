using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ripcord.Protocol.Halyard.Discovery;

/// <summary>
/// The RP "search" probe sent to the console's control port, 9295, before the TCP connect: a UDP <c>SRC3</c>
/// (PS4 uses <c>SRC2</c>), answered <c>RES3</c>/<c>RES2</c>. Registration and a session connect both send it
/// first, as the vendor does, and one probe serves the registration POST and the following <c>/sess/init</c>
/// alike.
///
/// <para>[X] Whether the console needs it. An awake console accepted TCP 9295 with no probe at all; whether a
/// resting or long-idle one refuses a cold connect is unconfirmed. A missing reply is not fatal; callers go on
/// to the TCP connect after a short settle regardless.</para>
///
/// <para>Sent from UDP 9295, as the vendor does, or from an ephemeral port when 9295 is taken. What earns a
/// reply is [X] (docs/protocol/ps5-local-discovery.md, "The arm probe's source port and timing").</para>
/// </summary>
public static class HalyardControlSearch
{
    /// <summary>The control/registration port (probe is UDP here; the session/registration HTTP is TCP here).</summary>
    public const int Port = 9295;

    private const int ReplyTimeoutMs = 2000;
    private const int SettleMs = 200;

    /// <summary>
    /// Send the search probe to <paramref name="host"/> (unicast + limited broadcast), wait briefly for the
    /// console's reply, then settle. <paramref name="ps5"/> selects SRC3/RES3 (PS5) vs SRC2/RES2 (PS4).
    /// Best-effort: never throws for a missing reply; only network-setup faults surface.
    /// </summary>
    public static Task ProbeAsync(string host, bool ps5, CancellationToken cancellationToken)
        => ProbeAsync(host, ps5, Port, Port, broadcast: true, cancellationToken);

    /// <summary>
    /// The probe to <paramref name="consolePort"/>, sent from <paramref name="localPort"/> (an ephemeral port if
    /// that one is taken or 0), and to the broadcast address only when <paramref name="broadcast"/>: a test's.
    /// </summary>
    internal static async Task ProbeAsync(
        string host, bool ps5, int consolePort, int localPort, bool broadcast, CancellationToken cancellationToken)
    {
        byte[] probe = Encoding.ASCII.GetBytes(ps5 ? "SRC3" : "SRC2");
        byte[] expect = Encoding.ASCII.GetBytes(ps5 ? "RES3" : "RES2");

        IPAddress consoleAddr;
        if (!IPAddress.TryParse(host, out consoleAddr!))
        {
            IPAddress[] resolved = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            consoleAddr = Array.Find(resolved, a => a.AddressFamily == AddressFamily.InterNetwork)
                          ?? (resolved.Length > 0 ? resolved[0] : IPAddress.Broadcast);
        }

        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        try
        {
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, localPort));
        }
        catch (SocketException) when (localPort != 0)
        {
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        }

        // The unicast copy also opens the flow a stateful firewall matches the console's reply against.
        await udp.SendAsync(probe, new IPEndPoint(consoleAddr, consolePort), cancellationToken).ConfigureAwait(false);
        if (broadcast)
        {
            try
            {
                await udp.SendAsync(probe, new IPEndPoint(IPAddress.Broadcast, consolePort), cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException) { /* broadcast may be blocked; the unicast probe is enough */ }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReplyTimeoutMs);
        try
        {
            while (true)
            {
                UdpReceiveResult r = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (r.Buffer.Length >= expect.Length && r.Buffer.AsSpan(0, expect.Length).SequenceEqual(expect))
                    break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // No reply within the window. Continue: sending the probe is what arms the console.
        }

        await Task.Delay(SettleMs, cancellationToken).ConfigureAwait(false);
    }
}
