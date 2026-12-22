namespace Ripcord.Core.Net.WebSockets;

/// <summary>
/// A text-message WebSocket: connect with headers, receive whole text messages one at a time, close. A seam so
/// the code that interprets messages can be tested against a scripted fake.
/// </summary>
public interface IWebSocketChannel : IAsyncDisposable
{
    /// <summary>
    /// Open the connection. <paramref name="headers"/> are sent on the upgrade request (e.g. authorization), and
    /// <paramref name="keepAliveInterval"/> sets how often a protocol-level ping is sent.
    /// </summary>
    Task ConnectAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        TimeSpan keepAliveInterval,
        CancellationToken cancellationToken);

    /// <summary>
    /// The next complete text message, or null when the peer has closed the connection. A message split across
    /// several WebSocket frames is reassembled first.
    /// </summary>
    Task<string?> ReceiveAsync(CancellationToken cancellationToken);
}
