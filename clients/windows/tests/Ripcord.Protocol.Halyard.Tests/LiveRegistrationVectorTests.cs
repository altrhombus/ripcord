using System.Text;
using System.Text.Json;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Validates the v1 registration key exchange against captured ground truth: the variant lookup table plus
/// captured (request-context, PIN) → key and → response vectors.
///
/// <para>
/// Fixture: <c>docs/protocol/captures/registration_crypto_vectors.json</c> (gitignored). Skips when absent.
/// When present, the registration key exchange is [V] in this implementation, not only [V] in the Python
/// reference.
/// </para>
/// </summary>
public class LiveRegistrationVectorTests
{
    private static readonly string FixturePath = LocateFixture();

    [SkippableFact]
    public void RegistrationKey_ReproducesCapturedKeys()
    {
        var fx = LoadOrSkip();
        var kdf = new HalyardRegistrationKdf(
            new HalyardRegistrationSecrets(Hex.Bytes(fx.RegistrationTable!), fx.SelectorOffset));

        Assert.NotEmpty(fx.KeyVectors!);
        foreach (var v in fx.KeyVectors!)
        {
            var key = kdf.DeriveKey(Hex.Bytes(v.Context), v.Passcode);
            Assert.Equal(v.Key, Hex.String(key));   // derived from wire context + PIN == captured key
        }
    }

    /// <summary>
    /// The account ("web"/no-PIN) seed delivery, against a captured console reply: the console's own
    /// <c>customData1</c> and the seed the vendor client derived from it.
    ///
    /// <para>
    /// The ciphertext is 17 bytes for a 16-byte seed in every captured value, so the "first 16 bytes" rule is
    /// pinned here too.
    /// </para>
    /// </summary>
    [SkippableFact]
    public void AccountSeedDelivery_ReproducesTheConsolesDeliveredSeed()
    {
        var fx = LoadOrSkip();
        Skip.If(fx.SeedVectors is null or { Count: 0 }, "fixture carries no account seed-delivery vectors");

        foreach (var v in fx.SeedVectors!)
        {
            byte[] seed = HalyardAccountSeedDelivery.RecoverSeed(
                Hex.Bytes(v.Data1), Hex.Bytes(v.Data2), v.CustomData1, Hex.Bytes(fx.ContextKey!));

            Assert.Equal(v.ExpectSeed, Hex.String(seed));
        }
    }

    [SkippableFact]
    public void RegistrationResponse_DecryptsToPairingRecord()
    {
        var fx = LoadOrSkip();
        var kdf = new HalyardRegistrationKdf(
            new HalyardRegistrationSecrets(Hex.Bytes(fx.RegistrationTable!), fx.SelectorOffset));
        var cipher = new HalyardRegistrationCipher(kdf, Hex.Bytes(fx.ContextKey!));

        Assert.NotEmpty(fx.ResponseVectors!);
        foreach (var v in fx.ResponseVectors!)
        {
            var plain = cipher.DecryptWith(
                Hex.Bytes(v.Context), v.Passcode, Hex.Bytes(v.Material), Hex.Bytes(v.ResponseBody));
            var text = Encoding.ASCII.GetString(plain);
            Assert.Contains(v.ExpectContains!, text);

            // and the existing message parser turns it into a pairing record
            Assert.True(Common.Crypto.HalyardRegistrationMessage.TryParsePairingRecord(plain, out var record));
            Assert.NotNull(record);
        }
    }

    [SkippableFact]
    public void RegistrationResponse_RecoversCredentials_EvenWithWrongMaterial()
    {
        // The pairing credentials (PS5-RegistKey + RP-Key/companion) ride in CFB blocks 1+, which do not
        // depend on the IV material. Even with the wrong per-pairing material, only block 0 (the AP-Bssid
        // line) is affected, and the registkey and companion still decrypt and parse.
        var fx = LoadOrSkip();
        var kdf = new HalyardRegistrationKdf(
            new HalyardRegistrationSecrets(Hex.Bytes(fx.RegistrationTable!), fx.SelectorOffset));
        var cipher = new HalyardRegistrationCipher(kdf, Hex.Bytes(fx.ContextKey!));

        foreach (var v in fx.ResponseVectors!)
        {
            var plain = cipher.DecryptWith(
                Hex.Bytes(v.Context), v.Passcode, new byte[16] /* deliberately wrong material */,
                Hex.Bytes(v.ResponseBody));
            Assert.True(Common.Crypto.HalyardRegistrationMessage.TryParsePairingRecord(plain, out var record));
            Assert.NotNull(record);
            Assert.Equal(16, record!.Companion.Length);        // RP-Key recovered from an IV-free block
            Assert.NotEmpty(record.RegistrationKey);
        }
    }

