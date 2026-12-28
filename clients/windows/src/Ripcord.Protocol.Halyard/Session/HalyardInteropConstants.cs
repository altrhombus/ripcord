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
/// only parses what the dotnet client reads itself; the engine carries its own tables.
///
/// <para>
/// Built with <c>-p:BundleInteropConstants=false</c> the JSON is not compiled in: <see cref="IsBundled"/> is
/// <see langword="false"/> and the accessors return <see langword="null"/>.
/// </para>
/// </summary>
public static partial class HalyardInteropConstants
{
    private const string ResourceName = "Ripcord.Protocol.Halyard.Data.halyard-v1-constants.json";

    private static readonly Lazy<Bundle?> Loaded = new(Read, isThreadSafe: true);

    /// <summary>Whether this build has the constants compiled in.</summary>
    public static bool IsBundled => Loaded.Value is not null;

    /// <summary>
    /// The bundled field context key that registration for <paramref name="platform"/> uses (PS5 =
    /// <c>contextKey</c>/B_eq_1, PS4 = <c>selectorZero</c>/B_eq_0), or <see langword="null"/> if this build
    /// omits the constants, or omits the PS4 registration tables when PS4 is asked for.
    /// </summary>
    public static byte[]? RegistrationContextKey(HalyardConsolePlatform platform = HalyardConsolePlatform.Ps5)
    {
        var b = Loaded.Value;
        if (b?.RegistrationTable is null || b.ContextKey is null)
            return null;

        bool ps4 = platform == HalyardConsolePlatform.Ps4;
        if (ps4 && (b.Ps4RegistrationTable is null || b.Ps4MaterialWrapTable is null || b.ContextKeys?.SelectorZero is null))
            return null; // a bundle without the PS4 registration tables cannot drive PS4 pairing

        return ps4 ? Hex(b.ContextKeys!.SelectorZero!) : Hex(b.ContextKey);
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
