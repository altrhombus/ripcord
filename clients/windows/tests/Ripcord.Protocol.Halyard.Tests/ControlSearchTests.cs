using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Ripcord.Protocol.Halyard.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The arm probe (<c>SRC3</c>/<c>SRC2</c>), against a loopback "console" that answers it. The source port is the
/// point: the console answers a probe from 9295, to 9295 (docs/protocol/ps5-local-discovery.md), so the probe
/// goes from the port it is asked to, and a reply ends the wait at once rather than after the whole window.
/// </summary>
public class ControlSearchTests
{
    private static (UdpClient Console, int Port) Console()
    {
        var console = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (console, ((IPEndPoint)console.Client.LocalEndPoint!).Port);
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task TheProbeGoesFromTheGivenPortAndAReplyEndsTheWait()
    {
        (UdpClient console, int port) = Console();
        using (console)
        {
            int from = FreeUdpPort();
            Task<UdpReceiveResult> heard = console.ReceiveAsync();
            var watch = Stopwatch.StartNew();
            Task probe = HalyardControlSearch.ProbeAsync("127.0.0.1", ps5: true, port, from, broadcast: false, CancellationToken.None);

            UdpReceiveResult srch = await heard.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("SRC3", Encoding.ASCII.GetString(srch.Buffer));
            Assert.Equal(from, srch.RemoteEndPoint.Port);
            await console.SendAsync(Convert.FromHexString("52455333010100"), srch.RemoteEndPoint);

            await probe.WaitAsync(TimeSpan.FromSeconds(5));
            // The 200 ms settle, not the 2 s reply window.
            Assert.InRange(watch.ElapsedMilliseconds, 150, 1500);
        }
    }

    [Fact]
    public async Task WithItsPortTakenTheProbeGoesFromAnother()
    {
        (UdpClient console, int port) = Console();
        using (console)
        using (var holder = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
        {
            int taken = ((IPEndPoint)holder.Client.LocalEndPoint!).Port;
            Task<UdpReceiveResult> heard = console.ReceiveAsync();
            Task probe = HalyardControlSearch.ProbeAsync("127.0.0.1", ps5: false, port, taken, broadcast: false, CancellationToken.None);

            UdpReceiveResult srch = await heard.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("SRC2", Encoding.ASCII.GetString(srch.Buffer));
            Assert.NotEqual(taken, srch.RemoteEndPoint.Port);
            await console.SendAsync(Encoding.ASCII.GetBytes("RES2"), srch.RemoteEndPoint);
            await probe.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
