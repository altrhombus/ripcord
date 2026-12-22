using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ripcord.Cloud.Halyard;

/// <summary>
/// The OAuth client credential bundled with this build, if any. It authenticates an application, not a person:
/// identical for every user and console, and tied to no account. No user credential is bundled. See
/// <c>NOTICE</c>.
///
/// <para>
/// Absent when built with <c>-p:BundleOAuthClient=false</c>, or when the embedded file's fields are empty. Both
/// report <see cref="IsBundled"/> false, and sign-in is unavailable.
/// </para>
/// </summary>
public static partial class HalyardBundledClient
{
    private sealed record BundledCredential(
        [property: JsonPropertyName("clientId")] string? ClientId,
        [property: JsonPropertyName("clientSecret")] string? ClientSecret);

    [JsonSerializable(typeof(BundledCredential))]
    private partial class BundledClientContext : JsonSerializerContext;

    private const string ResourceName = "Ripcord.Cloud.Halyard.Data.halyard-oauth-client.json";

    // Read once: the resource cannot change for the lifetime of the process.
    private static readonly HalyardClientConfig Resolved = Read();

    /// <summary>Whether this build carries a usable credential.</summary>
    public static bool IsBundled => Resolved.IsConfigured;

    /// <summary>The bundled credential, or an unconfigured one. Never null.</summary>
    public static HalyardClientConfig Credential => Resolved;

    private static HalyardClientConfig Read()
    {
        try
        {
            using Stream? stream = typeof(HalyardBundledClient).Assembly
                .GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return HalyardClientConfig.Unconfigured; // -p:BundleOAuthClient=false
            }

            BundledCredential? parsed = JsonSerializer.Deserialize(
                stream, BundledClientContext.Default.BundledCredential);

            // Empty fields, from a deliberately emptied file, resolve the same as -p:BundleOAuthClient=false.
            return string.IsNullOrWhiteSpace(parsed?.ClientId) || string.IsNullOrWhiteSpace(parsed.ClientSecret)
                ? HalyardClientConfig.Unconfigured
                : new HalyardClientConfig(
                    parsed.ClientId,
                    parsed.ClientSecret,
                    HalyardClientConfig.DefaultRedirectUri,
                    HalyardClientConfig.DefaultScopes);
        }
        catch (Exception ex) when (ex is JsonException or IOException or BadImageFormatException)
        {
            // A corrupt resource means "no credential"; it must not throw at startup.
            return HalyardClientConfig.Unconfigured;
        }
    }
}

/// <summary>
/// Reads what this build embedded, for the tests that guard the bundle. Separate from
/// <see cref="HalyardBundledClient"/> so the guard does not go through the code path it checks.
/// </summary>
public static class HalyardBundledClientDiagnostics
{
    /// <summary>The raw bundled JSON, or null when the build omitted it.</summary>
    public static string? ReadRawBundle()
    {
        using Stream? stream = typeof(HalyardBundledClient).Assembly
            .GetManifestResourceStream("Ripcord.Cloud.Halyard.Data.halyard-oauth-client.json");
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
