using Ripcord.Core.Platform;

namespace Ripcord.Protocol.Halyard.Session;

/// <summary>
/// The client's device identity for the RP-Did control field (spec §2.1): a stable 16-byte machine id. The
/// host-specific lookup is behind <see cref="IDeviceIdentity"/> in Core.
/// </summary>
public static class HalyardDeviceIdentity
{
    private static readonly IDeviceIdentity Default = new DefaultDeviceIdentity();

    /// <summary>The current machine's device id (16 bytes), or empty if unavailable.</summary>
    public static ReadOnlyMemory<byte> Current() => Default.StableDeviceId;

    /// <summary>The device id from an explicit provider.</summary>
    public static ReadOnlyMemory<byte> From(IDeviceIdentity identity) => identity.StableDeviceId;

    /// <summary>Strips dashes from a GUID string and hex-decodes it to 16 bytes. Returns false if malformed.</summary>
    public static bool TryParseMachineGuid(string machineGuid, out byte[] bytes)
        => DefaultDeviceIdentity.TryParseMachineGuid(machineGuid, out bytes);
}
