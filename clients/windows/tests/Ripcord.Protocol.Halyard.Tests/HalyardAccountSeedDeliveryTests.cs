using System.Security.Cryptography;
using System.Text;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The account ("web"/no-PIN) registration seed delivery: the console delivers the 16-byte registration seed
/// encrypted over the PSN cloud, field-encrypted with the client's ephemeral <c>data1</c>/<c>data2</c> and
/// shipped as the double-base64 <c>customData1</c> push value. These pin the wire encoding and the
/// seal/recover round trip against the bundled interop constants.
/// </summary>
public sealed class HalyardAccountSeedDeliveryTests
{
    // ---- customData1 wire encoding (double-base64) ----

    [Fact]
    public void CustomData1_IsDoubleBase64_RoundTrips()
    {
        byte[] ciphertext = RandomNumberGenerator.GetBytes(17);
        string wire = HalyardAccountSeedDelivery.EncodeCustomData1(ciphertext);

        // The outer layer is base64 of an ASCII base64 string, not of the raw bytes.
        string inner = Encoding.ASCII.GetString(Convert.FromBase64String(wire));
        Assert.Equal(Convert.ToBase64String(ciphertext), inner);

        Assert.Equal(ciphertext, HalyardAccountSeedDelivery.DecodeCustomData1(wire));
    }

    // ---- seal (console side) -> recover (client side) round-trip ----

    [SkippableFact]
    public void SealThenRecover_ReturnsTheSeed()
    {
        byte[] contextKey = BundledContextKeyOrSkip();
        var (data1, data2) = HalyardAccountSeedDelivery.GenerateEphemeralKeyMaterial();
        byte[] seed = RandomNumberGenerator.GetBytes(16);

        // Console: field-encrypt the seed with the client's data1/data2, ship as customData1.
        byte[] ciphertext = HalyardAccountSeedDelivery.SealSeed(data1, data2, seed, contextKey);
        string customData1 = HalyardAccountSeedDelivery.EncodeCustomData1(ciphertext);

        // Client: decode customData1 and field-decrypt with the same data1/data2.
        byte[] recovered = HalyardAccountSeedDelivery.RecoverSeed(data1, data2, customData1, contextKey);

        Assert.Equal(seed, recovered);
    }

    [Fact]
    public void GenerateEphemeralKeyMaterial_ProducesDistinct16ByteValues()
    {
        var (a1, a2) = HalyardAccountSeedDelivery.GenerateEphemeralKeyMaterial();
        var (b1, _) = HalyardAccountSeedDelivery.GenerateEphemeralKeyMaterial();
        Assert.Equal(16, a1.Length);
        Assert.Equal(16, a2.Length);
        Assert.NotEqual(a1, a2);   // key != material
        Assert.NotEqual(a1, b1);   // fresh per call
    }

    [SkippableFact]
    public void RecoverSeed_RejectsWrongData1()
    {
        byte[] contextKey = BundledContextKeyOrSkip();
        var (data1, data2) = HalyardAccountSeedDelivery.GenerateEphemeralKeyMaterial();
        byte[] seed = RandomNumberGenerator.GetBytes(16);
        byte[] ciphertext = HalyardAccountSeedDelivery.SealSeed(data1, data2, seed, contextKey);

        byte[] wrongData1 = (byte[])data1.Clone();
        wrongData1[0] ^= 0xFF;
        byte[] recovered = HalyardAccountSeedDelivery.RecoverSeed(wrongData1, data2, ciphertext, contextKey);

        Assert.NotEqual(seed, recovered);   // a wrong key gives garbage, not the seed
    }

    private static byte[] BundledContextKeyOrSkip()
    {
        byte[]? bundled = HalyardInteropConstants.RegistrationContextKey(HalyardConsolePlatform.Ps5);
        Skip.If(bundled is null, "Build omitted the interop constants (-p:BundleInteropConstants=false).");
        return bundled!;
    }
}
