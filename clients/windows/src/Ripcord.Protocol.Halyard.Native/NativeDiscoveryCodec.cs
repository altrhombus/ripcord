using System.Net;
using System.Text;
using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Discovery;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// Discovery's bytes from the Rust engine: <c>ripcord_discovery_probe</c>, <c>ripcord_discovery_parse</c> and
/// <c>ripcord_wake_payload</c>. The sockets stay .NET's (<see cref="HalyardSearchClient"/>,
/// <see cref="HalyardWakeClient"/>), as the engine's ABI intends for discovery: its calls build and read
/// datagrams and own nothing.
///
/// <para>
/// <b>Threading and lifetime.</b> None of the three calls takes a handle or a callback, so they are safe from any
/// thread at once and there is nothing to free. A call the engine refuses is null here, never an exception; a
/// failure to load the library at all is the composition root's to notice first (<see cref="NativeEngine"/>).
/// </para>
///
/// <para>
/// Where it reads differently from the managed codec, it is the engine's rule that holds
/// (engine/README.md, "Discovery, wake and /sess"): a reply is awake on an exact <c>200</c> token with any
/// trailing CR stripped, and a non-ASCII host name is kept as UTF-8. <c>ParityTests</c> pins both.
/// </para>
/// </summary>
public sealed unsafe class NativeDiscoveryCodec : IHalyardDiscoveryCodec
{
    public static NativeDiscoveryCodec Instance { get; } = new();

    private NativeDiscoveryCodec()
    {
    }

    private static bool IsPs5(HalyardDiscoveryProfile profile)
        => !string.Equals(profile.HostType, HalyardDiscoveryProfile.Ps4.HostType, StringComparison.OrdinalIgnoreCase);

    public byte[] BuildSearch(HalyardDiscoveryProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Search(IsPs5(profile), out _);
    }

    /// <summary>The engine's SRCH probe for a family, and the port it says the probe goes to.</summary>
    internal static byte[] Search(bool isPs5, out int port)
    {
        Span<byte> buffer = stackalloc byte[256];
        nuint length;
        ushort enginePort;
        fixed (byte* b = buffer)
        {
            RipcordStatus status = NativeMethods.ripcord_discovery_probe(isPs5, b, (nuint)buffer.Length, &length, &enginePort);
            if (status != RipcordStatus.Ok)
            {
                throw new InvalidOperationException($"the engine would not build a SRCH probe: {status}");
            }
        }

        port = enginePort;
        return buffer[..(int)length].ToArray();
    }

    public HalyardSearchResult? ParseReply(ReadOnlySpan<byte> datagram, IPAddress source)
    {
        ArgumentNullException.ThrowIfNull(source);
        RipcordDiscoveredConsole console;
        fixed (byte* d = datagram)
        {
            if (NativeMethods.ripcord_discovery_parse(d, (nuint)datagram.Length, &console) != RipcordStatus.Ok)
            {
                return null;
            }
        }

        return new HalyardSearchResult(
            Text(console.host_id, 64),
            Text(console.host_type, 16),
            Text(console.host_name, 128),
            console.request_port,
            Text(console.system_version, 32),
            source,
            console.is_awake);
    }

    public byte[]? BuildWake(HalyardDiscoveryProfile profile, HalyardPairingRecord record)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(record);
        return Wake(IsPs5(profile), record.RegistrationKey, out _, out _);
    }

    /// <summary>
    /// The engine's WAKEUP for a registration key, with the port it goes to and the source port it should be
    /// sent from; null when the key gives no wake credential.
    /// </summary>
    internal static byte[]? Wake(bool isPs5, ReadOnlySpan<byte> registrationKey, out int port, out int sourcePort)
    {
        Span<byte> buffer = stackalloc byte[512];
        nuint length;
        ushort enginePort, engineSource;
        RipcordStatus status;
        fixed (byte* k = registrationKey)
        fixed (byte* b = buffer)
        {
            status = NativeMethods.ripcord_wake_payload(
                isPs5, k, (nuint)registrationKey.Length, b, (nuint)buffer.Length, &length, &enginePort, &engineSource);
        }

        port = enginePort;
        sourcePort = engineSource;
        return status == RipcordStatus.Ok ? buffer[..(int)length].ToArray() : null;
    }

    /// <summary>A NUL-terminated field of a fixed-size C buffer, as UTF-8.</summary>
    private static string Text(byte* field, int capacity)
    {
        var span = new ReadOnlySpan<byte>(field, capacity);
        int end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }
}
