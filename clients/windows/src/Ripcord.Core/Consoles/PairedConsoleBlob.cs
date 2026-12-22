using Ripcord.Core.Security;

namespace Ripcord.Core.Consoles;

/// <summary>
/// The on-disk representation of a pairing-record credential: how it is wrapped for storage and unwrapped for
/// use.
/// </summary>
public static class PairedConsoleBlob
{
    /// <summary>
    /// Marks a blob as ciphertext, distinguishing it from a pre-encryption plaintext hex blob. A
    /// back-compatibility contract: it must not change.
    /// </summary>
    public const string ProtectedPrefix = "dpapi:";

    /// <summary>Encrypt a pairing record for storage.</summary>
    public static string Encode(byte[] pairingRecord, ICredentialProtector protector)
    {
        ArgumentNullException.ThrowIfNull(pairingRecord);
        ArgumentNullException.ThrowIfNull(protector);
        return ProtectedPrefix + Convert.ToBase64String(protector.Protect(pairingRecord));
    }

    /// <summary>
    /// Decrypt a stored blob, tolerating a legacy plaintext-hex value. Null means undecryptable: treat as not
    /// paired.
    /// </summary>
    public static byte[]? Decode(string stored, ICredentialProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);

        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        try
        {
            return stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
                ? protector.Unprotect(Convert.FromBase64String(stored[ProtectedPrefix.Length..]))
                : Convert.FromHexString(stored);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
