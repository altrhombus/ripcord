using System.Net;
using System.Security.Cryptography;
using System.Text;
using Ripcord.Core.Net.Udp;
using Ripcord.Protocol.Halyard.Common.Control;

namespace Ripcord.Protocol.Halyard.Transport;

/// <summary>The datagrams this channel needs to send and receive, as a seam a test can script.</summary>
public interface IHalyardDatagramTransport : IDisposable
{
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken);

    /// <summary>The next datagram from the peer. Should throw on timeout rather than returning empty.</summary>
    ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>A real UDP socket, addressed at one console endpoint.</summary>
public sealed class HalyardUdpDatagramTransport : IHalyardDatagramTransport
{
    private readonly UdpChannel _channel;
    private readonly IPEndPoint _remote;
    private readonly bool _ownsChannel;

    /// <param name="localPort">
    /// 0 for an ephemeral port. The account route advertises whichever port it binds as its signaling
    /// candidate, so the caller usually chooses one and advertises the same value.
    /// </param>
    public HalyardUdpDatagramTransport(IPEndPoint remote, int localPort = 0)
    {
        _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        _channel = new UdpChannel(localPort);
        _ownsChannel = true;
    }

    /// <summary>
    /// Run over a socket somebody else owns, and never dispose it. The A/V leg needs this: its socket must
    /// exist before the candidate exchange, because the port it binds is what gets advertised, and the same
    /// socket then carries the prelude and every Takion datagram.
    /// </summary>
    public HalyardUdpDatagramTransport(UdpChannel channel, IPEndPoint remote)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        _ownsChannel = false;
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
        => await _channel.SendAsync(datagram, _remote, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The next datagram from the console. Anything from another address is dropped: on the account route this
    /// socket sits on a hole-punched public port, and an injected close must not end the session. The address
    /// only, not the port: whether the console's NAT can answer from a remapped port is unchecked [X].
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken)
    {
        IPAddress expected = _remote.Address.MapToIPv6();
        while (true)
        {
            var result = await _channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (result.RemoteEndPoint.Address.MapToIPv6().Equals(expected))
            {
                return result.Buffer;
            }
        }
    }

    public void Dispose()
    {
        if (_ownsChannel)
        {
            _channel.Dispose();
        }
    }
}

