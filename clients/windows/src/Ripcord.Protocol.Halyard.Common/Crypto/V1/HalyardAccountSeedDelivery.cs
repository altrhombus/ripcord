using System.Security.Cryptography;
using System.Text;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The account ("web"/no-PIN) registration seed delivery. The account route gets its 16-byte registration
/// seed from the console, encrypted over the PSN cloud. The client sends two ephemeral 16-byte values in the
/// cloudAssistedNavigation <c>commands</c> call as <c>data1</c> (the field-cipher key) and <c>data2</c> (the
/// field-cipher material); the console field-encrypts the seed with them and returns it as
/// <c>customData1</c>, double-base64, on the <c>rps:customData1:updated</c> push channel.
///
/// <para>
/// The cipher is the §2.1 field cipher (<see cref="HalyardControlFieldCrypto"/>: AES-128-CFB,
/// <c>IV = HMAC-SHA256(contextKey, data2‖be64(0))[:16]</c>, <c>contextKey</c> the bundled PS5 HMAC key,
/// counter 0). The recovered seed drives the transport key
/// <c>key' = seed XOR registrationTable[ context[selectorOffset] &amp; 0x1f ]</c>, which the engine derives.
/// Verified byte-exact against captured account pairings. See <c>docs/protocol/ps5-cloud-session-api.md</c> and <c>ps5-remoteplay-v1-spec.md</c> §2.0.2.
/// </para>
/// </summary>
public static class HalyardAccountSeedDelivery
{
    /// <summary>The seed, key, and material are each 16 bytes.</summary>
    public const int KeyLength = 16;

    /// <summary>The field cipher's counter for the seed: always 0.</summary>
    private const ulong FieldCounter = 0;

    /// <summary>
    /// Generates the per-connect <c>data1</c> (field-cipher key) and <c>data2</c> (field-cipher material):
    /// fresh random 16-byte values.
    /// </summary>
    public static (byte[] Data1, byte[] Data2) GenerateEphemeralKeyMaterial()
        => (RandomNumberGenerator.GetBytes(KeyLength), RandomNumberGenerator.GetBytes(KeyLength));

    /// <summary>
    /// Decodes the <c>customData1</c> push value to the seed ciphertext. It is double-base64: the outer base64
    /// wraps an inner base64 string, which decodes to the raw ciphertext.
    /// </summary>
    public static byte[] DecodeCustomData1(string customData1)
    {
        ArgumentException.ThrowIfNullOrEmpty(customData1);
        string inner = Encoding.ASCII.GetString(Convert.FromBase64String(customData1));
        return Convert.FromBase64String(inner);
    }

    /// <summary>
    /// Recovers the 16-byte registration seed from <paramref name="ciphertext"/> (the decoded
    /// <c>customData1</c>) using the client's <paramref name="data1"/>/<paramref name="data2"/> and the
    /// bundled <paramref name="contextKey"/>. The seed is the first 16 bytes of the plaintext; the rest is
    /// ignored.
    /// </summary>
    public static byte[] RecoverSeed(
        ReadOnlySpan<byte> data1, ReadOnlySpan<byte> data2, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> contextKey)
    {
        if (data1.Length != KeyLength) throw new ArgumentException("data1 (key) must be 16 bytes.", nameof(data1));
        if (data2.Length != KeyLength) throw new ArgumentException("data2 (material) must be 16 bytes.", nameof(data2));
        if (ciphertext.Length < KeyLength) throw new ArgumentException("Ciphertext is shorter than the seed.", nameof(ciphertext));

        byte[] plaintext = new HalyardControlFieldCrypto(data1, data2, contextKey)
            .DecryptField(FieldCounter, ciphertext);
        return plaintext.AsSpan(0, KeyLength).ToArray();
    }

    /// <summary>As above, from the raw <c>customData1</c> push string.</summary>
    public static byte[] RecoverSeed(
        ReadOnlySpan<byte> data1, ReadOnlySpan<byte> data2, string customData1, ReadOnlySpan<byte> contextKey)
        => RecoverSeed(data1, data2, DecodeCustomData1(customData1), contextKey);

    /// <summary>
    /// The console-side inverse, for tests: field-encrypts a <paramref name="seed"/> with
    /// <paramref name="data1"/>/<paramref name="data2"/>, producing the ciphertext that ships as
    /// <c>customData1</c>.
    /// </summary>
    public static byte[] SealSeed(
        ReadOnlySpan<byte> data1, ReadOnlySpan<byte> data2, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> contextKey)
    {
        if (seed.Length != KeyLength) throw new ArgumentException("Seed must be 16 bytes.", nameof(seed));
        return new HalyardControlFieldCrypto(data1, data2, contextKey)
            .EncryptField(FieldCounter, seed);
    }

    /// <summary>Encodes a seed ciphertext as the double-base64 <c>customData1</c> wire value.</summary>
    public static string EncodeCustomData1(ReadOnlySpan<byte> ciphertext)
        => Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToBase64String(ciphertext)));
}
