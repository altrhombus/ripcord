using System.Buffers.Binary;
using System.Runtime.Intrinsics;
// Aliased, not imported: X86 and Arm both declare an `Aes` class, which would collide with
// System.Security.Cryptography.Aes.
using X86 = System.Runtime.Intrinsics.X86;
using Arm = System.Runtime.Intrinsics.Arm;
using System.Security.Cryptography;

namespace Ripcord.Core.Net.Crypto;

/// <summary>
/// AES-128 in Galois/Counter Mode (NIST SP 800-38D), with a GMAC (authentication-only) path. Implemented here
/// because the platform <see cref="AesGcm"/> restricts the nonce to 12 bytes, while the Halyard stream MAC uses
/// a full 16-byte GCM IV, which needs the GHASH-based J0 derivation. Tested in <c>AesGcmCoreTests</c> against
/// the SP 800-38D vectors.
/// </summary>
public static class AesGcmCore
{
    private const int BlockSize = 16;

    /// <summary>
    /// GCM encrypt. Returns ciphertext (same length as plaintext) and a full 16-byte authentication tag.
    /// Callers may truncate the tag (the Halyard packet MAC keeps the first 4 bytes).
    /// </summary>
    public static (byte[] Ciphertext, byte[] Tag) Encrypt(
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext)
    {
        using var aes = CreateEcb(key);

        Span<byte> h = stackalloc byte[BlockSize];
        aes.EncryptEcb(stackalloc byte[BlockSize], h, PaddingMode.None); // H = E_K(0^128)

        Span<byte> j0 = stackalloc byte[BlockSize];
        ComputeJ0(aes, h, iv, j0);

        // ciphertext = GCTR(inc32(J0), plaintext)
        Span<byte> icb = stackalloc byte[BlockSize];
        j0.CopyTo(icb);
        Inc32(icb);
        var ciphertext = GCtr(aes, icb, plaintext);

        // S = GHASH(AAD || 0-pad || C || 0-pad || [len(AAD)]_64 || [len(C)]_64)
        Span<byte> s = stackalloc byte[BlockSize];
        GHashAadAndCipher(h, aad, ciphertext, s);

        // tag = GCTR(J0, S) = E_K(J0) XOR S  (single block)
        Span<byte> tag = stackalloc byte[BlockSize];
        aes.EncryptEcb(j0, tag, PaddingMode.None);
        for (int i = 0; i < BlockSize; i++)
            tag[i] ^= s[i];

        return (ciphertext, tag.ToArray());
    }

    /// <summary>
    /// GCM decrypt. Verifies the full 16-byte <paramref name="tag"/> in constant time and returns the plaintext,
    /// or <see langword="null"/> when the tag does not match.
    /// </summary>
    public static byte[]? Decrypt(
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag)
    {
        using var aes = CreateEcb(key);

        Span<byte> h = stackalloc byte[BlockSize];
        aes.EncryptEcb(stackalloc byte[BlockSize], h, PaddingMode.None); // H = E_K(0^128)

        Span<byte> j0 = stackalloc byte[BlockSize];
        ComputeJ0(aes, h, iv, j0);

        // Verify first: S = GHASH over AAD||C||lengths, expected tag = E_K(J0) XOR S.
        Span<byte> s = stackalloc byte[BlockSize];
        GHashAadAndCipher(h, aad, ciphertext, s);
        Span<byte> expected = stackalloc byte[BlockSize];
        aes.EncryptEcb(j0, expected, PaddingMode.None);
        for (int i = 0; i < BlockSize; i++)
            expected[i] ^= s[i];

        if (tag.Length != BlockSize || !CryptographicOperations.FixedTimeEquals(expected, tag))
            return null;

        // plaintext = GCTR(inc32(J0), ciphertext)
        Span<byte> icb = stackalloc byte[BlockSize];
        j0.CopyTo(icb);
        Inc32(icb);
        return GCtr(aes, icb, ciphertext);
    }

