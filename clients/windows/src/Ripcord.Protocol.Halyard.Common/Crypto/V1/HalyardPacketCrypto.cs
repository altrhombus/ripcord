using System.Numerics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Ripcord.Core.Net.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The v1 per-packet stream crypto for one channel direction: AES-128-CTR payload encryption plus a
/// 4-byte GMAC, both keyed off the packet's 64-bit keystream offset. Encrypt-then-MAC: the tag is computed
/// over the encrypted packet with its tag field zeroed.
///
/// <para>
/// Key material comes from <see cref="HalyardStreamKeySchedule.DeriveDirection"/> (a per-direction
/// <c>aesKey</c> + <c>baseIv</c>). The cipher key is <c>aesKey</c> used directly (no rotation); the GMAC
/// key rotates every <see cref="RotationWindow"/> keystream-offset units.
/// </para>
///
/// Nonces (all 16 bytes, little-endian addition into the base IV):
/// <list type="bullet">
///   <item><description>GMAC nonce = baseIv + keystreamOffset/16</description></item>
///   <item><description>CTR nonce  = baseIv + keystreamOffset/16 + 1 (one block above the GMAC's)</description></item>
/// </list>
/// </summary>
public sealed class HalyardPacketCrypto : IDisposable
{
    public const int TagLength = 4;
    public const int BlockSize = 16;
    public const long RotationWindow = 45000;
    public const long RotationFactor = 0xAF6E;

    /// <summary>A/V (video/audio) packets: 4-byte tag at offset 10.</summary>
    public const int AvTagOffset = 10;

    /// <summary>Input packets: 4-byte tag at offset 8.</summary>
    public const int InputTagOffset = 8;

    private readonly byte[] _aesKey;
    private readonly byte[] _baseIv;
    private readonly byte[] _gmacBaseKey; // key0 = sha256_fold(aesKey || baseIv); the window-0 GMAC key

    /// <summary>The payload block cipher, created once: the payload key does not rotate.</summary>
    private readonly Aes _payloadAes;

    public HalyardPacketCrypto(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> baseIv)
    {
        if (aesKey.Length != BlockSize) throw new ArgumentException("AES key must be 16 bytes.", nameof(aesKey));
        if (baseIv.Length != BlockSize) throw new ArgumentException("Base IV must be 16 bytes.", nameof(baseIv));
        _aesKey = aesKey.ToArray();
        _baseIv = baseIv.ToArray();
        _gmacBaseKey = new byte[BlockSize];
        Fold(_aesKey, _baseIv, _gmacBaseKey);
        _payloadAes = AesKeystreamModes.CreateReusableEcb(_aesKey);
    }

    public HalyardPacketCrypto(in HalyardStreamKeySchedule.DirectionKeys keys)
        : this(keys.AesKey, keys.BaseIv) { }

    // ---- payload cipher (§5.5a) ----------------------------------------------------------------

    /// <summary>AES-128-CTR encrypt/decrypt a payload (symmetric) at the given keystream offset.</summary>
    public byte[] CryptPayload(ulong keystreamOffset, ReadOnlySpan<byte> payload)
    {
        var output = payload.ToArray();
        CryptPayloadInPlace(keystreamOffset, output);
        return output;
    }

    /// <summary>
    /// AES-128-CTR encrypt/decrypt a payload in place (symmetric), without allocating. The A/V hot path.
    /// </summary>
    public void CryptPayloadInPlace(ulong keystreamOffset, Span<byte> payload)
    {
        Span<byte> nonce = stackalloc byte[BlockSize];
        CtrNonce(keystreamOffset, nonce);
        // The packet cipher increments the CTR counter little-endian, as the GMAC nonce derivation does.
        AesKeystreamModes.CtrInPlace(_payloadAes, nonce, payload, littleEndianCounter: true);
    }

    // ---- authentication (§5.5b) ----------------------------------------------------------------

    /// <summary>
    /// Computes the 4-byte GMAC tag over an entire on-the-wire packet whose tag field (at
    /// <paramref name="tagOffset"/>) is treated as zero.
    /// </summary>
    public byte[] ComputeTag(ulong keystreamOffset, ReadOnlySpan<byte> packet, int tagOffset = AvTagOffset, bool zeroKeystreamOffset = false)
    {
        // AAD = whole packet with the 4-byte GMAC tag zeroed. For control packets the 4-byte keystream offset
        // that immediately follows the tag is also zeroed; for A/V it is not. Validated against a console in
        // both directions.
        var aad = packet.ToArray();
        int clear = Math.Min(TagLength + (zeroKeystreamOffset ? 4 : 0), aad.Length - tagOffset);
        aad.AsSpan(tagOffset, clear).Clear();

        Span<byte> gmacKey = stackalloc byte[BlockSize];
        GmacKey(keystreamOffset, gmacKey);
        Span<byte> nonce = stackalloc byte[BlockSize];
        GmacNonce(keystreamOffset, nonce);

        var fullTag = AesGcmCore.Mac(gmacKey, nonce, aad);
        return fullTag[..TagLength];
    }

