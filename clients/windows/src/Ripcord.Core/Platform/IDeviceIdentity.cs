namespace Ripcord.Core.Platform;

/// <summary>
/// A stable 16-byte identifier for this client device. The console protocol needs one to identify us across
/// sessions. A seam because how to identify the machine is a platform question.
/// </summary>
public interface IDeviceIdentity
{
    /// <summary>The device id (16 bytes), or empty when the host cannot supply one.</summary>
    ReadOnlyMemory<byte> StableDeviceId { get; }
}

/// <summary>
/// Reads the host's machine identifier and reduces it to 16 bytes. Every platform's native identifier is a
/// 32-hex-character GUID/UUID, so one parse serves all of them:
/// <list type="bullet">
///   <item><description>Windows: <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>.</description></item>
///   <item><description>Linux: <c>/etc/machine-id</c> (or the D-Bus fallback), already bare hex.</description></item>
///   <item><description>macOS: no stable file, so callers should inject one.</description></item>
/// </list>
/// Degrades to empty, never throws.
/// </summary>
public sealed partial class DefaultDeviceIdentity : IDeviceIdentity
{
    private readonly Lazy<ReadOnlyMemory<byte>> _id = new(Read);

    public ReadOnlyMemory<byte> StableDeviceId => _id.Value;

    private static ReadOnlyMemory<byte> Read()
    {
        try
        {
            string? raw = OperatingSystem.IsWindows() ? ReadWindowsMachineGuid() : ReadUnixMachineId();
            return raw is not null && TryParseMachineGuid(raw, out byte[] bytes) ? bytes : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return default;
        }
    }

    // Reading MachineGuid needs the registry, and Microsoft.Win32.Registry is not in this neutral net10.0
    // assembly's reference closure. Call the API directly; do not reflect for those types: reflection returned
    // nothing in hosts that are also neutral net10.0, so the device id was empty there.

    private const nint HkeyLocalMachine = unchecked((nint)(int)0x80000002);

    /// <summary>Restrict the lookup to a string value, so a tampered key of another type cannot be misread.</summary>
    private const uint RestrictToString = 0x00000002;

    private const string CryptographyKey = @"SOFTWARE\Microsoft\Cryptography";
    private const string MachineGuidValue = "MachineGuid";

    [System.Runtime.InteropServices.LibraryImport(
        "advapi32.dll",
        EntryPoint = "RegGetValueW",
        StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial int RegGetValue(
        nint key,
        string subKey,
        string value,
        uint flags,
        out uint type,
        byte[]? data,
        ref uint dataSize);

    /// <summary>
    /// Reads <c>HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid</c>. Returns null on any failure, never throws.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadWindowsMachineGuid()
    {
        // Size query first.
        uint size = 0;
        if (RegGetValue(HkeyLocalMachine, CryptographyKey, MachineGuidValue, RestrictToString, out _, null, ref size) != 0
            || size == 0)
        {
            return null;
        }

        byte[] buffer = new byte[size];
        if (RegGetValue(HkeyLocalMachine, CryptographyKey, MachineGuidValue, RestrictToString, out _, buffer, ref size) != 0)
        {
            return null;
        }

        // size comes back as bytes including the terminating NUL, which TrimEnd removes.
        return System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
    }

    /// <summary>systemd's machine-id, with the historical D-Bus location as a fallback.</summary>
    private static string? ReadUnixMachineId()
    {
        foreach (string path in (string[])["/etc/machine-id", "/var/lib/dbus/machine-id"])
        {
            if (File.Exists(path))
            {
                string value = File.ReadAllText(path).Trim();
                if (value.Length > 0)
                {
                    return value;
                }
            }
        }

        return null;
    }

    /// <summary>Strip dashes from a GUID/UUID string and hex-decode to 16 bytes. False if malformed.</summary>
    public static bool TryParseMachineGuid(string machineGuid, out byte[] bytes)
    {
        bytes = [];
        string hex = machineGuid.Replace("-", string.Empty).Trim();
        if (hex.Length != 32)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>A fixed device id, for tests and for hosts that supply their own.</summary>
public sealed class StaticDeviceIdentity(ReadOnlyMemory<byte> id) : IDeviceIdentity
{
    public ReadOnlyMemory<byte> StableDeviceId { get; } = id;
}
