using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Core.Platform;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Presentation.Halyard.Pairing;

/// <summary>
/// Finds the v1 registration constants and hands out the field context key, the one value the dotnet client
/// uses itself (the engine derives the rest).
///
/// <para>
/// Resolution is most-explicit-first: <c>RIPCORD_REGIST_FIXTURE</c>, then the platform config directory, then a
/// walk up to the dev-tree fixture, then the constants bundled with this build
/// (<see cref="HalyardInteropConstants"/>). Resolution is per family: a fixture that cannot serve the requested
/// console family (a PS5-only fixture asked for PS4) is skipped in favour of the bundle. Reports unavailable
/// only if every source fails, including a build made with
/// <c>-p:BundleInteropConstants=false</c>. <c>source</c> always reports which path won, and why a located
/// fixture lost.
/// </para>
///
/// <para>
/// The resolution order and every <c>source</c> string are user-facing text on a pairing failure, so changing
/// them is a behaviour change.
/// </para>
/// </summary>
public sealed partial class HalyardRegistrationConstantsResolver : IHalyardRegistrationConstantsResolver
{
    private readonly IPlatformPaths _paths;
    private readonly string? _baseDirectory;

    /// <param name="baseDirectory">
    /// Where the dev-tree walk starts. Defaults to <see cref="AppContext.BaseDirectory"/>; a parameter so the
    /// resolution order can be tested.
    /// </param>
    public HalyardRegistrationConstantsResolver(IPlatformPaths? paths = null, string? baseDirectory = null)
    {
        _paths = paths ?? new DefaultPlatformPaths();
        _baseDirectory = baseDirectory;
    }

    public HalyardRegistrationConstants Resolve(HalyardConsolePlatform platform)
    {
        bool ps4 = platform == HalyardConsolePlatform.Ps4;

        // A fixture only wins if it can serve this family: a PS5-only fixture must not mask a bundle that
        // carries the PS4 tables.
        string? path = Locate();
        string? skipped = null;
        if (path is not null)
        {
            HalyardRegistrationConstants? fromFixture = TryLoadFixture(path, ps4, out skipped);
            if (fromFixture is not null)
            {
                return fromFixture;
            }
        }

        // The constants bundled with this build. Absent when built with -p:BundleInteropConstants=false, in
        // which case pairing reports unavailable.
        byte[]? bundled = HalyardInteropConstants.RegistrationContextKey(platform);
        if (bundled is not null)
        {
            return new HalyardRegistrationConstants(
                true,
                skipped is null ? "bundled interop constants" : $"bundled interop constants ({skipped})",
                bundled);
        }

        return new HalyardRegistrationConstants(
            false,
            skipped ?? (ps4
                ? "PS4 registration constants not found (bundle omits the PS4 tables; set RIPCORD_REGIST_FIXTURE)"
                : "registration constants not found (set RIPCORD_REGIST_FIXTURE)"),
            ReadOnlyMemory<byte>.Empty);
    }

    /// <summary>
    /// Reads the constants from <paramref name="path"/>, or returns null with <paramref name="reason"/> set when
    /// that fixture cannot serve the requested family; the caller then falls back to the bundle.
    /// </summary>
    private static HalyardRegistrationConstants? TryLoadFixture(string path, bool ps4, out string? reason)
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

            // Only the context key is used here, but a fixture whose tables do not parse must still lose.
            foreach (string? table in new[] { fx.RegistrationTable, fx.MaterialWrapTable, ps4Table, ps4WrapTable })
            {
                if (table is not null)
                {
                    _ = Convert.FromHexString(table);
                }
            }

            reason = null;
            return new HalyardRegistrationConstants(true, path, Convert.FromHexString(contextKeyHex!));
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
