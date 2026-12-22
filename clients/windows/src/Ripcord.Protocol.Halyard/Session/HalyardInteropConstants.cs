using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;

namespace Ripcord.Protocol.Halyard.Session;

/// <summary>
/// The bundled default source for the v1 protocol's interoperability constants: the control-plane KDF
/// tables (a PS5 pair and a PS4 pair), the four field context keys, the registration key table, the
/// material-wrap table, the context selector offset, and the v2 PlayStation 5 registration-authentication
/// key. These are values the console itself computes against; see the repository's <c>NOTICE</c>. This type
/// only parses them into <see cref="HalyardControlSecrets"/> and <see cref="HalyardRegistrationSecrets"/>.
///
/// <para>
/// The bundle is the last resort. Both loaders resolve in the order: explicit environment override →
/// platform config directory → dev-tree fixture → this bundled default, and report which won through their
/// <c>source</c> out-parameter.
/// </para>
///
/// <para>
/// Built with <c>-p:BundleInteropConstants=false</c> the JSON is not compiled in: <see cref="IsBundled"/> is
/// <see langword="false"/>, the accessors return <see langword="null"/>, and the session falls back to the
/// passthrough stub.
/// </para>
/// </summary>
public static partial class HalyardInteropConstants
{
    private const string ResourceName = "Ripcord.Protocol.Halyard.Data.halyard-v1-constants.json";

    private static readonly Lazy<Bundle?> Loaded = new(Read, isThreadSafe: true);

    /// <summary>Whether this build has the constants compiled in.</summary>
    public static bool IsBundled => Loaded.Value is not null;

    /// <summary>The bundled control-plane secrets, or <see langword="null"/> if this build omits them.</summary>
    public static HalyardControlSecrets? Control()
    {
        var b = Loaded.Value;
        if (b?.KdfTable1 is null || b.KdfTable2 is null || b.ContextKeys is null)
            return null;

        var k = b.ContextKeys;
        if (k.CodecInHigh is null || k.SelectorOne is null || k.SelectorZero is null || k.FallbackZero is null)
            return null;

        // PS4 (mode 0) tables are optional: passed only when both are present.
        ReadOnlyMemory<byte> ps4Table1 = b.Ps4KdfTable1 is null ? default : Hex(b.Ps4KdfTable1);
        ReadOnlyMemory<byte> ps4Table2 = b.Ps4KdfTable2 is null ? default : Hex(b.Ps4KdfTable2);

        return new HalyardControlSecrets(
            Hex(b.KdfTable1), Hex(b.KdfTable2),
            new HalyardFieldContextKeys(Hex(k.CodecInHigh), Hex(k.SelectorOne), Hex(k.SelectorZero), Hex(k.FallbackZero)),
            ps4Table1, ps4Table2);
    }

    /// <summary>
    /// The bundled registration secrets, the field context key and the KDF version selector the registration
    /// cipher needs for <paramref name="platform"/>, or <see langword="null"/> if this build omits the
    /// constants (or omits the PS4 tables when PS4 is requested).
    ///
    /// <para>
    /// PS4 and PS5 registration are the same mechanism (see <see cref="HalyardRegistrationKdf"/>), differing
    /// only in the key/wrap tables (carried together in <see cref="HalyardRegistrationSecrets"/>), the wrap
    /// bias (selected by <c>VersionSelector</c>), and the field context key (PS5 = <c>contextKey</c>/B_eq_1,
    /// PS4 = <c>selectorZero</c>/B_eq_0).
    /// </para>
    /// </summary>
    public static (HalyardRegistrationSecrets Secrets, byte[] ContextKey, int VersionSelector)? Registration(
        HalyardConsolePlatform platform = HalyardConsolePlatform.Ps5)
    {
        var b = Loaded.Value;
        if (b?.RegistrationTable is null || b.ContextKey is null)
            return null;

        bool ps4 = platform == HalyardConsolePlatform.Ps4;
        if (ps4 && (b.Ps4RegistrationTable is null || b.Ps4MaterialWrapTable is null || b.ContextKeys?.SelectorZero is null))
            return null; // a bundle without the PS4 registration tables cannot drive PS4 pairing

        var secrets = new HalyardRegistrationSecrets(
            Hex(b.RegistrationTable),
            b.SelectorOffset,
            b.MaterialWrapTable is null ? default : Hex(b.MaterialWrapTable),
            b.Ps4RegistrationTable is null ? default : Hex(b.Ps4RegistrationTable),
            b.Ps4MaterialWrapTable is null ? default : Hex(b.Ps4MaterialWrapTable));

        byte[] contextKey = ps4 ? Hex(b.ContextKeys!.SelectorZero!) : Hex(b.ContextKey);
        int versionSelector = ps4 ? 0 : 1;
        return (secrets, contextKey, versionSelector);
    }

    /// <summary>
    /// The bundled v2 PlayStation 5 registration-authentication key (16 bytes), or <see langword="null"/> if
    /// this build omits the constants or the bundle lacks it. It is the fixed value the console checks a v2
    /// pairing request's authentication code against, generic to the PS5 console family and tied to no
    /// console or account (see <c>NOTICE</c>, "Interoperability constants"). The other console family's
    /// value is <b>[X]</b> (unconfirmed) and is not bundled.
    /// </summary>
    public static byte[]? RegistrationAuthKey()
        => Loaded.Value?.RegistAuthKey is { } hex ? Hex(hex) : null;

    private static Bundle? Read()
    {
        try
        {
            using Stream? s = typeof(HalyardInteropConstants).Assembly.GetManifestResourceStream(ResourceName);
            if (s is null)
                return null; // built with -p:BundleInteropConstants=false

            return JsonSerializer.Deserialize(s, BundleContext.Default.Bundle);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return null; // a malformed bundle behaves as an absent one
        }
    }

    private static byte[] Hex(string value) => Convert.FromHexString(value);

    // Must stay source-generated: the reflection serializer throws under PublishTrimmed, this loader would
    // return null, and the launchSpec would go out unencrypted. Nested so it can see the private DTOs below.
    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(Bundle))]
    private partial class BundleContext : JsonSerializerContext;

    private sealed class Bundle
    {
        public string? RegistrationTable { get; set; }
        public string? MaterialWrapTable { get; set; }
        public string? Ps4RegistrationTable { get; set; }
        public string? Ps4MaterialWrapTable { get; set; }
        public int SelectorOffset { get; set; }
        public string? ContextKey { get; set; }
        public string? RegistAuthKey { get; set; }
        public string? KdfTable1 { get; set; }
        public string? KdfTable2 { get; set; }
        public string? Ps4KdfTable1 { get; set; }
        public string? Ps4KdfTable2 { get; set; }
        public ContextKeysDto? ContextKeys { get; set; }
    }

    private sealed class ContextKeysDto
    {
        public string? CodecInHigh { get; set; }
        public string? SelectorOne { get; set; }
        public string? SelectorZero { get; set; }
        public string? FallbackZero { get; set; }
    }
}
