using System.Buffers;
using System.Net.WebSockets;
using System.Text;

namespace Ripcord.Core.Net.WebSockets;

/// <summary>
/// The real <see cref="IWebSocketChannel"/> over <see cref="ClientWebSocket"/>: connect, reassemble text
/// messages, close. The keepalive is the framework's own: <see cref="ClientWebSocketOptions.KeepAliveInterval"/>
/// sends protocol ping frames on that cadence (the push service expects about 10 s), so there is no manual
/// ping loop.
/// </summary>
public sealed class ClientWebSocketChannel : IWebSocketChannel
{
    private readonly ClientWebSocket _socket = new();
    private bool _connected;

    public async Task ConnectAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        TimeSpan keepAliveInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(headers);

        foreach ((string name, string value) in headers)
        {
            // ClientWebSocket owns the Sec-WebSocket-* handshake and rejects this header in the collection, so a
            // required subprotocol is offered through AddSubProtocol.
            if (string.Equals(name, "Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
            {
                _socket.Options.AddSubProtocol(value);
            }
            else
            {
                _socket.Options.SetRequestHeader(name, value);
            }
        }

        if (keepAliveInterval > TimeSpan.Zero)
        {
            _socket.Options.KeepAliveInterval = keepAliveInterval;
        }

        await _socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        _connected = true;
    }

    public async Task<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (!_connected)
        {
            throw new InvalidOperationException("ReceiveAsync called before ConnectAsync.");
        }

        // Text messages here are a few KB of JSON but may still span frames.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var message = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                    // An abnormal close (the push service's app-code 4101 teardown lands here) is reported as
                    // end-of-stream, not thrown.
                    return null;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);

                if (result.EndOfMessage)
                {
                    // Binary frames are not expected here; skip one and wait for the next message.
                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        message.SetLength(0);
                        continue;
                    }

                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Best-effort clean close; the peer may already be gone. Disposal must not throw.
        }
        finally
        {
            _socket.Dispose();
        }
    }
}