    /// <summary>Returns a copy of the packet with the computed tag written into its tag field.</summary>
    public byte[] SealPacket(ulong keystreamOffset, ReadOnlySpan<byte> packet, int tagOffset = AvTagOffset)
    {
        var sealed_ = packet.ToArray();
        var tag = ComputeTag(keystreamOffset, sealed_, tagOffset);
        tag.CopyTo(sealed_.AsSpan(tagOffset, TagLength));
        return sealed_;
    }

    /// <summary>Verify a packet's 4-byte tag (receiver side), constant-time.</summary>
    public bool VerifyPacket(ulong keystreamOffset, ReadOnlySpan<byte> packet, int tagOffset = AvTagOffset)
    {
        ReadOnlySpan<byte> onWire = packet.Slice(tagOffset, TagLength);
        var expected = ComputeTag(keystreamOffset, packet, tagOffset);
        return CryptographicOperations.FixedTimeEquals(expected, onWire);
    }

    // ---- key/nonce derivation ------------------------------------------------------------------

    /// <summary>
    /// The rotating GMAC key. A base key is folded once from the AES key and base IV
    /// (<c>key0 = sha256_fold(aesKey || baseIv)</c>); window 0 uses it directly, and each later window
    /// re-folds <em>key0</em> (not the AES key) with an incrementing IV:
    /// <code>key[n] = sha256_fold(key0 || iv_add(baseIv, n * 0xAF6E))   (n >= 1)</code>
    /// Verified against captured A/V across rotation windows. Folding the AES key in place of key0 is correct
    /// only for window 0.
    /// </summary>
    public void GmacKey(ulong keystreamOffset, Span<byte> destination)
    {
        long window = WindowOf(keystreamOffset);
        if (window == 0)
        {
            _gmacBaseKey.CopyTo(destination);
            return;
        }

        Span<byte> rotatedIv = stackalloc byte[BlockSize];
        IvAdd(_baseIv, (BigInteger)window * RotationFactor, rotatedIv);
        Fold(_gmacBaseKey, rotatedIv, destination);
    }

    /// <summary>
    /// The rotation window a keystream offset falls in: <c>(keystreamOffset - 1) / 45000</c>, with
    /// keystreamOffset 0 in window 0. An exact multiple of 45000 belongs to the window below it. Both control
    /// planes use it, in both directions [V]: a packet exactly on a boundary fails the plain quotient.
    /// </summary>
    public static long WindowOf(ulong keystreamOffset)
        => keystreamOffset == 0 ? 0 : (long)((keystreamOffset - 1) / (ulong)RotationWindow);

    /// <summary>sha256_fold(a || b) = SHA-256(a‖b)[0:16] XOR SHA-256(a‖b)[16:32], for two 16-byte inputs.</summary>
    private static void Fold(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> destination)
    {
        Span<byte> input = stackalloc byte[BlockSize * 2];
        a.CopyTo(input);
        b.CopyTo(input[BlockSize..]);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        for (int i = 0; i < BlockSize; i++)
            destination[i] = (byte)(digest[i] ^ digest[i + BlockSize]);
    }

    /// <summary>GMAC nonce = baseIv + keystreamOffset/16.</summary>
    public void GmacNonce(ulong keystreamOffset, Span<byte> destination)
        => IvAddFast(_baseIv, keystreamOffset >> 4, destination);

    /// <summary>CTR nonce = baseIv + (keystreamOffset + 16)/16 = GMAC nonce + 1.</summary>
    public void CtrNonce(ulong keystreamOffset, Span<byte> destination)
        => IvAddFast(_baseIv, (keystreamOffset + BlockSize) >> 4, destination);

    /// <summary>
    /// Adds a 64-bit value to a 16-byte little-endian IV, modulo 2^128, without allocating: the per-packet
    /// nonce path. <see cref="IvAdd"/> handles the GMAC key rotation, whose addend can exceed 64 bits.
    /// </summary>
    internal static void IvAddFast(ReadOnlySpan<byte> iv, ulong addend, Span<byte> destination)
    {
        ulong low = BinaryPrimitives.ReadUInt64LittleEndian(iv);
        ulong high = BinaryPrimitives.ReadUInt64LittleEndian(iv[8..]);

        ulong sum = low + addend;
        if (sum < low)
        {
            high++; // carry; the high half wraps mod 2^128
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination, sum);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], high);
    }

    /// <summary>Add a non-negative integer to a 16-byte little-endian IV, modulo 2^128.</summary>
    internal static void IvAdd(ReadOnlySpan<byte> iv, BigInteger addend, Span<byte> destination)
    {
        Span<byte> le = stackalloc byte[BlockSize + 1]; // +1 to force non-negative BigInteger
        iv.CopyTo(le);
        var value = new BigInteger(le, isUnsigned: true, isBigEndian: false);
        value = (value + addend) & Mask128;

        destination.Clear();
        Span<byte> outBytes = stackalloc byte[BlockSize + 1];
        if (!value.TryWriteBytes(outBytes, out int written, isUnsigned: true, isBigEndian: false))
            throw new InvalidOperationException("IV add overflow.");
        outBytes[..Math.Min(written, BlockSize)].CopyTo(destination);
    }

    private static readonly BigInteger Mask128 = (BigInteger.One << 128) - 1;

    /// <summary>Release the cached payload block cipher.</summary>
    public void Dispose() => _payloadAes.Dispose();
}
