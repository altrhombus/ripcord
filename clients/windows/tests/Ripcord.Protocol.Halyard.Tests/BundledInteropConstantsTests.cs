using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Session;
using System.Text.RegularExpressions;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The bundled interop constants parse into usable secrets, so a clone with no local fixture can pair and
/// stream. These assert shape, never values. All skip when the build omitted the bundle
/// (<c>-p:BundleInteropConstants=false</c>), a supported configuration.
/// </summary>
public class BundledInteropConstantsTests
{
    [SkippableFact]
    public void Registration_BundleCarriesAContextKeyPerFamily()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        byte[]? ps5 = HalyardInteropConstants.RegistrationContextKey();
        Assert.NotNull(ps5);
        Assert.Equal(16, ps5!.Length);

        byte[]? ps4 = HalyardInteropConstants.RegistrationContextKey(HalyardConsolePlatform.Ps4);
        Skip.If(ps4 is null, "Bundle omits the PS4 registration tables.");
        Assert.Equal(16, ps4!.Length);

        // The PS4 context key is B_eq_0 (selectorZero), distinct from PS5 registration's B_eq_1.
        Assert.NotEqual(Convert.ToHexString(ps5), Convert.ToHexString(ps4));
    }

    [SkippableFact]
    public void Registration_BundleCarriesTheV2RegistrationAuthKey()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        // The v2 PS5 registration-authentication key is present, 16 bytes and not all zero. Shape only: the
        // bundle is the value's one home (NOTICE, "Interoperability constants").
        byte[]? key = HalyardInteropConstants.RegistrationAuthKey();
        Assert.NotNull(key);
        Assert.Equal(16, key!.Length);
        Assert.NotEqual(new byte[16], key);
    }

    [SkippableFact]
    public void Bundle_CarriesNoLiveVectorMaterial()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        // The bundle carries only the generic tables: nothing tied to a specific console or account.
        using var stream = typeof(HalyardInteropConstants).Assembly
            .GetManifestResourceStream("Ripcord.Protocol.Halyard.Data.halyard-v1-constants.json");
        Assert.NotNull(stream);
        string json = new StreamReader(stream!).ReadToEnd();

        // Per-console and per-account material. Wider than the vector-file field names: it also covers
        // identifiers a regeneration could sweep in.
        foreach (string forbidden in new[]
                 {
                     "companion", "nonce", "passcode", "responseBody", "plaintext", "ciphertext",
                     "ctrlHandshake", "kdfVectors", "fieldVectors", "keyVectors", "Np-Account", "RP-Did", "RP-Auth",
                     "registkey", "registrationKey", "sessionKey", "deviceId", "duid", "accountId", "handshakeKey",
                     // snake_case twins
                     "regist_key", "session_key", "device_id", "account_id", "handshake_key",
                     // AP-Bssid and AP-Name are a Wi-Fi BSSID and SSID carried by the registration response.
                     "AP-Bssid", "AP-Name", "RP-Key", "mac", "hostId", "host_id", "onlineId", "online_id",
                     "seed", "skey", "customData1", "MachineGuid", "nickname",
                 })
        {
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// <c>Client-Type</c>'s one home is the bundle's <c>clientType</c>. The engine reads it at build time, the
    /// dotnet client carries no copy, and the C core keeps one literal in
    /// <c>ports/libripcord/session/halyard_regist_message.h</c>, which this test holds to the bundle.
    /// A wrong value corrupts the first 16 bytes of the encrypted registration field, and the console answers
    /// 403 / 80108b09. Values are compared with each other, never asserted.
    /// </summary>
    [SkippableFact]
    public void ClientType_EveryImplementationAgreesWithTheBundle()
    {
        string bundlePath = Path.Combine(RepoRoot(), "engine", "data", "halyard-v1-constants.json");
        Assert.True(File.Exists(bundlePath), "The interop constants bundle is not at " + bundlePath + ".");
        using var bundle = System.Text.Json.JsonDocument.Parse(File.ReadAllText(bundlePath));
        Assert.True(bundle.RootElement.TryGetProperty("clientType", out var clientType),
            "The bundle has no clientType. It is Client-Type's one home; registration cannot be built without it.");
        string home = clientType.GetString() ?? "";

        Assert.Matches("^[0-9a-fA-F]{64}$", home);

        string header = Path.Combine(RepoRoot(), "ports", "libripcord", "session", "halyard_regist_message.h");
        Skip.IfNot(Directory.Exists(Path.Combine(RepoRoot(), "ports", "libripcord")), "No ports/libripcord/ tree in this checkout.");
        Assert.True(File.Exists(header),
            "ports/libripcord/ is present but its registration header is not, at " + header + ". The C core's "
            + "Client-Type copy has moved; point this test at it rather than deleting it.");
        Match found = Regex.Match(File.ReadAllText(header), "HALYARD_REGIST_CLIENT_TYPE_HEX" + @"[^""]*""([0-9a-fA-F]+)""");
        Assert.True(found.Success,
            "no HALYARD_REGIST_CLIENT_TYPE_HEX definition found in " + header + " - it was renamed or reshaped, and "
            + "this test now checks nothing.");
        Assert.True(string.Equals(found.Groups[1].Value, home, StringComparison.OrdinalIgnoreCase),
            "The C core's Client-Type disagrees with the bundle, so the ports cannot register. Copy the bundle's "
            + "clientType into " + header + ".");
    }

    /// <summary>
    /// No other committed file holds <c>Client-Type</c>: only the bundle and the C core's checked copy. The
    /// Rust engine reads the bundle's key, and the dotnet client carries none.
    /// </summary>
    [SkippableFact]
    public void ClientType_HasNoHomeOutsideTheBundle()
    {
        string root = RepoRoot();
        string buildScript = Path.Combine(root, "engine", "ripcord-proto", "build.rs");
        Skip.IfNot(File.Exists(buildScript), "No engine/ tree in this checkout.");
        Assert.Contains("\"clientType\"", File.ReadAllText(buildScript), StringComparison.Ordinal);

        using var bundle = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, "engine", "data", "halyard-v1-constants.json")));
        string value = bundle.RootElement.GetProperty("clientType").GetString() ?? "";
        Assert.Matches("^[0-9a-fA-F]{64}$", value);
        string[] allowed =
        [
            Path.Combine("engine", "data", "halyard-v1-constants.json"),
            Path.Combine("ports", "libripcord", "session", "halyard_regist_message.h"),
        ];
        string[] extensions = [".rs", ".toml", ".swift", ".cs", ".c", ".h", ".md", ".json", ".py", ".csproj", ".props", ".xcconfig", ".pbxproj"];
        string[] skipped = ["target", "bin", "obj", "build", "DerivedData", "captures", "third-party", ".git", ".vs"];
        foreach (string tree in new[] { "engine", "clients", "ports", "tools" })
        {
            string dir = Path.Combine(root, tree);
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(root, file);
                if (rel.Split(Path.DirectorySeparatorChar).Any(s => skipped.Contains(s))
                    || !extensions.Contains(Path.GetExtension(file))
                    || allowed.Contains(rel))
                {
                    continue;
                }
                Assert.False(File.ReadAllText(file).Contains(value, StringComparison.OrdinalIgnoreCase),
                    rel + " carries a literal copy of Client-Type. Its one home is the bundle's clientType; read it "
                    + "from there (NOTICE, Interoperability constants).");
            }
        }
    }

    /// <summary>Locates the repository root by walking up to the solution file.</summary>
    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ripcord.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir is not null, "could not locate the repository root (no Ripcord.slnx above the test binary)");
        return dir!.FullName;
    }
}
