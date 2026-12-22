using Ripcord.Core.Platform;
using Ripcord.Presentation.Halyard.Pairing;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Registration-cipher resolution: which source of the v1 interop constants wins, and what the user is told
/// when one loses. The <c>source</c> strings are shown verbatim on a pairing failure, so they are contract.
///
/// <para>
/// These tests set <c>RIPCORD_REGIST_FIXTURE</c>, which is process-global, and each restores it.
/// </para>
/// </summary>
public class HalyardRegistrationCipherResolverTests : IDisposable
{
    private const string FixtureEnvVar = "RIPCORD_REGIST_FIXTURE";

    private readonly string _dir;
    private readonly string _configDir;
    private readonly string _emptyBaseDir;
    private readonly string? _savedEnv;

    public HalyardRegistrationCipherResolverTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"ripcord-regist-{Guid.NewGuid():N}");
        _configDir = Path.Combine(_dir, "config");
        _emptyBaseDir = Path.Combine(_dir, "base");
        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_emptyBaseDir);

        // Saved so a developer's own value does not decide these tests.
        _savedEnv = Environment.GetEnvironmentVariable(FixtureEnvVar);
        Environment.SetEnvironmentVariable(FixtureEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FixtureEnvVar, _savedEnv);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FixedPaths(string dir) : IPlatformPaths
    {
        public string ConfigDirectory { get; } = dir;
        public string DataDirectory { get; } = dir;
        public string StateDirectory { get; } = dir;
    }

    /// <summary>A resolver whose three fixture sources are all under our control.</summary>
    private HalyardRegistrationCipherResolver NewResolver()
        => new(new FixedPaths(_configDir), _emptyBaseDir);

    private static string Hex(int length, byte seed)
        => Convert.ToHexString(Enumerable.Range(0, length).Select(i => (byte)(seed + i)).ToArray());

    /// <summary>A syntactically valid fixture carrying only the PS5 constants.</summary>
    private string WritePs5OnlyFixture(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
            {
              "registrationTable": "{{Hex(512, 1)}}",
              "materialWrapTable": "{{Hex(512, 2)}}",
              "selectorOffset": 397,
              "contextKey": "{{Hex(16, 3)}}"
            }
            """);
        return path;
    }

    // Whether this build bundled its interop constants. A build made with -p:BundleInteropConstants=false
    // cannot fall back, so the fallback assertions do not apply to it.
    private static bool BundleAvailable => HalyardInteropConstants.Registration(HalyardConsolePlatform.Ps5) is not null;

    private static bool Ps4BundleAvailable => HalyardInteropConstants.Registration(HalyardConsolePlatform.Ps4) is not null;

    [Fact]
    public void EnvironmentVariable_WinsOverEveryOtherSource()
    {
        string envFixture = WritePs5OnlyFixture(Path.Combine(_dir, "explicit", "registration_crypto_vectors.json"));
        WritePs5OnlyFixture(Path.Combine(_configDir, "registration_crypto_vectors.json"));
        Environment.SetEnvironmentVariable(FixtureEnvVar, envFixture);

        string source = NewResolver().Resolve(HalyardConsolePlatform.Ps5).Source;

        Assert.Equal(envFixture, source);
    }

    [Fact]
    public void ConfigDirectory_WinsOverTheDevTreeAndTheBundle()
    {
        string installed = WritePs5OnlyFixture(Path.Combine(_configDir, "registration_crypto_vectors.json"));

        HalyardRegistrationCipherResolution resolved = NewResolver().Resolve(HalyardConsolePlatform.Ps5);
        IHalyardRegistrationCipher cipher = resolved.Cipher;
        string source = resolved.Source;

        Assert.Equal(installed, source);
        Assert.True(cipher.IsAvailable);
    }

    [Fact]
    public void DevTreeFixture_IsFoundByWalkingUp()
    {
        // The walk lets a plain clone work from bin/Debug/... Nested three deep to prove it is a walk.
        string nested = Path.Combine(_emptyBaseDir, "bin", "Debug", "net10.0");
        Directory.CreateDirectory(nested);
        string devTree = WritePs5OnlyFixture(
            Path.Combine(_emptyBaseDir, "docs", "protocol", "captures", "registration_crypto_vectors.json"));

        var resolver = new HalyardRegistrationCipherResolver(new FixedPaths(_configDir), nested);
        string source = resolver.Resolve(HalyardConsolePlatform.Ps5).Source;

        Assert.Equal(devTree, source);
    }

    [SkippableFact]
    public void NoFixture_FallsBackToTheBundledConstants()
    {
        Skip.IfNot(BundleAvailable, "this build omits the bundled interop constants");

        HalyardRegistrationCipherResolution resolved = NewResolver().Resolve(HalyardConsolePlatform.Ps5);
        IHalyardRegistrationCipher cipher = resolved.Cipher;
        string source = resolved.Source;

        Assert.True(cipher.IsAvailable);
        Assert.Equal("bundled interop constants", source);
    }

    [SkippableFact]
    public void Ps5OnlyFixture_AskedForPs4_LosesToTheBundleAndSaysWhy()
    {
        // A fixture that cannot serve PS4 must not mask a bundle that can.
        Skip.IfNot(Ps4BundleAvailable, "this build omits the PS4 registration tables");

        string installed = WritePs5OnlyFixture(Path.Combine(_configDir, "registration_crypto_vectors.json"));

        HalyardRegistrationCipherResolution resolved = NewResolver().Resolve(HalyardConsolePlatform.Ps4);
        IHalyardRegistrationCipher cipher = resolved.Cipher;
        string source = resolved.Source;

        Assert.True(cipher.IsAvailable);
        Assert.StartsWith("bundled interop constants", source);
        Assert.Contains("fixture lacks PS4 registration constants", source);
        Assert.Contains(installed, source);   // names the fixture that lost, so the message is actionable
    }

    [Fact]
    public void Ps5OnlyFixture_AskedForPs5_StillWins()
    {
        // Per-family fallback does not demote a fixture that is adequate for the family asked about.
        string installed = WritePs5OnlyFixture(Path.Combine(_configDir, "registration_crypto_vectors.json"));

        string source = NewResolver().Resolve(HalyardConsolePlatform.Ps5).Source;

        Assert.Equal(installed, source);
    }

    [SkippableFact]
    public void MalformedFixture_FallsBackToTheBundleRatherThanFailing()
    {
        Skip.IfNot(BundleAvailable, "this build omits the bundled interop constants");

        string path = Path.Combine(_configDir, "registration_crypto_vectors.json");
        File.WriteAllText(path, "{ not json at all");

        HalyardRegistrationCipherResolution resolved = NewResolver().Resolve(HalyardConsolePlatform.Ps5);
        IHalyardRegistrationCipher cipher = resolved.Cipher;
        string source = resolved.Source;

        Assert.True(cipher.IsAvailable);
        Assert.StartsWith("bundled interop constants", source);
        Assert.Contains("fixture load failed", source);

        // Every reason names the file it is about.
        Assert.Contains(path, source);
    }

    [SkippableFact]
    public void FixtureMissingRequiredKeys_FallsBackAndReportsItAsMalformed()
    {
        Skip.IfNot(BundleAvailable, "this build omits the bundled interop constants");

        string path = Path.Combine(_configDir, "registration_crypto_vectors.json");
        File.WriteAllText(path, """{ "selectorOffset": 397 }""");

        string source = NewResolver().Resolve(HalyardConsolePlatform.Ps5).Source;

        Assert.Contains("fixture malformed", source);
    }

    [Fact]
    public void ContextKey_ComesFromWhicheverSourceWon()
    {
        // Account pairing decrypts the console-delivered seed with this key, and the seed's ciphertext is
        // produced against the key the cipher was built with, so the two resolve from the same source. Split
        // across sources, the seed decrypts to noise.
        string installed = WritePs5OnlyFixture(Path.Combine(_configDir, "registration_crypto_vectors.json"));

        HalyardRegistrationCipherResolution resolved = NewResolver().Resolve(HalyardConsolePlatform.Ps5);

        Assert.Equal(installed, resolved.Source);
        Assert.Equal(Hex(16, 3), Convert.ToHexString(resolved.ContextKey.Span));
    }

    [SkippableFact]
    public void UnavailableCipher_CarriesNoContextKey()
    {
        // The pair fails together too: no key is handed out with an unavailable cipher.
        Skip.If(BundleAvailable, "this build bundles the constants, so resolution cannot fail");

        HalyardRegistrationCipherResolution resolved = NewResolver().Resolve(HalyardConsolePlatform.Ps5);

        Assert.False(resolved.Cipher.IsAvailable);
        Assert.True(resolved.ContextKey.IsEmpty);
    }

    [SkippableFact]
    public void ValidFixture_ProducesAWorkingCipherForBothFamilies()
    {
        // The family -> version-selector wiring (PS4 = 0, PS5 = 1). A cipher built for the wrong family
        // derives wrong keys and fails against the console, not here.
        Skip.IfNot(Ps4BundleAvailable, "this build omits the PS4 registration tables");

        Assert.True(NewResolver().Resolve(HalyardConsolePlatform.Ps5).Cipher.IsAvailable);
        Assert.True(NewResolver().Resolve(HalyardConsolePlatform.Ps4).Cipher.IsAvailable);
    }
}