/// <summary>Tunables for one account-route control exchange.</summary>
public sealed class HalyardDatagramControlOptions
{
    /// <summary>How long to wait for any single datagram before re-sending or giving up.</summary>
    public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long to keep trying at each stage. On a WAN path the prelude doubles as the hole-punch, and early
    /// probes are expected to be dropped.
    /// </summary>
    public TimeSpan StageTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long to listen before opening the prelude ourselves. Zero by default: we initiate, as the vendor
    /// client does. Waiting first puts us in the responder role, and the console then never opens a chunk
    /// connection. The association handles either role.
    /// </summary>
    public TimeSpan ListenBeforeOpening { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// How the hello we send addresses the console. Defaults to the shape the vendor client sends.
    /// <see cref="HalyardControlAddressing.PeerAddressOnly"/> is matched on the peer address instead.
    /// </summary>
    public HalyardControlAddressing HelloAddressing { get; init; } = HalyardControlAddressing.PortPair;

    /// <summary>Optional progress sink, for the harness.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// Drives a <see cref="HalyardControlAssociation"/> over a real socket. This class holds no protocol knowledge:
/// it pumps datagrams in, puts whatever the association returns on the wire, and waits for the events a caller
/// asked for. Protocol decisions belong in the association, which has no I/O.
/// </summary>
public sealed class HalyardDatagramControlChannel : IAsyncDisposable
{
    private readonly IHalyardDatagramTransport _transport;
    private readonly HalyardControlAssociation _association;
    private readonly HalyardDatagramControlOptions _options;

    /// <param name="peer">
    /// The console endpoint this channel sends to. The prelude's echo reflects the peer's own address and port
    /// to it, so the channel has to be told them.
    /// </param>
    public HalyardDatagramControlChannel(
        IHalyardDatagramTransport transport,
        IPEndPoint peer,
        ReadOnlyMemory<byte> localHashedId,
        ReadOnlyMemory<byte> consoleHashedId,
        HalyardDatagramControlOptions? options = null,
        Func<int, byte[]>? random = null)
    {
        ArgumentNullException.ThrowIfNull(peer);

        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _options = options ?? new HalyardDatagramControlOptions();
        _association = new HalyardControlAssociation(
            localHashedId,
            consoleHashedId,
            peer.Address.MapToIPv4().GetAddressBytes(),
            (ushort)peer.Port,
            random ?? RandomNumberGenerator.GetBytes);
    }

    /// <summary>How far the association has got, for a caller that reports progress.</summary>
    public HalyardControlPhase Phase => _association.Phase;

    /// <summary>
    /// Establish the association, open a connection, send <paramref name="httpRequest"/> and return the reply.
    /// </summary>
    public async Task<byte[]> ExchangeAsync(ReadOnlyMemory<byte> httpRequest, CancellationToken cancellationToken)
    {
        await EstablishAsync(cancellationToken).ConfigureAwait(false);
        await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await ApplyAsync(_association.Send(httpRequest), cancellationToken).ConfigureAwait(false);
        Log($"request sent ({httpRequest.Length} bytes of HTTP)");

        return await ReadResponseAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Put our opening Init on the wire and return, without waiting for an answer. It has to go out after our
    /// OFFER and before our ACCEPT: the console cannot answer a prelude until signaling has told it our
    /// candidate, and it opens an association of its own the moment our ACCEPT arrives.
    /// </summary>
    public Task BeginAsync(CancellationToken cancellationToken)
    {
        return ApplyAsync(_association.Open(), cancellationToken);
    }

    /// <summary>
    /// Complete the prelude, in whichever role the peer leaves us: we open it ourselves and answer anything
    /// the peer opens. On a WAN path the client must punch out first; on a shared LAN the console opens it as
    /// soon as signaling has handed it our candidate.
    /// </summary>
    public async Task EstablishAsync(CancellationToken cancellationToken)
    {
        if (_options.ListenBeforeOpening <= TimeSpan.Zero
            || !await ListenForPeerAsync(cancellationToken).ConfigureAwait(false))
        {
            await ApplyAsync(_association.Open(), cancellationToken).ConfigureAwait(false);
        }

        await PumpUntilAsync(
            () => _association.Phase is not (HalyardControlPhase.Idle or HalyardControlPhase.Handshaking),
            onQuiet: () => _association.Retry(),
            "The console did not complete the control prelude. On a LAN this normally means 9303 is "
            + "unreachable; the account route also requires that the candidate exchange has completed, since "
            + "the prelude names both peers by their signaling id.",
            cancellationToken).ConfigureAwait(false);

        Log("prelude established");
    }

    /// <summary>
    /// Wait briefly for the peer to open the association. Returns true when something arrived and was fed to
    /// the state machine, which for an Init makes us the responder.
    /// </summary>
    private async Task<bool> ListenForPeerAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var listen = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            listen.CancelAfter(_options.ListenBeforeOpening);

            ReadOnlyMemory<byte> datagram = await _transport.ReceiveAsync(listen.Token).ConfigureAwait(false);
            Log("the console opened the prelude; answering");
            await ApplyAsync(_association.OnDatagram(datagram.Span), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>
    /// Open a chunk-layer connection, or accept the one the peer opens. A session needs several: the console
    /// closes each connection once it has answered, and <c>rgst</c>, <c>init</c> and <c>ctrl</c> run as three
    /// connections over a single prelude. Establishing the association first is idempotent, so a caller may
    /// call this again.
    /// </summary>
    public async Task OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await ApplyAsync(
            _association.OpenConnection(_options.HelloAddressing), cancellationToken).ConfigureAwait(false);
        Log($"hello sent, addressed {_options.HelloAddressing}");

        // Re-sent while we wait: the console can leave the first hello unanswered.
        // Wait for Connected specifically, not merely "left Established". The peer's teardown of the previous
        // connection can arrive after the next hello has gone out, and that Closed is not the end of the wait.
        await PumpUntilAsync(
            () => _association.Phase is HalyardControlPhase.Connected,
            onQuiet: () => _association.ReopenConnection(),
            "The console did not open a control connection.",
            cancellationToken).ConfigureAwait(false);

        Log("connection open");
    }

    /// <summary>
    /// End the open connection politely, so the console stops considering the session live. Best-effort: a
    /// teardown must not throw, so every failure is swallowed.
    /// </summary>
    public async Task CloseConnectionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ApplyAsync(_association.CloseConnection(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // never let the goodbye hold up teardown
        }
    }

    /// <summary>
    /// Send raw bytes on the open connection. The transport is a byte stream from a caller's point of view;
    /// how it is cut into chunks is this layer's business.
    /// </summary>
    public Task SendBytesAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        => ApplyAsync(_association.Send(payload), cancellationToken);

    /// <summary>
    /// Wait for the next bytes to arrive on the open connection, or null when the peer closes it. Returns
    /// deltas: it takes what the association has accumulated and clears it, leaving reassembly to the caller.
    /// For a whole HTTP response use <see cref="ExchangeAsync"/>.
    ///
    /// <para>
    /// <paramref name="timeout"/> is how long to wait before giving up with <see cref="TimeoutException"/>:
    /// the stage timeout by default. <see cref="Timeout.InfiniteTimeSpan"/> waits until the peer closes or the
    /// token is cancelled, which is what a running control channel needs: silence there is not a failure, and
    /// a deadline would stop its keep-alive loop answering heartbeats.
    /// </para>
    /// </summary>
    public async Task<byte[]?> ReceiveBytesAsync(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        byte[]? delta = null;
        bool closed = false;

        await PumpUntilAsync(
            () => delta is not null || closed,
            onQuiet: null,
            "The console sent nothing on the control connection.",
            cancellationToken,
            stageTimeout: timeout,
            observe: raised =>
            {
                switch (raised)
                {
                    case HalyardControlEvent.DataReceived data:
                        delta = data.Payload;
                        _association.ClearInbound();
                        break;
                    case HalyardControlEvent.PeerClosed:
                        closed = true;
                        break;
                }
            }).ConfigureAwait(false);

        return delta;
    }

    private async Task<byte[]> ReadResponseAsync(CancellationToken cancellationToken)
    {
        byte[]? complete = null;

        await PumpUntilAsync(
            () => complete is not null || _association.Phase == HalyardControlPhase.Closed,
            onQuiet: null,
            "The console did not answer the request.",
            cancellationToken,
            raised =>
            {
                if (raised is HalyardControlEvent.DataReceived data && IsCompleteHttpMessage(data.Payload))
                {
                    complete = data.Payload;
                }
            }).ConfigureAwait(false);

        if (complete is null)
        {
            throw new InvalidDataException("The console closed the connection before answering.");
        }

        Log($"response complete ({complete.Length} bytes)");
        _association.ClearInbound();
        return complete;
    }

    /// <summary>
    /// Pump datagrams until <paramref name="done"/>, re-sending via <paramref name="onQuiet"/> when nothing
    /// arrives within one receive timeout.
    /// </summary>
    private async Task PumpUntilAsync(
        Func<bool> done,
        Func<HalyardControlAction>? onQuiet,
        string timeoutMessage,
        CancellationToken cancellationToken,
        Action<HalyardControlEvent>? observe = null,
        TimeSpan? stageTimeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(stageTimeout ?? _options.StageTimeout);

        while (!done())
        {
            if (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException(timeoutMessage);
            }

            ReadOnlyMemory<byte> datagram;
            try
            {
                using var receive = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                receive.CancelAfter(_options.ReceiveTimeout);
                datagram = await _transport.ReceiveAsync(receive.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Quiet for one receive window. Normal during a hole-punch, so re-send and keep waiting.
                if (onQuiet is not null)
                {
                    await ApplyAsync(onQuiet(), cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            HalyardControlAction action = _association.OnDatagram(datagram.Span);

            foreach (HalyardControlEvent raised in action.Events)
            {
                // Log every event, including what the association ignored, so a stall is not silent.
                Log(raised is HalyardControlEvent.Unhandled unhandled
                    ? $"ignored a datagram: {unhandled.Reason} ({unhandled.Datagram.Length} bytes)"
                    : raised.GetType().Name);

                observe?.Invoke(raised);
            }

            await ApplyAsync(action, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ApplyAsync(HalyardControlAction action, CancellationToken cancellationToken)
    {
        foreach (byte[] datagram in action.Send)
        {
            await _transport.SendAsync(datagram, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether an HTTP message is complete, judged by <c>Content-Length</c> against what follows the header
    /// terminator. A datagram boundary is not a message boundary.
    /// </summary>
    private static bool IsCompleteHttpMessage(ReadOnlySpan<byte> message)
    {
        string text = Encoding.ASCII.GetString(message);
        int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0)
        {
            return false;
        }

        int bodyLength = message.Length - (headerEnd + 4);
        foreach (string line in text[..headerEnd].Split("\r\n"))
        {
            int colon = line.IndexOf(':');
            if (colon > 0
                && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[(colon + 1)..].Trim(), out int declared))
            {
                return bodyLength >= declared;
            }
        }

        return true;
    }

    private void Log(string message) => _options.Log?.Invoke(message);

    public ValueTask DisposeAsync()
    {
        _transport.Dispose();
        return ValueTask.CompletedTask;
    }
}
