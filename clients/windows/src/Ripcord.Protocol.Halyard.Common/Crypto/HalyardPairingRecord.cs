using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Crypto;

/// <summary>
/// The persistent per-console pairing record produced by registration (spec §2.0) and consumed by every
/// later session: the registration key, the companion (RP-Key) and the RP-KeyType that selects the KDF
/// variant. <see cref="Serialize"/> / <see cref="TryDeserialize"/> own the blob the credential store
/// persists; the blob is the long-lived credential and the store must protect it at rest.
/// </summary>
/// <param name="RegistrationKey">The raw registration-key bytes (the 8 ASCII bytes presented as RP-Registkey
/// and used, zero-padded, as the RP-Auth plaintext).</param>
/// <param name="Companion">The 16-byte companion (the RP-Key from pairing) fed into the control KDF.</param>
/// <param name="KeyType">The RP-KeyType selecting the KDF variant (values 1/2/3/4/6 observed).</param>
/// <param name="Platform">The console family. It selects the control-KDF variant (PS4 = mode 0, PS5 = mode 1)
/// and the discovery/wake port; RP-KeyType alone does not distinguish them (a PS4 and a PS5 can both be
/// KeyType 2).</param>
public sealed record HalyardPairingRecord(
    byte[] RegistrationKey,
    byte[] Companion,
    int KeyType,
    HalyardConsolePlatform Platform = HalyardConsolePlatform.Ps5)
{
    /// <summary>
    /// The v2 rolled session token (the stored type-11 token): the 16-byte <c>RP-VerifyKey</c> a previous v2
    /// session minted and the console accepted, used as this session's K16. Empty until the first v2 session
    /// rolls one; the first session after pairing uses the bundled <c>K16_reg</c>. Roll it forward only once
    /// the console has accepted the new token. A v1 session never sets it.
    /// </summary>
    public byte[] RolledToken { get; init; } = [];

    /// <summary>
    /// Whether the console advertised <c>RP-SupportGcm</c> at registration, i.e. it speaks the v2 control plane.
    /// It selects the first session's init (<see cref="Crypto.V2.HalyardInitSelection"/>); reconnects are
    /// driven by <see cref="RolledToken"/>. v1/PS4 pairings leave it false.
    /// </summary>
    public bool SupportsGcm { get; init; }

    // Blob format 1 has no platform byte (all PS5 pairings); 2 adds it; 3 appends the length-prefixed rolled
    // session token and the SupportsGcm flag.
    private const byte FormatVersionLegacy = 1;
    private const byte FormatVersionPlatform = 2;
    private const byte FormatVersion = 3;

    /// <summary>Serializes to the opaque blob the credential store persists.</summary>
    public byte[] Serialize()
    {
        var blob = new byte[1 + 2 + RegistrationKey.Length + 2 + Companion.Length + 4 + 1 + 2 + RolledToken.Length + 1];
        var span = blob.AsSpan();
        span[0] = FormatVersion;
        int o = 1;
        BinaryPrimitives.WriteUInt16BigEndian(span[o..], (ushort)RegistrationKey.Length); o += 2;
        RegistrationKey.CopyTo(span[o..]); o += RegistrationKey.Length;
        BinaryPrimitives.WriteUInt16BigEndian(span[o..], (ushort)Companion.Length); o += 2;
        Companion.CopyTo(span[o..]); o += Companion.Length;
        BinaryPrimitives.WriteInt32BigEndian(span[o..], KeyType); o += 4;
        span[o] = (byte)Platform; o += 1;
        BinaryPrimitives.WriteUInt16BigEndian(span[o..], (ushort)RolledToken.Length); o += 2;
        RolledToken.CopyTo(span[o..]); o += RolledToken.Length;
        span[o] = (byte)(SupportsGcm ? 1 : 0);
        return blob;
    }

    /// <summary>
    /// The LAN wake credential: the value the <c>WAKEUP</c> datagram carries as <c>user-credential</c>.
    ///
    /// <para>Wire-confirmed: the RegistKey is 8 ASCII hex characters (e.g. <c>"1a2b3c4d"</c>), and the
    /// credential is that string read as a base-16 integer and rendered as a signed 32-bit decimal
    /// (<c>439041101</c>). Signed matters for a key at <c>0x80000000</c> or above. See
    /// <c>docs/protocol/ps5-local-discovery.md</c>.</para>
    ///
    /// <para>False for a key that is not hex or does not fit 32 bits.</para>
    /// </summary>
    public bool TryGetWakeCredential([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? credential)
    {
        credential = null;
        string hex = System.Text.Encoding.ASCII.GetString(RegistrationKey).Trim();
        if (hex.Length == 0 || !hex.All(char.IsAsciiHexDigit)
            || !uint.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out uint value))
        {
            return false;
        }

        credential = unchecked((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>Deserializes a blob produced by <see cref="Serialize"/>. Returns false on a malformed blob.</summary>
    public static bool TryDeserialize(ReadOnlySpan<byte> blob, out HalyardPairingRecord? record)
    {
        record = null;
        if (blob.Length < 1 ||
            (blob[0] != FormatVersion && blob[0] != FormatVersionPlatform && blob[0] != FormatVersionLegacy))
        {
            return false;
        }

        byte version = blob[0];
        int o = 1;
        if (!TryReadLengthPrefixed(blob, ref o, out byte[] registrationKey) ||
            !TryReadLengthPrefixed(blob, ref o, out byte[] companion) ||
            blob.Length - o < 4)
        {
            return false;
        }

        int keyType = BinaryPrimitives.ReadInt32BigEndian(blob[o..]); o += 4;

        // Format 1 has no platform byte: all PS5 pairings.
        HalyardConsolePlatform platform = HalyardConsolePlatform.Ps5;
        if (version is FormatVersionPlatform or FormatVersion)
        {
            if (blob.Length - o < 1)
            {
                return false;
            }
            byte p = blob[o]; o += 1;
            if (p > (byte)HalyardConsolePlatform.Ps4)
            {
                return false; // unknown platform tag: a corrupt or newer blob
            }
            platform = (HalyardConsolePlatform)p;
        }

        // Format 3 appends the rolled session token, then the SupportsGcm flag.
        byte[] rolledToken = [];
        bool supportsGcm = false;
        if (version == FormatVersion)
        {
            if (!TryReadLengthPrefixed(blob, ref o, out rolledToken))
            {
                return false;
            }

            // A format 3 blob without the flag byte reads as false.
            if (blob.Length - o >= 1)
            {
                supportsGcm = blob[o] != 0;
            }
        }

        record = new HalyardPairingRecord(registrationKey, companion, keyType, platform)
        {
            RolledToken = rolledToken,
            SupportsGcm = supportsGcm,
        };
        return true;
    }

    private static bool TryReadLengthPrefixed(ReadOnlySpan<byte> blob, ref int offset, out byte[] value)
    {
        value = [];
        if (blob.Length - offset < 2)
        {
            return false;
        }

        int len = BinaryPrimitives.ReadUInt16BigEndian(blob[offset..]);
        offset += 2;
        if (blob.Length - offset < len)
        {
            return false;
        }

        value = blob.Slice(offset, len).ToArray();
        offset += len;
        return true;
    }
}
