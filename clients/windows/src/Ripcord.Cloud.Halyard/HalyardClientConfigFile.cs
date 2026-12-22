using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Core.Platform;

namespace Ripcord.Cloud.Halyard;

/// <summary>
/// Where the OAuth client credential comes from at runtime. Three sources, in strict precedence: the
/// environment, then a <c>client.json</c> in the platform config directory, then whatever this build bundled
/// (<see cref="HalyardBundledClient"/>). Absent all three, the result is
/// <see cref="HalyardClientConfig.Unconfigured"/>, which is what a <c>-p:BundleOAuthClient=false</c> build gets;
/// LAN play needs none of it.
///
/// <para>
/// <c>client.json</c> holds a secret and is never committed (it is in <c>.gitignore</c>). It is not encrypted at
/// rest: it authenticates an application, not a person, and the bundled copy ships in every build.
/// </para>
/// </summary>
public static partial class HalyardClientConfigFile
{
    public const string FileName = "client.json";

    private sealed record PersistedClientConfig(
        [property: JsonPropertyName("clientId")] string? ClientId,
        [property: JsonPropertyName("clientSecret")] string? ClientSecret,
        [property: JsonPropertyName("redirectUri")] string? RedirectUri);

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(PersistedClientConfig))]
    private partial class ClientConfigContext : JsonSerializerContext;

    /// <summary>
    /// Load the credential: environment, then <c>client.json</c>, then whatever this build bundled, then nothing.
    /// The bundle is last, so an override wins without a rebuild.
    /// </summary>
    public static HalyardClientConfig Load(IPlatformPaths? paths = null)
    {
        HalyardClientConfig fromEnvironment = HalyardClientConfig.FromEnvironment();
        if (fromEnvironment.IsConfigured)
        {
            return fromEnvironment;
        }

        IPlatformPaths resolved = paths ?? new DefaultPlatformPaths();
        string path = Path.Combine(resolved.ConfigDirectory, FileName);
        if (!File.Exists(path))
        {
            return HalyardBundledClient.Credential;
        }

        try
        {
            PersistedClientConfig? persisted = JsonSerializer.Deserialize(
                File.ReadAllText(path), ClientConfigContext.Default.PersistedClientConfig);
            if (persisted is null)
            {
                return HalyardClientConfig.Unconfigured;
            }

            return new HalyardClientConfig(
                ClientId: persisted.ClientId ?? string.Empty,
                ClientSecret: persisted.ClientSecret ?? string.Empty,
                RedirectUri: string.IsNullOrWhiteSpace(persisted.RedirectUri)
                    ? HalyardClientConfig.DefaultRedirectUri
                    : persisted.RedirectUri,
                Scopes: HalyardClientConfig.DefaultScopes);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A malformed credential file means "not configured"; it must not throw at startup.
            return HalyardClientConfig.Unconfigured;
        }
    }

    /// <summary>
    /// Write a credential, for a settings surface that lets the user supply one. Returns the path written.
    /// </summary>
    public static string Save(HalyardClientConfig config, IPlatformPaths? paths = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        IPlatformPaths resolved = paths ?? new DefaultPlatformPaths();
        string path = Path.Combine(resolved.ConfigDirectory, FileName);
        var persisted = new PersistedClientConfig(config.ClientId, config.ClientSecret, config.RedirectUri);

        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(persisted, ClientConfigContext.Default.PersistedClientConfig));
        File.Move(tmp, path, overwrite: true);
        return path;
    }
}
