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
/// The remote-play LAN discovery probe: a lightweight <c>SRCH * HTTP/1.1</c> broadcast on UDP 9302,
/// to which a console replies with its host-id, name, type, request-port and firmware version. Fully
/// specified from our own capture (docs/protocol/ps5-local-discovery.md). The probe/protocol-version
/// strings are required on-wire tokens.
/// </summary>
public sealed class HalyardSearchClient
{
    /// <summary>The PS5 discovery port and version — also the default when no profile is supplied.</summary>
    public const int DiscoveryPort = 9302;
    public const string ProtocolVersion = "00030010";

    private readonly HalyardDiscoveryProfile _profile;
    private readonly IHalyardDiscoveryCodec _codec;
    private readonly IPAddress _searchAddress;
    private readonly byte[] _searchProbe;

    /// <summary>Defaults to the PS5 profile; pass a PS4 profile to probe a PS4 (port 987 / version 00020020).</summary>
    /// <param name="codec">Who builds the probe and reads the replies: the managed codec unless the Rust engine's is passed.</param>
    /// <param name="searchAddress">Where the SRCH goes: the LAN broadcast address unless a test points it at loopback.</param>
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
    ///
    /// <para>
    /// A SRCH is one datagram, and one datagram can be lost: on Wi-Fi, and (seen 2026-12-16) over loopback, where a
    /// test's probe never reached a scripted console that counted the next one. Sent once, a lost SRCH reads as a
    /// console that isn't there, which the console list shows as offline and the wake flow takes as nothing to
    /// wake. A console answers every SRCH it hears, so a repeat costs one reply more at worst. A probe stops
    /// repeating at its first answer; a scan keeps on, since other consoles may still be answering.
    /// </para>
    /// </summary>
    internal const int SendsPerWindow = 3;

    private IPEndPoint SearchEndPoint => new(_searchAddress, _profile.DiscoveryPort);

    /// <summary>
    /// The SRCH's repeats, after the first: one every third of <paramref name="window"/> until
    /// <paramref name="cancellationToken"/> ends them. Best effort: a repeat that cannot be sent is left out, since
    /// the first went and the window's answer is still read.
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
    /// Probe for one known console by address and return its reply, or null if it does not answer within
    /// <paramref name="window"/>. Distinguishes "in standby" (a reply with
    /// <see cref="HalyardSearchResult.IsAwake"/> false) from "not answering" (null), which the wake flow
    /// depends on.
    ///
    /// <para>The SRCH is <b>broadcast</b>, then filtered to <paramref name="console"/>, because that is what
    /// the vendor client does: a <b>resting</b> console answered the broadcast SRCH in cap49, but a unicast
    /// SRCH got no reply from a sleeping console. Filtering by address keeps the single-console semantics on a
    /// LAN with several consoles.</para>
    ///
    /// <para><paramref name="localPort"/> sets the UDP source port. The wake path passes 9303 to match the
    /// vendor exactly (a sleeping console may be particular about it); the always-on status probe leaves it 0
    /// (ephemeral) so several rows can probe at once without fighting over one port.</para>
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
                // Only the console we asked about — a broadcast hears every console's reply, and on a busy LAN
                // another one's could otherwise be mistaken for ours.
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
    /// one is already taken — binding a fixed source port is best-effort fidelity, not a hard requirement, and
    /// must never make a probe throw.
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
    /// Broadcast a SRCH probe and collect console replies for <paramref name="window"/>.
    ///
    /// <para>
    /// <paramref name="onResult"/> is invoked the moment each <em>new</em> console answers, rather than only
    /// when the window closes, so a UI need not wait. The window still stays open for its full duration: a
    /// resting console can be slow to reply. Repeat replies from a console already seen do not re-report;
    /// consoles answer more than once.
    /// </para>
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
        // [V], wire-confirmed in cap49 (2026-08-03), a rest-mode capture.
        //
        // The logic keys only on 200: anything else is treated as not-awake, which is the conservative
        // reading and correct for the 620 case.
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