    /// <summary>GMAC: the GCM authentication tag over <paramref name="aad"/> with an empty plaintext.</summary>
    public static byte[] Mac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> aad)
    {
        using var aes = CreateEcb(key);

        Span<byte> h = stackalloc byte[BlockSize];
        aes.EncryptEcb(stackalloc byte[BlockSize], h, PaddingMode.None);

        Span<byte> j0 = stackalloc byte[BlockSize];
        ComputeJ0(aes, h, iv, j0);

        Span<byte> s = stackalloc byte[BlockSize];
        GHashAadAndCipher(h, aad, ReadOnlySpan<byte>.Empty, s);

        Span<byte> tag = stackalloc byte[BlockSize];
        aes.EncryptEcb(j0, tag, PaddingMode.None);
        for (int i = 0; i < BlockSize; i++)
            tag[i] ^= s[i];

        return tag.ToArray();
    }

    private static Aes CreateEcb(ReadOnlySpan<byte> key)
    {
        var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key.ToArray();
        return aes;
    }

    private static void ComputeJ0(Aes aes, ReadOnlySpan<byte> h, ReadOnlySpan<byte> iv, Span<byte> j0)
    {
        if (iv.Length == 12)
        {
            // 96-bit IV: J0 = IV || 0^31 || 1
            iv.CopyTo(j0);
            j0[12] = 0;
            j0[13] = 0;
            j0[14] = 0;
            j0[15] = 1;
            return;
        }

        // Non-96-bit IV: J0 = GHASH_H( IV || 0^s || [len(IV)]_128 ), where the final block is
        // 64 zero bits followed by the 64-bit bit-length of the IV.
        Span<byte> y = stackalloc byte[BlockSize];
        y.Clear();

        int full = iv.Length / BlockSize;
        for (int i = 0; i < full; i++)
        {
            XorInto(y, iv.Slice(i * BlockSize, BlockSize));
            GfMul(y, h);
        }
        int rem = iv.Length - full * BlockSize;
        if (rem > 0)
        {
            Span<byte> block = stackalloc byte[BlockSize];
            block.Clear();
            iv.Slice(full * BlockSize, rem).CopyTo(block);
            XorInto(y, block);
            GfMul(y, h);
        }

        Span<byte> lenBlock = stackalloc byte[BlockSize];
        lenBlock.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(lenBlock[8..], (ulong)iv.Length * 8);
        XorInto(y, lenBlock);
        GfMul(y, h);

        y.CopyTo(j0);
    }

    private static void GHashAadAndCipher(ReadOnlySpan<byte> h, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> cipher, Span<byte> result)
    {
        Span<byte> y = stackalloc byte[BlockSize];
        y.Clear();
        GHashData(y, h, aad);
        GHashData(y, h, cipher);

        Span<byte> lenBlock = stackalloc byte[BlockSize];
        BinaryPrimitives.WriteUInt64BigEndian(lenBlock[..8], (ulong)aad.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(lenBlock[8..], (ulong)cipher.Length * 8);
        XorInto(y, lenBlock);
        GfMul(y, h);

        y.CopyTo(result);
    }

    private static void GHashData(Span<byte> y, ReadOnlySpan<byte> h, ReadOnlySpan<byte> data)
    {
        int full = data.Length / BlockSize;
        for (int i = 0; i < full; i++)
        {
            XorInto(y, data.Slice(i * BlockSize, BlockSize));
            GfMul(y, h);
        }
        int rem = data.Length - full * BlockSize;
        if (rem > 0)
        {
            Span<byte> block = stackalloc byte[BlockSize];
            block.Clear();
            data.Slice(full * BlockSize, rem).CopyTo(block);
            XorInto(y, block);
            GfMul(y, h);
        }
    }

    /// <summary>GCTR: XOR the data with the keystream produced from a starting counter block (32-bit inc).</summary>
    private static byte[] GCtr(Aes aes, Span<byte> counter, ReadOnlySpan<byte> data)
    {
        var output = new byte[data.Length];
        Span<byte> keystream = stackalloc byte[BlockSize];
        for (int offset = 0; offset < data.Length; offset += BlockSize)
        {
            aes.EncryptEcb(counter, keystream, PaddingMode.None);
            int n = Math.Min(BlockSize, data.Length - offset);
            for (int j = 0; j < n; j++)
                output[offset + j] = (byte)(data[offset + j] ^ keystream[j]);
            Inc32(counter);
        }
        return output;
    }

    /// <summary>Increment only the rightmost 32 bits of the counter block (GCM inc32).</summary>
    private static void Inc32(Span<byte> counter)
    {
        for (int i = 15; i >= 12; i--)
        {
            if (++counter[i] != 0)
                break;
        }
    }

    private static void XorInto(Span<byte> target, ReadOnlySpan<byte> value)
    {
        for (int i = 0; i < BlockSize; i++)
            target[i] ^= value[i];
    }

    /// <summary>
    /// Multiply two 128-bit blocks in GF(2^128) using the GCM reduction polynomial (bit-reflected,
    /// R = 0xE1 || 0^120). Operates in place: <paramref name="x"/> := x · y. Uses PCLMULQDQ on x86 or PMULL on
    /// ARM64 where the hardware has it, else the bit-serial form. <c>GfMulHardwareTests</c> holds each hardware
    /// path to the bit-serial one and skips the paths the host cannot run, so a pass on one architecture does not
    /// cover the other.
    /// </summary>
    internal static void GfMul(Span<byte> x, ReadOnlySpan<byte> y)
    {
        if (X86.Pclmulqdq.IsSupported && X86.Ssse3.IsSupported)
        {
            GfMulCarryless(x, y);
            return;
        }

        if (Arm.Aes.IsSupported && Arm.AdvSimd.Arm64.IsSupported)
        {
            GfMulCarrylessArm(x, y);
            return;
        }

        GfMulBitSerial(x, y);
    }

    /// <summary>
    /// Hardware GF(2^128) multiply. GCM's field is bit-reflected relative to the natural little-endian
    /// interpretation, so operands are byte-reversed into the reflected domain, multiplied carry-lessly, reduced
    /// modulo the GCM polynomial, and reversed back.
    /// </summary>
    internal static void GfMulCarryless(Span<byte> x, ReadOnlySpan<byte> y)
    {
        Vector128<ulong> a = Reflect(Vector128.Create(x)).AsUInt64();
        Vector128<ulong> b = Reflect(Vector128.Create(y)).AsUInt64();

        // 128x128 -> 256 carry-less product, schoolbook with the cross terms folded.
        Vector128<ulong> low = X86.Pclmulqdq.CarrylessMultiply(a, b, 0x00);
        Vector128<ulong> high = X86.Pclmulqdq.CarrylessMultiply(a, b, 0x11);
        Vector128<ulong> mid = X86.Sse2.Xor(
            X86.Pclmulqdq.CarrylessMultiply(a, b, 0x10),
            X86.Pclmulqdq.CarrylessMultiply(a, b, 0x01));

        low = X86.Sse2.Xor(low, X86.Sse2.ShiftLeftLogical128BitLane(mid.AsByte(), 8).AsUInt64());
        high = X86.Sse2.Xor(high, X86.Sse2.ShiftRightLogical128BitLane(mid.AsByte(), 8).AsUInt64());

        // Shift the 256-bit product left by one bit before reducing. Required: reflecting both operands shifts the
        // product by one power of x relative to the plain carry-less result.
        (high, low) = ShiftLeft256By1(high, low);

        // Two-step reduction by the reflected GCM polynomial (0xC200000000000000), each fold folding the low
        // half upward. SwapHalves is the qword exchange used between folds.
        Vector128<ulong> poly = Vector128.Create(0xC200000000000000UL, 0UL);
        Vector128<ulong> fold = X86.Pclmulqdq.CarrylessMultiply(low, poly, 0x00);
        low = X86.Sse2.Xor(SwapHalves(low), fold);
        fold = X86.Pclmulqdq.CarrylessMultiply(low, poly, 0x00);
        low = X86.Sse2.Xor(SwapHalves(low), fold);

        Reflect(X86.Sse2.Xor(high, low).AsByte()).CopyTo(x);
    }

    /// <summary>Byte-reverse a 128-bit block, converting between GCM's byte order and the reflected domain.</summary>
    private static Vector128<byte> Reflect(Vector128<byte> value) => X86.Ssse3.Shuffle(
        value,
        Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0));

    /// <summary>Exchange the two 64-bit halves of a 128-bit vector.</summary>
    private static Vector128<ulong> SwapHalves(Vector128<ulong> value) =>
        X86.Sse2.Shuffle(value.AsUInt32(), 0x4E).AsUInt64();

    /// <summary>
    /// Shift a 256-bit value, held as (<paramref name="high"/>, <paramref name="low"/>) with lane 0 least
    /// significant, left by one bit, carrying between lanes and from the low half into the high half.
    /// </summary>
    private static (Vector128<ulong> High, Vector128<ulong> Low) ShiftLeft256By1(
        Vector128<ulong> high, Vector128<ulong> low)
    {
        Vector128<ulong> lowCarry = X86.Sse2.ShiftRightLogical(low, 63);
        Vector128<ulong> highCarry = X86.Sse2.ShiftRightLogical(high, 63);

        // Within each half, lane 0's carry moves up into lane 1.
        Vector128<ulong> shiftedLow = X86.Sse2.Or(
            X86.Sse2.ShiftLeftLogical(low, 1),
            X86.Sse2.ShiftLeftLogical128BitLane(lowCarry.AsByte(), 8).AsUInt64());

        Vector128<ulong> shiftedHigh = X86.Sse2.Or(
            X86.Sse2.ShiftLeftLogical(high, 1),
            X86.Sse2.ShiftLeftLogical128BitLane(highCarry.AsByte(), 8).AsUInt64());

        // And the low half's top bit carries across into the high half's lane 0.
        shiftedHigh = X86.Sse2.Or(
            shiftedHigh,
            X86.Sse2.ShiftRightLogical128BitLane(lowCarry.AsByte(), 8).AsUInt64());

        return (shiftedHigh, shiftedLow);
    }

    // ---- ARM64 (NEON PMULL) ---------------------------------------------------------------------
    //
    // A deliberate copy of the x86 path, not a shared generic body: a host can run only its own architecture's
    // tests. Each path is held to the bit-serial form in GfMulHardwareTests. Keep the two in step.

    /// <summary>
    /// Hardware GF(2^128) multiply on ARM64, using NEON polynomial multiply (PMULL/PMULL2 via
    /// <see cref="Arm.Aes.PolynomialMultiplyWideningLower"/>). Same steps as <see cref="GfMulCarryless"/>.
    /// </summary>
    internal static void GfMulCarrylessArm(Span<byte> x, ReadOnlySpan<byte> y)
    {
        Vector128<ulong> a = ReflectArm(Vector128.Create(x)).AsUInt64();
        Vector128<ulong> b = ReflectArm(Vector128.Create(y)).AsUInt64();

        // 128x128 -> 256 carry-less product, schoolbook with the cross terms folded. PMULL takes the low halves,
        // PMULL2 the high ones, so the two cross terms are PMULL over the opposite halves of each operand.
        Vector128<ulong> low = Arm.Aes.PolynomialMultiplyWideningLower(a.GetLower(), b.GetLower());
        Vector128<ulong> high = Arm.Aes.PolynomialMultiplyWideningUpper(a, b);
        Vector128<ulong> mid = Arm.AdvSimd.Xor(
            Arm.Aes.PolynomialMultiplyWideningLower(a.GetUpper(), b.GetLower()),
            Arm.Aes.PolynomialMultiplyWideningLower(a.GetLower(), b.GetUpper()));

        low = Arm.AdvSimd.Xor(low, ShiftLeft8BytesArm(mid));
        high = Arm.AdvSimd.Xor(high, ShiftRight8BytesArm(mid));

        // Required, as in GfMulCarryless.
        (high, low) = ShiftLeft256By1Arm(high, low);

        Vector128<ulong> poly = Vector128.Create(0xC200000000000000UL, 0UL);
        Vector128<ulong> fold = Arm.Aes.PolynomialMultiplyWideningLower(low.GetLower(), poly.GetLower());
        low = Arm.AdvSimd.Xor(SwapHalvesArm(low), fold);
        fold = Arm.Aes.PolynomialMultiplyWideningLower(low.GetLower(), poly.GetLower());
        low = Arm.AdvSimd.Xor(SwapHalvesArm(low), fold);

        ReflectArm(Arm.AdvSimd.Xor(high, low).AsByte()).CopyTo(x);
    }

    /// <summary>Byte-reverse a 128-bit block (one TBL), the ARM64 counterpart of the SSSE3 shuffle.</summary>
    private static Vector128<byte> ReflectArm(Vector128<byte> value) => Arm.AdvSimd.Arm64.VectorTableLookup(
        value,
        Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0));

    /// <summary>Exchange the two 64-bit halves of a 128-bit vector.</summary>
    private static Vector128<ulong> SwapHalvesArm(Vector128<ulong> value) =>
        Arm.AdvSimd.ExtractVector128(value.AsByte(), value.AsByte(), 8).AsUInt64();

    /// <summary>
    /// Shift a 128-bit vector left by 8 bytes, the ARM64 counterpart of <c>ShiftLeftLogical128BitLane(v, 8)</c>:
    /// EXT over (zero, value) at byte 8 yields (0, value.Low).
    /// </summary>
    private static Vector128<ulong> ShiftLeft8BytesArm(Vector128<ulong> value) =>
        Arm.AdvSimd.ExtractVector128(Vector128<byte>.Zero, value.AsByte(), 8).AsUInt64();

    /// <summary>Shift a whole 128-bit vector right by 8 bytes; yields (value.High, 0).</summary>
    private static Vector128<ulong> ShiftRight8BytesArm(Vector128<ulong> value) =>
        Arm.AdvSimd.ExtractVector128(value.AsByte(), Vector128<byte>.Zero, 8).AsUInt64();

    /// <summary>ARM64 counterpart of <see cref="ShiftLeft256By1"/>; same carry structure.</summary>
    private static (Vector128<ulong> High, Vector128<ulong> Low) ShiftLeft256By1Arm(
        Vector128<ulong> high, Vector128<ulong> low)
    {
        Vector128<ulong> lowCarry = Arm.AdvSimd.ShiftRightLogical(low, 63);
        Vector128<ulong> highCarry = Arm.AdvSimd.ShiftRightLogical(high, 63);

        // Within each half, lane 0's carry moves up into lane 1.
        Vector128<ulong> shiftedLow = Arm.AdvSimd.Or(
            Arm.AdvSimd.ShiftLeftLogical(low, 1),
            ShiftLeft8BytesArm(lowCarry));

        Vector128<ulong> shiftedHigh = Arm.AdvSimd.Or(
            Arm.AdvSimd.ShiftLeftLogical(high, 1),
            ShiftLeft8BytesArm(highCarry));

        // And the low half's top bit carries across into the high half's lane 0.
        shiftedHigh = Arm.AdvSimd.Or(shiftedHigh, ShiftRight8BytesArm(lowCarry));

        return (shiftedHigh, shiftedLow);
    }

    /// <summary>
    /// Portable bit-serial GF(2^128) multiply: the fallback for hardware without carry-less multiply, and the
    /// reference the hardware paths are tested against.
    /// </summary>
    internal static void GfMulBitSerial(Span<byte> x, ReadOnlySpan<byte> y)
    {
        Span<byte> z = stackalloc byte[BlockSize];
        z.Clear();
        Span<byte> v = stackalloc byte[BlockSize];
        y.CopyTo(v);

        for (int i = 0; i < 128; i++)
        {
            // Bit i of x, taken from the MSB of byte 0 downward.
            int bit = (x[i >> 3] >> (7 - (i & 7))) & 1;
            if (bit == 1)
                for (int k = 0; k < BlockSize; k++)
                    z[k] ^= v[k];

            // v = v >> 1 in GF(2^128); if the bit shifted out (LSB) was 1, reduce with R.
            bool lsb = (v[15] & 1) == 1;
            ShiftRight1(v);
            if (lsb)
                v[0] ^= 0xE1;
        }

        z.CopyTo(x);
    }

    private static void ShiftRight1(Span<byte> v)
    {
        byte carry = 0;
        for (int i = 0; i < BlockSize; i++)
        {
            byte next = (byte)(v[i] << 7);
            v[i] = (byte)((v[i] >> 1) | carry);
            carry = next;
        }
    }
}
