using System.Text;
using System.Text.Json;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The account ("web"/no-PIN) route's key path, against three captured sessions: the seed recovery and the
/// transport key <c>seed XOR registrationTable[selector]</c>, checked on the console's own bytes.
///
/// <para>
/// Each vector pairs the cloud half with the wire half of one session: the <c>data1</c>/<c>data2</c> the
/// client sent in the <c>commands</c> call, the <c>customData1</c> the console published in reply, and the
/// <c>/sess/rgst</c> request body that client then sent (480-byte context + 107-byte encrypted field).
/// </para>
///
/// <para>
/// Fixture: <c>docs/protocol/captures/account_key_path_vectors.json</c> (gitignored, real per-session
/// material). Skips when absent.
/// </para>
/// </summary>
public class LiveAccountKeyPathVectorTests
{
    private static readonly string CRLF = new([(char)13, (char)10]);

    [SkippableFact]
    public void RecoverMaterial_ReproducesTheMaterialTheCapturedClientUsed()
    {
        // The PIN-route vectors carry the material alongside the context that wraps it, so this checks the
        // unwrap directly.
        string path = Path.Combine(
            RepoRoot(), "docs", "protocol", "captures", "registration_crypto_vectors.json");
        Skip.IfNot(File.Exists(path), $"Captures-folder fixture not present: {path}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        HalyardRegistrationCipher cipher = CipherOrSkip(out _);

        foreach (JsonElement v in doc.RootElement.GetProperty("ResponseVectors").EnumerateArray())
        {
            byte[] context = Convert.FromHexString(v.GetProperty("Context").GetString()!);
            byte[] expected = Convert.FromHexString(v.GetProperty("Material").GetString()!);

            Assert.Equal(expected, cipher.RecoverMaterial(context));
        }
    }

    [SkippableFact]
    public void TheSeedFromTheCloud_DerivesTheKeyThatDecryptsTheSameSessionsRequest()
    {
        // The seed recovered from the console's customData1 derives a key that decrypts the same session's
        // captured request field. Asserted over the whole field: the cipher is AES-128-CFB128, so the first
        // block checks the IV and the rest checks the key derivation.
        Fixture fx = LoadOrSkip();
        HalyardRegistrationCipher cipher = CipherOrSkip(out var bundled);

        Assert.Equal(3, fx.Vectors!.Count);
        foreach (Vector v in fx.Vectors)
        {
            byte[] plain = DecryptCapturedField(cipher, bundled, v);
            string text = Encoding.ASCII.GetString(plain);

            // First block included. With the PIN route's material wrap in place of the account route's,
            // bytes 0..15 decrypt to noise, which the console answers with 403 / 80108b09.
            Assert.StartsWith("Client-Type: " + HalyardRegistrationMessage.ClientTypeHex + CRLF, text);
            Assert.Contains("Np-AccountId: ", text);
            Assert.EndsWith(CRLF, text);
        }
    }

    [SkippableFact]
    public void TheFieldIvNowMatchesTheOneTheCapturedSenderUsed()
    {
        // The IV each captured sender used was solved from C0 = P0 XOR E_K(IV), with P0 known because the
        // field always begins "Client-Type: ". Our derivation must reproduce the fixture's values, which it
        // does only with the account route's own material wrap. Skips a vector with no solvedFieldIv.
        Fixture fx = LoadOrSkip();
        HalyardRegistrationCipher cipher = CipherOrSkip(out var bundled);

        foreach (Vector v in fx.Vectors!)
        {
            Skip.If(string.IsNullOrEmpty(v.SolvedFieldIv), "Fixture predates solvedFieldIv.");

            byte[] context = Convert.FromHexString(v.Context!);
            byte[] ours = HalyardFieldIv.Derive(
                bundled.ContextKey,
                cipher.RecoverAccountMaterial(context),
                HalyardRegistrationCipher.FieldCounter);

            Assert.Equal(Convert.FromHexString(v.SolvedFieldIv!), ours);
        }
    }

    [SkippableFact]
    public void TheTwoRoutesWrapTheMaterialDifferently()
    {
        // The account transform and the PIN transform yield different material from the same context, so
        // they must stay separate. Unifying them breaks one route with a 403 on a well-formed request.
        Fixture fx = LoadOrSkip();
        HalyardRegistrationCipher cipher = CipherOrSkip(out _);

        foreach (Vector v in fx.Vectors!)
        {
            byte[] context = Convert.FromHexString(v.Context!);
            Assert.NotEqual(cipher.RecoverMaterial(context), cipher.RecoverAccountMaterial(context));
        }
    }

    private static byte[] DecryptCapturedField(
        HalyardRegistrationCipher cipher,
        (HalyardRegistrationSecrets Secrets, byte[] ContextKey, int VersionSelector) bundled,
        Vector v)
    {
        byte[] seed = HalyardAccountSeedDelivery.RecoverSeed(
            Convert.FromBase64String(v.Data1!),
            Convert.FromBase64String(v.Data2!),
            HalyardAccountSeedDelivery.DecodeCustomData1(v.CustomData1!),
            bundled.ContextKey);

        byte[] context = Convert.FromHexString(v.Context!);
        return cipher.DecryptAccountField(
            context, seed, cipher.RecoverAccountMaterial(context), Convert.FromHexString(v.RequestField!));
    }

    private static HalyardRegistrationCipher CipherOrSkip(
        out (HalyardRegistrationSecrets Secrets, byte[] ContextKey, int VersionSelector) bundled)
    {
        var b = HalyardInteropConstants.Registration(HalyardConsolePlatform.Ps5);
        Skip.If(b is null, "Build omitted the interop constants (-p:BundleInteropConstants=false).");
        bundled = b!.Value;
        return new HalyardRegistrationCipher(
            new HalyardRegistrationKdf(bundled.Secrets, bundled.VersionSelector), bundled.ContextKey);
    }

    private static Fixture LoadOrSkip()
    {
        string path = Path.Combine(
            RepoRoot(), "docs", "protocol", "captures", "account_key_path_vectors.json");
        Skip.IfNot(File.Exists(path), $"Captures-folder fixture not present: {path}");
        return JsonSerializer.Deserialize<Fixture>(
                   File.ReadAllText(path),
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidOperationException("Fixture failed to deserialize.");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ripcord.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    private sealed class Fixture
    {
        public List<Vector>? Vectors { get; set; }
    }

    private sealed class Vector
    {
        public string? Source { get; set; }
        public string? Context { get; set; }
        public string? RequestField { get; set; }
        public string? Data1 { get; set; }
        public string? Data2 { get; set; }
        public string? CustomData1 { get; set; }
        public string? SolvedFieldIv { get; set; }
    }
}
