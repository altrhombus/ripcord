using System.Security.Cryptography;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Pins the form of the rotating GMAC key against the spec, independently recomputed. The form itself is
/// <b>[V]</b> on the wire (<c>ps5-remoteplay-v1-spec.md</c> §5.4); this is a regression guard.
///
/// <para>Window ≥ 1 re-folds <c>key0</c>, the already-folded window-0 GMAC key, with an incrementing IV. The
/// mistake is to fold <c>aes_key</c> instead: that authenticates window 0 and rejects every packet after it,
/// and still passes the boundary tests.</para>
/// </summary>
public class GmacRotationFormTests
{
    private static readonly byte[] AesKey = Convert.FromHexString("a1b2c3d4e5f60718293a4b5c6d7e8f90");
    private static readonly byte[] BaseIv = Convert.FromHexString("0f1e2d3c4b5a69788796a5b4c3d2e1f0");

    /// <summary>The first rotation, the second, one deep in a run, and a late window.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(37)]
    [InlineData(222)]
    [InlineData(223)]
    public void TheRotatedKeyMatchesTheSpecFormula(long window)
    {
        using var crypto = new HalyardPacketCrypto(AesKey, BaseIv);

        // One buffer, reused: a stackalloc inside the loop grows the frame on every iteration (CA2014).
        Span<byte> actual = stackalloc byte[16];
        string expected = Hex.String(Expected(window));

        // Sample inside the window, not only its first unit: the whole window shares one key.
        foreach (ulong keystreamOffset in Positions(window))
        {
            crypto.GmacKey(keystreamOffset, actual);

            Assert.Equal(expected, Hex.String(actual.ToArray()));
        }
    }

    /// <summary>
    /// The wrong form, folding <c>aes_key</c>, is asserted to disagree.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(223)]
    public void FoldingTheAesKeyInsteadOfKey0_IsTheOldBugAndMustNotMatch(long window)
    {
        using var crypto = new HalyardPacketCrypto(AesKey, BaseIv);

        Span<byte> actual = stackalloc byte[16];
        crypto.GmacKey((ulong)(window * HalyardPacketCrypto.RotationWindow + 1), actual);

        byte[] superseded = Fold(Concat(AesKey, IvAdd(BaseIv, window * HalyardPacketCrypto.RotationFactor)));

        Assert.NotEqual(Hex.String(superseded), Hex.String(actual.ToArray()));
    }

    [Fact]
    public void WindowZeroUsesTheFoldedBaseKeyDirectly()
    {
        using var crypto = new HalyardPacketCrypto(AesKey, BaseIv);

        Span<byte> actual = stackalloc byte[16];
        crypto.GmacKey(0, actual);

        Assert.Equal(Hex.String(Fold(Concat(AesKey, BaseIv))), Hex.String(actual.ToArray()));
    }

    private static IEnumerable<ulong> Positions(long window)
    {
        // Window n spans (n*45000, (n+1)*45000]: an exact multiple still belongs to the window below it
        // (HalyardPacketCrypto.WindowOf). Window 0 also holds keystream offset 0.
        long start = window * HalyardPacketCrypto.RotationWindow;

        if (window == 0) yield return 0;
        yield return (ulong)(start + 1);                                        // first unit of the window
        yield return (ulong)(start + 16);
        yield return (ulong)(start + HalyardPacketCrypto.RotationWindow / 2);
        yield return (ulong)(start + HalyardPacketCrypto.RotationWindow);        // last unit before rotating
    }

    /// <summary>The spec's formula, written out from §5.4 and not called into the implementation.</summary>
    private static byte[] Expected(long window)
    {
        byte[] key0 = Fold(Concat(AesKey, BaseIv));

        return window == 0
            ? key0
            : Fold(Concat(key0, IvAdd(BaseIv, window * HalyardPacketCrypto.RotationFactor)));
    }

    /// <summary><c>sha256_fold(x) = SHA-256(x)[0:16] XOR SHA-256(x)[16:32]</c>.</summary>
    private static byte[] Fold(byte[] input)
    {
        byte[] hash = SHA256.HashData(input);
        byte[] folded = new byte[16];

        for (int i = 0; i < 16; i++) folded[i] = (byte)(hash[i] ^ hash[i + 16]);

        return folded;
    }

    /// <summary><c>iv_add(iv, n)</c>: little-endian 128-bit addition, wrapping.</summary>
    private static byte[] IvAdd(byte[] iv, long n)
    {
        byte[] result = (byte[])iv.Clone();
        ulong carry = (ulong)n;

        for (int i = 0; i < result.Length && carry != 0; i++)
        {
            ulong sum = result[i] + (carry & 0xFF);
            result[i] = (byte)sum;
            carry >>= 8;
            carry += sum >> 8;
        }

        return result;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        byte[] result = new byte[a.Length + b.Length];
        a.CopyTo(result, 0);
        b.CopyTo(result, a.Length);

        return result;
    }
}
