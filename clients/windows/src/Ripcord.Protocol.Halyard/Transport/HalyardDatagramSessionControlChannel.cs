using System.Net;
using Ripcord.Protocol.Halyard.Common.Control;


namespace Ripcord.Protocol.Halyard.Transport;

/// <summary>
/// The session control plane over the account route's UDP 9303 transport. A console reached through the
/// account ("web"/no-PIN) route answers <c>/sess/init</c> and <c>/sess/ctrl</c> on the same 9303 association
/// that carried <c>/sess/rgst</c>, and refuses the PIN route's TCP 9295 with a generic 403.
///
/// <para>
/// The same shape as <see cref="HalyardTcpControlChannel"/>: a byte pipe plus the two <c>TryParse</c> loops.
/// HTTP and control-frame framing live in <see cref="SessResponse"/> and <see cref="HalyardCtrlMessage"/>.
/// </para>
///
/// <para>
/// One association, several connections. The console tears down each chunk connection once it has answered,
/// so <see cref="ConnectAsync"/> opens a new one over the existing prelude: <c>rgst</c>, <c>init</c> and
/// <c>ctrl</c> are three connections over one association, and the last stays open for the persistent binary
/// frames.
/// </para>
/// </summary>
public sealed class HalyardDatagramSessionControlChannel : IHalyardControlChannel
{
    private readonly HalyardDatagramControlChannel _channel;
    private readonly bool _ownsChannel;
    private readonly List<byte> _pending = [];
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private bool _connected;

    /// <param name="channel">
    /// The association to run on, usually one already established by the pairing or rendezvous flow.
    /// </param>
    /// <param name="ownsChannel">
    /// Whether disposing this disposes <paramref name="channel"/>. False when the caller established the
    /// association and still needs it.
    /// </param>
    public HalyardDatagramSessionControlChannel(
        HalyardDatagramControlChannel channel, bool ownsChannel = false)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _ownsChannel = ownsChannel;
    }

    /// <summary>
    /// Open a chunk connection for the next request. <paramref name="endpoint"/> is ignored: the association
    /// is already addressed at the console this channel was built for.
    /// </summary>
    public async Task ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        // Anything buffered belonged to the connection that just closed.
        _pending.Clear();

        await _channel.EstablishAsync(cancellationToken).ConfigureAwait(false);
        await _channel.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        _connected = true;
    }

    public async Task<SessResponse> SendRequestAsync(SessRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureConnected();

        await _channel.SendBytesAsync(request.Serialize(), cancellationToken).ConfigureAwait(false);

        while (true)
        {
            if (SessResponse.TryParse(_pending.ToArray(), out SessResponse? response, out int consumed)
                && response is not null)
            {
                _pending.RemoveRange(0, consumed);
                return response;
            }

            if (!await FillAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException(
                    "The console closed the control connection before answering the request.");
            }
        }
    }

    public async Task SendCtrlMessageAsync(HalyardCtrlMessage message, CancellationToken cancellationToken)
    {
        EnsureConnected();

        // The heartbeat replies run on their own task while the session reads; the lock keeps two senders from
        // interleaving a frame.
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _channel.SendBytesAsync(message.Serialize(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<HalyardCtrlMessage?> ReadCtrlMessageAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();

        while (true)
        {
            if (HalyardCtrlMessage.TryParse(_pending.ToArray(), out HalyardCtrlMessage message, out int consumed))
            {
                _pending.RemoveRange(0, consumed);
                return message;
            }

            // No deadline: the running control channel may be quiet for a while, and that is not a failure
            // (HalyardDatagramControlChannel.ReceiveBytesAsync says why).
            if (!await FillAsync(cancellationToken, Timeout.InfiniteTimeSpan).ConfigureAwait(false))
            {
                return null;   // the peer closed the connection
            }
        }
    }

    /// <summary>Returns false when the peer closed the connection instead of sending anything.</summary>
    private async Task<bool> FillAsync(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        byte[]? delta = await _channel.ReceiveBytesAsync(cancellationToken, timeout).ConfigureAwait(false);
        if (delta is null)
        {
            return false;
        }

        _pending.AddRange(delta);
        return true;
    }

    private void EnsureConnected()
    {
        if (!_connected)
        {
            throw new InvalidOperationException(
                "Control channel not connected — call ConnectAsync to open a chunk connection first.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Tell the console the session is over; on datagrams nothing says it implicitly. A console left
        // believing a session is live refuses to join any further cloud session until it is rebooted.
        if (_connected)
        {
            using var goodbye = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _channel.CloseConnectionAsync(goodbye.Token).ConfigureAwait(false);
            _connected = false;
        }

        _sendLock.Dispose();
        if (_ownsChannel)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
    }
}
