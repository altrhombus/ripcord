using System.Security.Cryptography;
using Ripcord.Core.Net.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The A/V hot path: a cached payload block cipher and an allocation-free 128-bit IV add. The GMAC key rotates
/// every <see cref="HalyardPacketCrypto.RotationWindow"/> keystream offsets, and offsets arrive out of order,
/// so the key for an offset must not depend on what preceded it.
/// </summary>
public class PacketCryptoHotPathTests
{
    private static readonly byte[] AesKey = Convert.FromHexString("1a2b3c4ddeadbeef0011223344556677");
    private static readonly byte[] BaseIv = Convert.FromHexString("0102030405060708090a0b0c0d0e0f10");

    private static HalyardPacketCrypto NewCrypto() => new(AesKey, BaseIv);

    // ---- payload cipher: cached AES must equal a freshly-created one ----

    [Theory]
    [InlineData(0UL)]
    [InlineData(16UL)]
    [InlineData(45_000UL * 16)]          // at a rotation boundary
    [InlineData(45_000UL * 16 + 1_000)]  // just past one
    [InlineData(ulong.MaxValue / 2)]
    public void CryptPayload_MatchesTheUncachedReference(ulong keystreamOffset)
    {
        byte[] plaintext = RandomNumberGenerator.GetBytes(1_400);

        // Reference: a fresh Aes per call, via the allocating overload.
        Span<byte> nonce = stackalloc byte[HalyardPacketCrypto.BlockSize];
        using (var reference = NewCrypto())
        {
            reference.CtrNonce(keystreamOffset, nonce);
        }

        byte[] expected = AesKeystreamModes.Ctr(AesKey, nonce, plaintext, littleEndianCounter: true);

        using var crypto = NewCrypto();
        byte[] actual = plaintext.ToArray();
        crypto.CryptPayloadInPlace(keystreamOffset, actual);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void CryptPayloadInPlace_IsSymmetricAndReusableAcrossManyPackets()
    {
        // One instance serves many packets; no per-call state may leak between them.
        using var crypto = NewCrypto();

        for (int i = 0; i < 2_000; i++)
        {
            ulong keystreamOffset = (ulong)i * 1_360;
            byte[] original = RandomNumberGenerator.GetBytes(64 + (i % 900));
            byte[] buffer = original.ToArray();

            crypto.CryptPayloadInPlace(keystreamOffset, buffer);
            Assert.NotEqual(original, buffer);          // actually encrypted

            crypto.CryptPayloadInPlace(keystreamOffset, buffer);
            Assert.Equal(original, buffer);             // and symmetric
        }
    }

    [Fact]
    public void CryptPayload_AllocatingOverload_StillAgreesWithInPlace()
    {
        using var crypto = NewCrypto();
        byte[] plaintext = RandomNumberGenerator.GetBytes(512);

        byte[] viaAlloc = crypto.CryptPayload(1_234_567, plaintext);
        byte[] viaInPlace = plaintext.ToArray();
        crypto.CryptPayloadInPlace(1_234_567, viaInPlace);

        Assert.Equal(viaAlloc, viaInPlace);
    }

    // ---- GMAC key rotation: not cached, and correct across boundaries ----

    [Fact]
    public void GmacKey_ChangesAtEveryRotationBoundary()
    {
        using var crypto = NewCrypto();
        const ulong window = (ulong)HalyardPacketCrypto.RotationWindow;

        byte[] KeyAt(ulong keystreamOffset)
        {
            var k = new byte[HalyardPacketCrypto.BlockSize];
            crypto.GmacKey(keystreamOffset, k);
            return k;
        }

        // Within a window the key is stable; crossing a boundary it must change. An exact multiple of the
        // window still belongs to the window below it (HalyardPacketCrypto.WindowOf).
        Assert.Equal(KeyAt(0), KeyAt(window));
        Assert.NotEqual(KeyAt(window), KeyAt(window + 1));
        Assert.Equal(KeyAt(window + 1), KeyAt(window * 2));
        Assert.NotEqual(KeyAt(window * 2), KeyAt(window * 2 + 1));
    }

    [Fact]
    public void GmacKey_IsStableWhenKeystreamOffsetsArriveOutOfOrderAcrossABoundary()
    {
        // Reordered packets alternate between window n and n+1 around a boundary; the key depends only on the
        // keystream offset.
        using var crypto = NewCrypto();
        const ulong window = (ulong)HalyardPacketCrypto.RotationWindow;

        byte[] KeyAt(ulong keystreamOffset)
        {
            var k = new byte[HalyardPacketCrypto.BlockSize];
            crypto.GmacKey(keystreamOffset, k);
            return k;
        }

        byte[] beforeFirst = KeyAt(window);
        byte[] afterFirst = KeyAt(window + 1);

        // Alternate back and forth across the boundary several times.
        foreach (ulong keystreamOffset in (ulong[])[window + 1, window, window + 5, window - 3, window * 2, window])
        {
            byte[] expected = keystreamOffset <= window ? beforeFirst : KeyAt(keystreamOffset);
            Assert.Equal(expected, KeyAt(keystreamOffset));
        }

        // And the two originals still reproduce exactly.
        Assert.Equal(beforeFirst, KeyAt(window));
        Assert.Equal(afterFirst, KeyAt(window + 1));
    }

    [Fact]
    public void VerifyPacket_RoundTripsAcrossARotationBoundary()
    {
        // End-to-end: seal and verify on either side of a boundary with one long-lived crypto instance.
        using var crypto = NewCrypto();
        const ulong window = (ulong)HalyardPacketCrypto.RotationWindow;

        foreach (ulong keystreamOffset in (ulong[])[0, window - 16, window, window + 16, window * 3])
        {
            byte[] packet = RandomNumberGenerator.GetBytes(200);
            byte[] sealed_ = crypto.SealPacket(keystreamOffset, packet);

            Assert.True(crypto.VerifyPacket(keystreamOffset, sealed_), $"tag should verify at keystreamOffset {keystreamOffset}");

            // A tag from the wrong window must not verify.
            Assert.False(
                crypto.VerifyPacket(keystreamOffset + window, sealed_),
                $"a tag from keystreamOffset {keystreamOffset} must not verify one window later");
        }
    }

    // ---- IvAddFast must match the BigInteger reference exactly ----

    [Theory]
    [InlineData(0UL)]
    [InlineData(1UL)]
    [InlineData(0xFFUL)]
    [InlineData(ulong.MaxValue)]
    public void IvAddFast_MatchesBigIntegerReference_ForKnownAddends(ulong addend)
    {
        AssertIvAddAgrees(BaseIv, addend);
    }

    [Fact]
    public void IvAddFast_MatchesBigIntegerReference_AcrossTheCarryBoundary()
    {
        // The low half wrapping into the high half.
        byte[] iv = new byte[16];
        iv[0] = 0xFF; iv[1] = 0xFF; iv[2] = 0xFF; iv[3] = 0xFF;
        iv[4] = 0xFF; iv[5] = 0xFF; iv[6] = 0xFF; iv[7] = 0xFF; // low half all ones

        foreach (ulong addend in (ulong[])[1, 2, 0xFF, ulong.MaxValue])
        {
            AssertIvAddAgrees(iv, addend);
        }
    }

    [Fact]
    public void IvAddFast_MatchesBigIntegerReference_WhenTheWholeIvWraps()
    {
        // All-ones IV: adding anything wraps modulo 2^128, which the high half must do silently.
        byte[] iv = Enumerable.Repeat((byte)0xFF, 16).ToArray();
        foreach (ulong addend in (ulong[])[1, 42, ulong.MaxValue])
        {
            AssertIvAddAgrees(iv, addend);
        }
    }

    [Fact]
    public void IvAddFast_MatchesBigIntegerReference_OverRandomInputs()
    {
        for (int i = 0; i < 500; i++)
        {
            byte[] iv = RandomNumberGenerator.GetBytes(16);
            ulong addend = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
            AssertIvAddAgrees(iv, addend);
        }
    }

    private static void AssertIvAddAgrees(byte[] iv, ulong addend)
    {
        var viaBigInteger = new byte[16];
        HalyardPacketCrypto.IvAdd(iv, addend, viaBigInteger);

        var viaFast = new byte[16];
        HalyardPacketCrypto.IvAddFast(iv, addend, viaFast);

        Assert.Equal(
            Convert.ToHexString(viaBigInteger),
            Convert.ToHexString(viaFast));
    }

    [Fact]
    public void Nonces_AreUnchangedByTheFastPath()
    {
        // GmacNonce/CtrNonce use IvAddFast; their outputs must equal the BigInteger form.
        using var crypto = NewCrypto();

        // Allocated once outside the loop (CA2014): stackalloc inside a loop accumulates a frame per iteration.
        Span<byte> gmac = stackalloc byte[16];
        Span<byte> ctr = stackalloc byte[16];

        foreach (ulong keystreamOffset in (ulong[])[0, 16, 1_360, 45_000, 45_000UL * 16, ulong.MaxValue / 4])
        {
            crypto.GmacNonce(keystreamOffset, gmac);
            crypto.CtrNonce(keystreamOffset, ctr);

            var expectedGmac = new byte[16];
            var expectedCtr = new byte[16];
            HalyardPacketCrypto.IvAdd(BaseIv, keystreamOffset >> 4, expectedGmac);
            HalyardPacketCrypto.IvAdd(BaseIv, (keystreamOffset + 16) >> 4, expectedCtr);

            Assert.Equal(Convert.ToHexString(expectedGmac), Convert.ToHexString(gmac));
            Assert.Equal(Convert.ToHexString(expectedCtr), Convert.ToHexString(ctr));
        }
    }
}
