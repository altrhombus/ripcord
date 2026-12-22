using System.Buffers;
using System.Security.Cryptography;

namespace Ripcord.Core.Net.Crypto;

/// <summary>
/// AES-128 keystream cipher modes (CTR, OFB, CFB128) from NIST SP 800-38A, built on the AES block permutation:
/// full-block CFB with a partial trailing block, OFB, and a CTR whose initial counter is a full 16-byte block
/// that increments across the whole 128-bit width. A generic primitive with no protocol knowledge. Tested in
/// <c>AesKeystreamModesTests</c> against the SP 800-38A vectors.
/// </summary>
public static class AesKeystreamModes
{
    public const int BlockSize = 16;

    private static Aes CreateEcb(ReadOnlySpan<byte> key)
    {
        var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key.ToArray();
        return aes;
    }

    /// <summary>
    /// Create a reusable ECB block cipher for <paramref name="key"/>, so a caller that processes many messages
    /// under one key does not pay key expansion each time. The caller owns and disposes it.
    /// </summary>
    public static Aes CreateReusableEcb(ReadOnlySpan<byte> key) => CreateEcb(key);

    /// <summary>
    /// AES-128-CTR in place, using a caller-owned block cipher from <see cref="CreateReusableEcb"/>.
    /// <paramref name="data"/> is XORed with the keystream, so this both encrypts and decrypts. Allocation-free.
    /// </summary>
    public static void CtrInPlace(
        Aes aes,
        ReadOnlySpan<byte> initialCounter,
        Span<byte> data,
        bool littleEndianCounter = false)
    {
        ArgumentNullException.ThrowIfNull(aes);
        if (initialCounter.Length != BlockSize)
            throw new ArgumentException("CTR counter must be 16 bytes.", nameof(initialCounter));
        if (data.IsEmpty)
            return;

        // Build the whole counter sequence, then generate the keystream in one EncryptEcb call: the per-call
        // overhead of the one-shot API dominates a per-block loop.
        int blocks = (data.Length + BlockSize - 1) / BlockSize;
        int keystreamBytes = blocks * BlockSize;

        // Pooled, not stack-allocated: payloads run to about 1.4 KB.
        byte[] scratch = ArrayPool<byte>.Shared.Rent(keystreamBytes * 2);
        try
        {
            Span<byte> counters = scratch.AsSpan(0, keystreamBytes);
            Span<byte> keystream = scratch.AsSpan(keystreamBytes, keystreamBytes);

            // Block i uses initialCounter incremented i times.
            initialCounter.CopyTo(counters);
            for (int i = 1; i < blocks; i++)
            {
                Span<byte> current = counters.Slice(i * BlockSize, BlockSize);
                counters.Slice((i - 1) * BlockSize, BlockSize).CopyTo(current);

                // The console's stream cipher increments little-endian; standard CTR (SP 800-38A) big-endian.
                if (littleEndianCounter)
                    IncrementLittleEndian(current);
                else
                    IncrementBigEndian(current);
            }

            aes.EncryptEcb(counters, keystream, PaddingMode.None);

            // XOR only the real data length, so a partial trailing block truncates correctly.
            for (int i = 0; i < data.Length; i++)
                data[i] ^= keystream[i];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    /// <summary>
    /// AES-128-CTR (SP 800-38A). <paramref name="initialCounter"/> is the full 16-byte counter block used
    /// for the first keystream block; subsequent blocks increment the entire 128-bit block, big-endian unless
    /// <paramref name="littleEndianCounter"/> is set. Encrypt and decrypt are the same operation.
    /// </summary>
    public static byte[] Ctr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> initialCounter, ReadOnlySpan<byte> data, bool littleEndianCounter = false)
    {
        // Standard CTR increments big-endian (NIST); the console's stream cipher increments little-endian (byte 0
        // first, carry up), the same 128-bit IV addition as its GMAC nonce. Verified on the wire.
        var output = data.ToArray();
        using var aes = CreateEcb(key);
        CtrInPlace(aes, initialCounter, output, littleEndianCounter);
        return output;
    }

    /// <summary>AES-128-OFB (SP 800-38A). Symmetric; encrypt == decrypt.</summary>
    public static byte[] Ofb(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        if (iv.Length != BlockSize)
            throw new ArgumentException("OFB IV must be 16 bytes.", nameof(iv));

        var output = new byte[data.Length];
        Span<byte> feedback = stackalloc byte[BlockSize];
        iv.CopyTo(feedback);

        using var aes = CreateEcb(key);
        for (int offset = 0; offset < data.Length; offset += BlockSize)
        {
            aes.EncryptEcb(feedback, feedback, PaddingMode.None); // O_{i+1} = E(O_i)
            int n = Math.Min(BlockSize, data.Length - offset);
            for (int j = 0; j < n; j++)
                output[offset + j] = (byte)(data[offset + j] ^ feedback[j]);
        }

        return output;
    }

    /// <summary>
    /// AES-128-CFB with a 128-bit feedback segment (CFB128, SP 800-38A), handling a partial final block.
    /// The feedback register takes the full ciphertext block after each full block.
    /// </summary>
    public static byte[] Cfb128(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data, bool encrypt)
    {
        if (iv.Length != BlockSize)
            throw new ArgumentException("CFB IV must be 16 bytes.", nameof(iv));

        var output = new byte[data.Length];
        Span<byte> feedback = stackalloc byte[BlockSize];
        iv.CopyTo(feedback);
        Span<byte> keystream = stackalloc byte[BlockSize];
        Span<byte> cipherBlock = stackalloc byte[BlockSize];

        using var aes = CreateEcb(key);
        for (int offset = 0; offset < data.Length; offset += BlockSize)
        {
            aes.EncryptEcb(feedback, keystream, PaddingMode.None);
            int n = Math.Min(BlockSize, data.Length - offset);
            for (int j = 0; j < n; j++)
            {
                byte input = data[offset + j];
                byte result = (byte)(input ^ keystream[j]);
                output[offset + j] = result;
                // Feedback always takes the ciphertext: on encrypt that is the output, on decrypt the input.
                cipherBlock[j] = encrypt ? result : input;
            }
            // Only full blocks feed forward; a partial final block ends the stream.
            if (n == BlockSize)
                cipherBlock.CopyTo(feedback);
        }

        return output;
    }

    /// <summary>Increment a 16-byte counter as a 128-bit big-endian integer, wrapping on overflow.</summary>
    public static void IncrementBigEndian(Span<byte> counter)
    {
        for (int i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0)
                break;
        }
    }

    /// <summary>Increment a 16-byte counter little-endian (byte 0 first, carry upward): the console's
    /// addition convention for both the CTR keystream and the GMAC nonce.</summary>
    public static void IncrementLittleEndian(Span<byte> counter)
    {
        for (int i = 0; i < counter.Length; i++)
        {
            if (++counter[i] != 0)
                break;
        }
    }
}