    [SkippableFact]
    public void BuildRequest_RoundTrips_ConsoleSideRecovery()
    {
        // The send side: BuildRequest scatters the wrapped material into the context. The console recovers it
        // (GatherWrapped -> UnwrapMaterial), derives the same key, and decrypts the field.
        var fx = LoadOrSkip();
        Skip.If(fx.MaterialWrapTable is null, "Material wrap table absent from fixture (send-side path not exercised).");

        var kdf = new HalyardRegistrationKdf(new HalyardRegistrationSecrets(
            Hex.Bytes(fx.RegistrationTable!), fx.SelectorOffset, Hex.Bytes(fx.MaterialWrapTable!)));
        var cipher = new HalyardRegistrationCipher(kdf, Hex.Bytes(fx.ContextKey!));

        const string passcode = "48169600";
        // Read from its home: NOTICE keeps Client-Type to an inventory of two.
        byte[] fieldPlain = Encoding.ASCII.GetBytes(
            $"Client-Type: {Common.Crypto.HalyardRegistrationMessage.ClientTypeHex}\r\nNp-AccountId: AAAAAAAAAAA=\r\n");

        var exchange = cipher.BuildRequest(passcode, fieldPlain);

        // Split the body as the console does: [0x1e0 context][field].
        var context = exchange.RequestBody.AsSpan(0, HalyardRegistrationCipher.ContextLength).ToArray();
        var field = exchange.RequestBody.AsSpan(HalyardRegistrationCipher.ContextLength).ToArray();

        // Console side: recover the material from the transmitted context alone, then decrypt the field.
        byte[] material = cipher.RecoverMaterial(context);
        byte[] recovered = cipher.DecryptWith(context, HalyardRegistrationKdf.ParsePasscode(passcode), material, field);

        Assert.Equal(fieldPlain, recovered);
    }

    private static Fixture LoadOrSkip()
    {
        Skip.IfNot(File.Exists(FixturePath),
            $"Captures-folder fixture not present ({FixturePath}). Run gen_registration_fixture.py in captures/ to enable.");
        return JsonSerializer.Deserialize<Fixture>(File.ReadAllText(FixturePath), JsonOpts)
               ?? throw new InvalidOperationException("Fixture failed to deserialize.");
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static string LocateFixture()
    {
        // Explicit override first, matching the production loader's RIPCORD_REGIST_FIXTURE.
        string? env = Environment.GetEnvironmentVariable("RIPCORD_REGIST_FIXTURE");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
            return env;

        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 12 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "docs", "protocol", "captures", "registration_crypto_vectors.json");
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.Combine(AppContext.BaseDirectory, "registration_crypto_vectors.json"); // absent -> skip
    }

    private sealed class Fixture
    {
        public string? RegistrationTable { get; set; }
        public string? MaterialWrapTable { get; set; }
        public int SelectorOffset { get; set; }
        public string? ContextKey { get; set; }
        public List<KeyVector>? KeyVectors { get; set; }
        public List<ResponseVector>? ResponseVectors { get; set; }
        public List<SeedVector>? SeedVectors { get; set; }
    }

    /// <summary>
    /// One account-route seed delivery as captured: the client's ephemeral <c>data1</c>/<c>data2</c> from the
    /// cloud command, the console's <c>customData1</c> from the push channel, and the seed the vendor client
    /// derived from them.
    /// </summary>
    private sealed class SeedVector
    {
        public string Source { get; set; } = "";
        public string Data1 { get; set; } = "";
        public string Data2 { get; set; } = "";
        public string CustomData1 { get; set; } = "";
        public string ExpectSeed { get; set; } = "";
    }

    private sealed class KeyVector
    {
        public string Context { get; set; } = "";
        public uint Passcode { get; set; }
        public string Key { get; set; } = "";
    }

    private sealed class ResponseVector
    {
        public string Context { get; set; } = "";
        public uint Passcode { get; set; }
        public string Material { get; set; } = "";
        public string ResponseBody { get; set; } = "";
        public string? ExpectContains { get; set; }
    }
}
