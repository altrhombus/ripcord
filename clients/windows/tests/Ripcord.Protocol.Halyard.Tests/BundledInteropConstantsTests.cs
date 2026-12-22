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
    public void Control_BundleParsesIntoUsableSecrets()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        var secrets = HalyardInteropConstants.Control();
        Assert.NotNull(secrets);

        // Both KDF tables are the full 32 x 16-byte entry set.
        Assert.Equal(HalyardControlSecrets.KdfTableLength, secrets!.KdfTable1.Length);
        Assert.Equal(HalyardControlSecrets.KdfTableLength, secrets.KdfTable2.Length);

        // The PS4 (mode-0) pair ships too, at the same shape.
        Assert.True(secrets.HasPs4Tables, "Bundle is missing the PS4 control-KDF tables.");
        Assert.Equal(HalyardControlSecrets.KdfTableLength, secrets.Ps4KdfTable1.Length);
        Assert.Equal(HalyardControlSecrets.KdfTableLength, secrets.Ps4KdfTable2.Length);

        // Every table entry is addressable.
        for (int i = 0; i < HalyardControlSecrets.KdfTableEntryCount; i++)
        {
            Assert.Equal(HalyardControlSecrets.KdfTableEntrySize, secrets.KdfTable1Entry(i).Length);
            Assert.Equal(HalyardControlSecrets.KdfTableEntrySize, secrets.KdfTable2Entry(i).Length);
            Assert.Equal(HalyardControlSecrets.KdfTableEntrySize, secrets.Ps4KdfTable1Entry(i).Length);
            Assert.Equal(HalyardControlSecrets.KdfTableEntrySize, secrets.Ps4KdfTable2Entry(i).Length);
        }

        // All four context keys present and 16 bytes, for both selector paths.
        foreach (int codec in new[] { 0, 1 })
        {
            foreach (int version in new[] { 0, 1 })
            {
                Assert.Equal(16, secrets.ContextKeys.Select(codec, version).Length);
            }
        }
    }

    [SkippableFact]
    public void Control_BundleDrivesTheRealKdf()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        // Fixed, meaningless inputs must give full-length outputs that differ from each other and from the
        // inputs. No value is pinned.
        var kdf = new HalyardControlKdf(HalyardInteropConstants.Control()!);
        byte[] nonce = new byte[16];
        byte[] companion = new byte[16];
        for (int i = 0; i < 16; i++) { nonce[i] = (byte)(i + 1); companion[i] = (byte)(0x40 + i); }

        (byte[] key, byte[] material) = kdf.Derive(nonce, companion);

        Assert.Equal(16, key.Length);
        Assert.Equal(16, material.Length);
        Assert.NotEqual(key, material);
        Assert.NotEqual(companion, key);   // a table of zeros would fail this
        Assert.NotEqual(nonce, material);
    }

    [SkippableFact]
    public void Control_BundlePs4KdfReproducesKnownVector()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        // Regression pin for the committed PS4 (mode-0) tables: fixed synthetic inputs, not captured material,
        // must derive this exact key and material. The vector came from our analysis of FUN_1fdd80.
        var kdf = new HalyardControlKdf(HalyardInteropConstants.Control()!);
        byte[] nonce = new byte[16];
        byte[] companion = new byte[16];
        for (int i = 0; i < 16; i++) { nonce[i] = (byte)(i + 1); companion[i] = (byte)(0x40 + i); }

        (byte[] key, byte[] material) = kdf.Derive(nonce, companion, versionSelector: 0);

        Assert.Equal("fdd31916093feda417f6db1f4b0d8f00", Convert.ToHexString(key).ToLowerInvariant());
        Assert.Equal("e879b99b1199286eb22514b8b4703ae1", Convert.ToHexString(material).ToLowerInvariant());
    }

    [SkippableFact]
    public void Registration_BundleRoundTripsAPairingRequest()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        var bundled = HalyardInteropConstants.Registration();
        Assert.NotNull(bundled);

        var (secrets, contextKey, versionSelector) = bundled!.Value;
        Assert.Equal(HalyardRegistrationSecrets.TableLength, secrets.Table.Length);
        Assert.Equal(16, contextKey.Length);
        Assert.True(secrets.SelectorOffset > 0);
        Assert.Equal(1, versionSelector); // PS5

        // The send path needs the wrap table; without it BuildRequest throws.
        Assert.False(secrets.MaterialWrapTable.IsEmpty, "Bundle is missing the material wrap table.");

        RoundTrip(new HalyardRegistrationCipher(new HalyardRegistrationKdf(secrets, versionSelector), contextKey));
    }

    [SkippableFact]
    public void Registration_BundleRoundTripsAPs4PairingRequest()
    {
        Skip.IfNot(HalyardInteropConstants.IsBundled, "Build omitted the interop constants bundle.");

        var bundled = HalyardInteropConstants.Registration(HalyardConsolePlatform.Ps4);
        Skip.If(bundled is null, "Bundle omits the PS4 registration tables.");

        var (secrets, contextKey, versionSelector) = bundled!.Value;
        Assert.Equal(0, versionSelector); // PS4
        Assert.True(secrets.HasPs4Tables, "PS4 tables should be present when the PS4 bundle resolves.");
        Assert.Equal(16, contextKey.Length);

        // The PS4 context key is B_eq_0 (selectorZero), distinct from PS5 registration's B_eq_1.
        var ps5 = HalyardInteropConstants.Registration()!.Value;
        Assert.NotEqual(Convert.ToHexString(ps5.ContextKey), Convert.ToHexString(contextKey));

        // The same round trip through the PS4 tables and bias (versionSelector 0).
        RoundTrip(new HalyardRegistrationCipher(new HalyardRegistrationKdf(secrets, versionSelector), contextKey));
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

    // Builds a request, then recovers the field from the transmitted context as the console would.
    private static void RoundTrip(HalyardRegistrationCipher cipher)
    {
        const string passcode = "12345678";
        byte[] plaintext = System.Text.Encoding.ASCII.GetBytes("Client-Type: test\r\n");

        var exchange = cipher.BuildRequest(passcode, plaintext);
        var context = exchange.RequestBody.AsSpan(0, HalyardRegistrationCipher.ContextLength).ToArray();
        var field = exchange.RequestBody.AsSpan(HalyardRegistrationCipher.ContextLength).ToArray();

        byte[] material = cipher.RecoverMaterial(context);
        byte[] recovered = cipher.DecryptWith(context, HalyardRegistrationKdf.ParsePasscode(passcode), material, field);

        Assert.Equal(plaintext, recovered);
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
    /// <c>Client-Type</c>'s one home is the bundle's <c>clientType</c>. The dotnet client generates
    /// <see cref="HalyardRegistrationMessage.ClientTypeHex"/> from it at build time, and the C core keeps one
    /// literal in <c>ports/libripcord/session/halyard_regist_message.h</c>, which this test holds to the bundle.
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

        Assert.True(string.Equals(home, HalyardRegistrationMessage.ClientTypeHex, StringComparison.OrdinalIgnoreCase),
            "HalyardRegistrationMessage.ClientTypeHex differs from the bundle's clientType. It is generated from the "
            + "bundle at build time (RipcordGenerateClientType in Ripcord.Protocol.Halyard.Common.csproj); a stale "
            + "obj folder is the likely cause.");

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
    /// Rust engine reads the bundle's key, and the dotnet client's literal is generated into <c>obj/</c>.
    /// </summary>
    [SkippableFact]
    public void ClientType_HasNoHomeOutsideTheBundle()
    {
        string root = RepoRoot();
        string buildScript = Path.Combine(root, "engine", "ripcord-proto", "build.rs");
        Skip.IfNot(File.Exists(buildScript), "No engine/ tree in this checkout.");
        Assert.Contains("\"clientType\"", File.ReadAllText(buildScript), StringComparison.Ordinal);

        string value = HalyardRegistrationMessage.ClientTypeHex;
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
