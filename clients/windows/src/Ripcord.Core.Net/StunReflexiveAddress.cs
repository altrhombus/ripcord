using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Ripcord.Core.Net;

/// <summary>A reflexive address, and what the NAT's behaviour was measured to be.</summary>
/// <param name="Reflexive">The address a peer must be told about.</param>
/// <param name="EndpointIndependent">
/// True when two different destinations saw the same mapping, so the address is usable by anyone. False when
/// they did not: a per-destination (symmetric) NAT, where no advertised address can work. Null when only one
/// server answered and there was nothing to compare.
/// </param>
public sealed record StunMapping(IPEndPoint Reflexive, bool? EndpointIndependent);

/// <summary>
/// Discovers this machine's reflexive (public) address for a given local UDP port, by asking a STUN server:
/// one RFC 5389 Binding Request, one <c>XOR-MAPPED-ADDRESS</c> back. A NAT maps per source port, so this binds
/// the caller's port, and the same port must then carry the real traffic. The servers are ordinary public STUN
/// servers, tried in order. There is no authentication, and a Binding Request carries a random transaction id
/// and nothing else.
/// </summary>
public static class StunReflexiveAddress
{
    private const int BindingRequest = 0x0001;
    private const int BindingResponse = 0x0101;
    private const uint MagicCookie = 0x2112A442;
    private const int AttrXorMappedAddress = 0x0020;
    private const int HeaderLength = 20;

    /// <summary>
    /// Public STUN servers, on different operators: the classification below needs two different addresses, and
    /// two names of one provider can resolve to the same host.
    /// </summary>
    private static readonly (string Host, int Port)[] Servers =
    [
        ("stun.l.google.com", 19302),
        ("stun.cloudflare.com", 3478),
        ("stun1.l.google.com", 19302),
    ];

    /// <summary>
    /// The same servers, for a client that runs its own STUN (the Rust engine). One list, so nothing reaches a
    /// server <c>PRIVACY.md</c> does not name.
    /// </summary>
    public static IReadOnlyList<(string Host, int Port)> ServerNames => Servers;

    /// <summary>
    /// <see cref="ServerNames"/>, resolved to IPv4 endpoints. A name that does not resolve is left out, so the
    /// list may be empty.
    /// </summary>
    public static async Task<IReadOnlyList<IPEndPoint>> ResolveServersAsync(CancellationToken cancellationToken)
    {
        var resolved = new List<IPEndPoint>();
        foreach ((string host, int port) in Servers)
        {
            try
            {
                IPAddress[] addresses = await Dns
                    .GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken)
                    .ConfigureAwait(false);
                if (addresses.FirstOrDefault() is { } address)
                {
                    resolved.Add(new IPEndPoint(address, port));
                }
            }
            catch (SocketException)
            {
                // Down or unknown: the others are asked.
            }
        }

        return resolved;
    }

    /// <summary>
    /// The reflexive endpoint for <paramref name="localPort"/>, or null when no server answered, which is a
    /// normal outcome and never an exception.
    /// </summary>
    public static async Task<StunMapping?> DiscoverAsync(
        int localPort, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Any, localPort));

        IPEndPoint? first = null;
        foreach ((string host, int port) in Servers)
        {
            IPEndPoint? mapped = await TryServerAsync(socket, host, port, timeout, cancellationToken)
                .ConfigureAwait(false);
            if (mapped is null)
            {
                continue;
            }

            if (first is null)
            {
                first = mapped;
                continue;
            }

            // Two answers from two destinations on one source port. The same mapping means it does not depend on the
            // destination; a different one means a per-destination NAT, where no advertised candidate can be reached.
            return new StunMapping(first, EndpointIndependent: first.Equals(mapped));
        }

        // One answer, or none. One is still worth having; we just cannot say how the NAT behaves.
        return first is null ? null : new StunMapping(first, EndpointIndependent: null);
    }

    private static async Task<IPEndPoint?> TryServerAsync(
        UdpClient socket, string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken)
                .ConfigureAwait(false);
            IPAddress? server = Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork);
            return server is null
                ? null
                : await QueryAsync(socket, new IPEndPoint(server, port), timeout, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Try the next server; none of these failures says anything about the others.
            return null;
        }
    }

    private static async Task<IPEndPoint?> QueryAsync(
        UdpClient socket, IPEndPoint server, TimeSpan timeout, CancellationToken cancellationToken)
    {
        byte[] transactionId = RandomNumberGenerator.GetBytes(12);
        var request = new byte[HeaderLength];
        BinaryPrimitives.WriteUInt16BigEndian(request, BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), 0); // no attributes
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), MagicCookie);
        transactionId.CopyTo(request, 8);

        await socket.SendAsync(request, server, cancellationToken).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                UdpReceiveResult result = await socket.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                if (TryParseMapped(result.Buffer, transactionId) is { } mapped)
                {
                    return mapped;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    internal static IPEndPoint? TryParseMapped(ReadOnlySpan<byte> message, ReadOnlySpan<byte> transactionId)
    {
        if (message.Length < HeaderLength
            || BinaryPrimitives.ReadUInt16BigEndian(message) != BindingResponse
            || BinaryPrimitives.ReadUInt32BigEndian(message[4..]) != MagicCookie
            || !message.Slice(8, 12).SequenceEqual(transactionId))
        {
            return null;
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(message[2..]);
        ReadOnlySpan<byte> attributes = message[HeaderLength..];
        if (length > attributes.Length)
        {
            return null;
        }

        attributes = attributes[..length];
        while (attributes.Length >= 4)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(attributes);
            int valueLength = BinaryPrimitives.ReadUInt16BigEndian(attributes[2..]);

            // Attributes are padded to a 4-byte boundary; the padding is not counted in the length.
            int padded = (valueLength + 3) & ~3;
            if (attributes.Length < 4 + padded)
            {
                return null;
            }

            ReadOnlySpan<byte> value = attributes.Slice(4, valueLength);
            if (type == AttrXorMappedAddress && valueLength >= 8 && value[1] == 0x01)
            {
                // Port and address are obscured with the magic cookie.
                ushort port = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(value[2..]) ^ (MagicCookie >> 16));
                uint address = BinaryPrimitives.ReadUInt32BigEndian(value[4..]) ^ MagicCookie;

                Span<byte> octets = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(octets, address);
                return new IPEndPoint(new IPAddress(octets), port);
            }

            attributes = attributes[(4 + padded)..];
        }

        return null;
    }
}
