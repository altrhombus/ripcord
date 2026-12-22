using System.Security.Cryptography;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V2;

/// <summary>
/// The v2 session-token roll (v2 spec §2). Each v2 session mints a fresh 16-byte <c>RP-VerifyKey</c>, sends it
/// encrypted in init2, and, once the console accepts the session, stores it as the type-11 token, which
/// becomes the next session's K16. The first session after pairing holds no token and uses the bundled
/// <c>K16_reg</c>.
///
/// <para>An abrupt disconnect leaves both ends on the same token, so the client reconnects without re-pairing
/// (hardware-confirmed). The token is persisted on <see cref="HalyardPairingRecord.RolledToken"/>; the caller
/// commits a minted token only after acceptance.</para>
/// </summary>
public static class HalyardSessionToken
{
    /// <summary>The token / K16 length in bytes.</summary>
    public const int Length = 16;

    /// <summary>Mints a fresh <c>RP-VerifyKey</c>: 16 CSPRNG bytes, a separate draw from the stream handshake
    /// key X (v2 spec §7).</summary>
    public static byte[] Mint() => RandomNumberGenerator.GetBytes(Length);

    /// <summary>Whether a usable rolled token is held, i.e. this is not the first session after pairing.</summary>
    public static bool HasRolledToken(ReadOnlySpan<byte> rolledToken) => rolledToken.Length == Length;

    /// <summary>
    /// This session's K16: the stored <paramref name="rolledToken"/> when one is held, otherwise
    /// <paramref name="bootstrapK16Reg"/> (the first session after pairing). Throws if neither is 16 bytes.
    /// </summary>
    public static byte[] ResolveK16(ReadOnlySpan<byte> rolledToken, ReadOnlySpan<byte> bootstrapK16Reg)
    {
        if (rolledToken.Length == Length)
            return rolledToken.ToArray();
        if (bootstrapK16Reg.Length == Length)
            return bootstrapK16Reg.ToArray();
        throw new InvalidOperationException(
            "No usable K16: neither a rolled token nor a 16-byte bootstrap K16_reg is available.");
    }
}
