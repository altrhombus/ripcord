using System.Net;
using System.Net.Sockets;
using System.Text;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// A window's SRCH is sent more than once (<see cref="HalyardSearchClient.SendsPerWindow"/>), so one lost datagram
/// doesn't read as a console that isn't there. The "console" here is a loopback socket that loses the first SRCH
/// on purpose and answers the next.
/// </summary>
public class SearchClientRepeatTests
{
    private const string Reply =
        "HTTP/1.1 620 Server Standby\r\nhost-id:SCRIPTED-PS5\r\nhost-type:PS5\r\nhost-name:Scripted PS5\r\n"
        + "host-request-port:997\r\nsystem-version:09000000\r\n\r\n";

    /// <summary>Reads SRCHes until <paramref name="answerFrom"/> of them have arrived, answering only that one.</summary>
    private static async Task<List<byte[]>> AnswerOnly(UdpClient console, int answerFrom, TimeSpan budget)
    {
        var heard = new List<byte[]>();
        using var cts = new CancellationTokenSource(budget);
        try
        {
            while (true)
            {
                UdpReceiveResult probe = await console.ReceiveAsync(cts.Token);
                heard.Add(probe.Buffer);
                if (heard.Count == answerFrom)
                {
                    await console.SendAsync(Encoding.ASCII.GetBytes(Reply), probe.RemoteEndPoint, cts.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return heard;
        }
    }

    [Fact]
    public async Task AProbeWhoseFirstSearchIsLostIsStillAnswered()
    {
        using var console = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)console.Client.LocalEndPoint!).Port;
        Task<List<byte[]>> heard = AnswerOnly(console, answerFrom: 2, TimeSpan.FromSeconds(3));

        var search = new HalyardSearchClient(
            HalyardDiscoveryProfile.Ps5 with { DiscoveryPort = port }, searchAddress: IPAddress.Loopback);
        HalyardSearchResult? result = await search.ProbeAsync(IPAddress.Loopback, TimeSpan.FromSeconds(1.5), CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(result.IsAwake);
        Assert.Equal("SCRIPTED-PS5", result.HostId);

        // It stopped repeating once answered: two SRCHes, identical.
        List<byte[]> probes = await heard;
        Assert.Equal(2, probes.Count);
        Assert.Equal(probes[0], probes[1]);
    }

    [Fact]
    public async Task ASilentConsoleHearsEveryRepeatAndTheProbeIsNull()
    {
        using var console = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)console.Client.LocalEndPoint!).Port;
        Task<List<byte[]>> heard = AnswerOnly(console, answerFrom: int.MaxValue, TimeSpan.FromSeconds(1.5));

        var search = new HalyardSearchClient(
            HalyardDiscoveryProfile.Ps5 with { DiscoveryPort = port }, searchAddress: IPAddress.Loopback);
        Assert.Null(await search.ProbeAsync(IPAddress.Loopback, TimeSpan.FromMilliseconds(600), CancellationToken.None));
        Assert.Equal(HalyardSearchClient.SendsPerWindow, (await heard).Count);
    }

    [Fact]
    public async Task AScanWhoseFirstSearchIsLostStillFindsTheConsole()
    {
        using var console = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)console.Client.LocalEndPoint!).Port;
        _ = AnswerOnly(console, answerFrom: 2, TimeSpan.FromSeconds(3));

        var search = new HalyardSearchClient(
            HalyardDiscoveryProfile.Ps5 with { DiscoveryPort = port }, searchAddress: IPAddress.Loopback);
        IReadOnlyList<HalyardSearchResult> found = await search.SearchAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.Equal("SCRIPTED-PS5", Assert.Single(found).HostId);
    }
}
