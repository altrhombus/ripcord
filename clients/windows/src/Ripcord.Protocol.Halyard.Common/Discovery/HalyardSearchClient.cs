using System.Net;
using System.Text;
using Ripcord.Core.Net.Udp;

namespace Ripcord.Protocol.Halyard.Common.Discovery;

/// <summary>A console's reply to the SRCH probe (docs/protocol/ps5-local-discovery.md).</summary>
public sealed record HalyardSearchResult(
    string HostId,
    string HostType,
    string HostName,
    int RequestPort,
    string SystemVersion,
    IPAddress Address,
    bool IsAwake);

/// <summary>
/// The remote-play LAN discovery probe: a <c>SRCH * HTTP/1.1</c> broadcast on UDP 9302, to which a console
/// replies with its host-id, name, type, request-port and firmware version
/// (docs/protocol/ps5-local-discovery.md). The probe and protocol-version strings are required on-wire tokens.
/// </summary>
public sealed class HalyardSearchClient
{
    /// <summary>The PS5 discovery port and version, the default when no profile is supplied.</summary>
    public const int DiscoveryPort = 9302;
    public const string ProtocolVersion = "00030010";

    private readonly HalyardDiscoveryProfile _profile;
    private readonly IHalyardDiscoveryCodec _codec;
    private readonly IPAddress _searchAddress;
    private readonly byte[] _searchProbe;

    /// <param name="profile">The family to probe; defaults to PS5.</param>
    /// <param name="codec">Builds the probe and reads the replies; defaults to the managed codec.</param>
    /// <param name="searchAddress">Where the SRCH goes; defaults to the LAN broadcast address.</param>
    public HalyardSearchClient(
        HalyardDiscoveryProfile? profile = null, IHalyardDiscoveryCodec? codec = null, IPAddress? searchAddress = null)
    {
        _profile = profile ?? HalyardDiscoveryProfile.Ps5;
        _codec = codec ?? HalyardDiscoveryCodec.Managed;
        _searchAddress = searchAddress ?? IPAddress.Broadcast;
        _searchProbe = _codec.BuildSearch(_profile);
    }

    /// <summary>
    /// How many times one window sends its SRCH: at its start, then a third and two thirds of the way through.
    /// A single lost datagram would otherwise read as a console that is not there. A probe stops repeating at
    /// its first answer; a scan keeps on.
    /// </summary>
    internal const int SendsPerWindow = 3;

    private IPEndPoint SearchEndPoint => new(_searchAddress, _profile.DiscoveryPort);

    /// <summary>
    /// The SRCH's repeats, after the first: one every third of <paramref name="window"/> until
    /// <paramref name="cancellationToken"/> ends them. Best effort: a failed send is skipped.
    /// </summary>
    private async Task RepeatSearchAsync(UdpChannel udp, TimeSpan window, CancellationToken cancellationToken)
    {
        TimeSpan gap = window / SendsPerWindow;
        try
        {
            for (int sent = 1; sent < SendsPerWindow; sent++)
            {
                await Task.Delay(gap, cancellationToken).ConfigureAwait(false);
                await udp.SendAsync(_searchProbe, SearchEndPoint, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // the window ended, or the answer came
        }
        catch (System.Net.Sockets.SocketException)
        {
            // a repeat is best effort
        }
    }

    /// <summary>
    /// Probes for one known console by address and returns its reply, or null if it does not answer within
    /// <paramref name="window"/>. A reply with <see cref="HalyardSearchResult.IsAwake"/> false means standby;
    /// null means not answering.
    ///
    /// <para>The SRCH is broadcast, then filtered to <paramref name="console"/>: a resting console answers a
    /// broadcast SRCH but not a unicast one.</para>
    ///
    /// <para><paramref name="localPort"/> sets the UDP source port, falling back to ephemeral if it is taken.
    /// The wake path passes 9303; the status probe leaves it 0 (ephemeral) so several probes can run at
    /// once.</para>
    /// </summary>
    public async Task<HalyardSearchResult?> ProbeAsync(
        IPAddress console, TimeSpan window, CancellationToken cancellationToken, int localPort = 0)
    {
        using var udp = OpenProbeSocket(localPort);
        await udp.SendAsync(_searchProbe, SearchEndPoint, cancellationToken).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(window);
        Task repeats = RepeatSearchAsync(udp, window, cts.Token);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var received = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                // A broadcast hears every console's reply; keep only the one we asked about.
                if (received.RemoteEndPoint.Address.Equals(console)
                    && _codec.ParseReply(received.Buffer, received.RemoteEndPoint.Address) is { } result)
                {
                    return result;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // window elapsed with no reply from this console
        }
        finally
        {
            // The repeats send on the socket, so they end before it is disposed.
            await cts.CancelAsync().ConfigureAwait(false);
            await repeats.ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// A broadcast-capable socket on <paramref name="localPort"/>, falling back to an ephemeral port if that
    /// one is already taken.
    /// </summary>
    private static UdpChannel OpenProbeSocket(int localPort)
    {
        if (localPort == 0)
        {
            return new UdpChannel(localPort: 0, enableBroadcast: true);
        }

        try
        {
            return new UdpChannel(localPort, enableBroadcast: true);
        }
        catch (System.Net.Sockets.SocketException)
        {
            return new UdpChannel(localPort: 0, enableBroadcast: true);
        }
    }

    /// <summary>
    /// Broadcasts a SRCH probe and collects console replies for the whole of <paramref name="window"/>.
    /// <paramref name="onResult"/> is invoked once per console, as soon as it first answers.
    /// </summary>
    public async Task<IReadOnlyList<HalyardSearchResult>> SearchAsync(
        TimeSpan window, CancellationToken cancellationToken, IProgress<HalyardSearchResult>? onResult = null)
    {
        using var udp = new UdpChannel(localPort: 0, enableBroadcast: true);
        await udp.SendAsync(_searchProbe, SearchEndPoint, cancellationToken).ConfigureAwait(false);

        var results = new Dictionary<string, HalyardSearchResult>(StringComparer.OrdinalIgnoreCase);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(window);
        Task repeats = RepeatSearchAsync(udp, window, cts.Token);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var received = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (_codec.ParseReply(received.Buffer, received.RemoteEndPoint.Address) is { } result)
                {
                    bool isNew = !results.ContainsKey(result!.HostId);
                    results[result!.HostId] = result;
                    if (isNew)
                    {
                        onResult?.Report(result);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // window elapsed
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            await repeats.ConfigureAwait(false);
        }

        return [.. results.Values];
    }

    internal static bool TryParse(ReadOnlySpan<byte> datagram, IPAddress source, out HalyardSearchResult? result)
    {
        result = null;
        string text = Encoding.ASCII.GetString(datagram);
        string[] lines = text.Split('\n');
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/1.1", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Power state comes from the status line: `200 Ok` = awake, `620 Server Standby` = asleep. Both are
        // [V]. Anything but 200 is treated as not awake.
        string[] statusParts = lines[0].Split(' ', 3);
        bool isAwake = statusParts.Length >= 2 && statusParts[1] == "200";

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                fields[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        if (!fields.TryGetValue("host-id", out var hostId))
        {
            return false;
        }

        _ = int.TryParse(fields.GetValueOrDefault("host-request-port"), out int requestPort);
        result = new HalyardSearchResult(
            hostId,
            fields.GetValueOrDefault("host-type", "PS5"),
            fields.GetValueOrDefault("host-name", string.Empty),
            requestPort,
            fields.GetValueOrDefault("system-version", string.Empty),
            source,
            isAwake);
        return true;
    }
}
