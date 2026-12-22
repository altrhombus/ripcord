using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Core.Platform;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Presentation.Halyard.Pairing;

/// <summary>
/// Builds the real registration cipher from the v1 interop constants (the key table, selector offset, material
/// wrap table, and context key).
///
/// <para>
/// Resolution is most-explicit-first: <c>RIPCORD_REGIST_FIXTURE</c>, then the platform config directory, then a
/// walk up to the dev-tree fixture, then the constants bundled with this build
/// (<see cref="HalyardInteropConstants"/>). Resolution is per family: a fixture that cannot serve the requested
/// console family (a PS5-only fixture asked for PS4) is skipped in favour of the bundle. Returns
/// <see cref="UnavailableRegistrationCipher"/> only if every source fails, including a build made with
/// <c>-p:BundleInteropConstants=false</c>. <c>source</c> always reports which path won, and why a located
/// fixture lost.
/// </para>
///
/// <para>
/// The resolution order and every <c>source</c> string are user-facing text on a pairing failure, so changing
/// them is a behaviour change.
/// </para>
/// </summary>
public sealed partial class HalyardRegistrationCipherResolver : IHalyardRegistrationCipherResolver
{
    private readonly IPlatformPaths _paths;
    private readonly string? _baseDirectory;

    /// <param name="baseDirectory">
    /// Where the dev-tree walk starts. Defaults to <see cref="AppContext.BaseDirectory"/>; a parameter so the
    /// resolution order can be tested.
    /// </param>
    public HalyardRegistrationCipherResolver(IPlatformPaths? paths = null, string? baseDirectory = null)
    {
        _paths = paths ?? new DefaultPlatformPaths();
        _baseDirectory = baseDirectory;
    }

    public HalyardRegistrationCipherResolution Resolve(HalyardConsolePlatform platform)
    {
        bool ps4 = platform == HalyardConsolePlatform.Ps4;

        // A fixture only wins if it can serve this family: a PS5-only fixture must not mask a bundle that
        // carries the PS4 tables.
        string? path = Locate();
        string? skipped = null;
        if (path is not null)
        {
            HalyardRegistrationCipherResolution? fromFixture = TryLoadFixture(path, ps4, out skipped);
            if (fromFixture is not null)
            {
                return fromFixture;
            }
        }

        // The constants bundled with this build. Absent when built with -p:BundleInteropConstants=false, in
        // which case pairing reports unavailable.
        var bundled = HalyardInteropConstants.Registration(platform);
        if (bundled is not null)
        {
            return new HalyardRegistrationCipherResolution(
                new HalyardRegistrationCipher(
                    new HalyardRegistrationKdf(bundled.Value.Secrets, bundled.Value.VersionSelector),
                    bundled.Value.ContextKey),
                skipped is null ? "bundled interop constants" : $"bundled interop constants ({skipped})",
                bundled.Value.ContextKey);
        }

        return new HalyardRegistrationCipherResolution(
            new UnavailableRegistrationCipher(),
            skipped ?? (ps4
                ? "PS4 registration constants not found (bundle omits the PS4 tables; set RIPCORD_REGIST_FIXTURE)"
                : "registration constants not found (set RIPCORD_REGIST_FIXTURE)"),
            ReadOnlyMemory<byte>.Empty);
    }

    /// <summary>
    /// Builds the cipher from <paramref name="path"/>, or returns null with <paramref name="reason"/> set when
    /// that fixture cannot serve the requested family; the caller then falls back to the bundle.
    /// </summary>
    private static HalyardRegistrationCipherResolution? TryLoadFixture(string path, bool ps4, out string? reason)
    {
        try
        {
            var fx = JsonSerializer.Deserialize(File.ReadAllText(path), FixtureContext.Default.Fixture);
            if (fx?.RegistrationTable is null || fx.ContextKey is null)
            {
                reason = $"fixture malformed ({path})";
                return null;
            }

            string? ps4Table = ps4 ? fx.Ps4RegistrationTable : null;
            string? ps4WrapTable = ps4 ? fx.Ps4MaterialWrapTable : null;
            string? contextKeyHex = ps4 ? fx.Ps4ContextKey : fx.ContextKey;
            if (ps4 && (ps4Table is null || ps4WrapTable is null || contextKeyHex is null))
            {
                reason = $"fixture lacks PS4 registration constants ({path})";
                return null;
            }

            var secrets = new HalyardRegistrationSecrets(
                Convert.FromHexString(fx.RegistrationTable),
                fx.SelectorOffset,
                fx.MaterialWrapTable is null ? default : Convert.FromHexString(fx.MaterialWrapTable),
                ps4Table is null ? default : Convert.FromHexString(ps4Table),
                ps4WrapTable is null ? default : Convert.FromHexString(ps4WrapTable));
            reason = null;
            byte[] contextKey = Convert.FromHexString(contextKeyHex!);
            return new HalyardRegistrationCipherResolution(
                new HalyardRegistrationCipher(new HalyardRegistrationKdf(secrets, ps4 ? 0 : 1), contextKey),
                path,
                contextKey);
        }
        catch (Exception ex)
        {
            // Names the file, as the other three reasons do.
            reason = $"fixture load failed ({path}): {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Explicit override, then the platform config directory (the location an installed build can use), then a
    /// walk up to the dev tree. Null when none of them holds a fixture.
    /// </summary>
    private string? Locate()
    {
        string? env = Environment.GetEnvironmentVariable("RIPCORD_REGIST_FIXTURE");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
            return env;

        string installed = Path.Combine(_paths.ConfigDirectory, "registration_crypto_vectors.json");
        if (File.Exists(installed))
            return installed;

        string? dir = _baseDirectory ?? AppContext.BaseDirectory;
        for (int i = 0; i < 12 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "docs", "protocol", "captures", "registration_crypto_vectors.json");
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(Fixture))]
    private partial class FixtureContext : JsonSerializerContext;

    private sealed class Fixture
    {
        public string? RegistrationTable { get; set; }
        public string? MaterialWrapTable { get; set; }
        public string? Ps4RegistrationTable { get; set; }
        public string? Ps4MaterialWrapTable { get; set; }
        public int SelectorOffset { get; set; }
        public string? ContextKey { get; set; }
        public string? Ps4ContextKey { get; set; }
    }
}
