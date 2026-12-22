using Ripcord.Core.Consoles;
using Ripcord.Core.Security;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Session;

/// <summary>
/// Rehydrates a Halyard pairing record from a stored console credential. An extension, so that
/// <see cref="PairedConsole"/> in Core carries no Halyard type (docs/architecture.md).
/// </summary>
public static class PairedConsoleRecordExtensions
{
    /// <summary>
    /// Decodes and deserializes the pairing record (registkey + companion + keytype) held by
    /// <paramref name="console"/>. Null when the blob cannot be decrypted (a different user or machine, or a
    /// corrupt entry) or does not parse; treat both as not paired.
    /// </summary>
    public static HalyardPairingRecord? ToPairingRecord(this PairedConsole console, ICredentialProtector protector)
    {
        ArgumentNullException.ThrowIfNull(console);

        byte[]? plain = PairedConsoleBlob.Decode(console.StoredBlob, protector);
        return plain is not null && HalyardPairingRecord.TryDeserialize(plain, out HalyardPairingRecord? record)
            ? record
            : null;
    }
}
