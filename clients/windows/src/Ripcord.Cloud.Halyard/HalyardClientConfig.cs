namespace Ripcord.Cloud.Halyard;

/// <summary>
/// The OAuth client identity Ripcord authenticates as. A plain carrier: the value is bundled as data
/// (<see cref="HalyardBundledClient"/>) and read through <see cref="HalyardClientConfigFile"/>, which prefers
/// the environment and a user's own <c>client.json</c> over it.
///
/// <para>
/// <see cref="IsConfigured"/> is false, when no override supplies a credential, for a
/// <c>-p:BundleOAuthClient=false</c> build and for a bundled file whose fields are empty. LAN play against a
/// paired console still works; only the account tier is unreachable. See <c>NOTICE</c> for what is bundled and
/// why.
/// </para>
/// </summary>
public sealed record HalyardClientConfig(
    string ClientId,
    string ClientSecret,
    string RedirectUri,
    IReadOnlyList<string> Scopes)
{
    /// <summary>
    /// The redirect the account web flow sends the authorization code to. A required on-wire value: the client
    /// credential is registered against this exact URL. It is recorded in
    /// <c>docs/protocol/ps5-cloud-session-api.md</c>. Nothing is served from it that we use; the code is read out
    /// of the URL.
    /// </summary>
    public const string DefaultRedirectUri = "https://remoteplay.dl.playstation.net/remoteplay/redirect";

    /// <summary>Required wire value identifying this client as a desktop app in the token and authorize calls.</summary>
    public const string DeviceType = "PC_APP";

    /// <summary>Scopes observed on the official flow; scope strings are required on-wire tokens.</summary>
    public static IReadOnlyList<string> DefaultScopes { get; } =
    [
        "psn:clientapp",
        "referenceDataService:countryConfig.read",
        "pushNotification:webSocket.desktop.connect",
        "sessionManager:remotePlaySession.system.update",
        "sbahn:pc.telemetry.publish",
    ];

    /// <summary>
    /// An explicitly empty client: no credential, standard redirect and scopes. <see cref="IsConfigured"/> is
    /// false for it, and a build that omitted the bundle resolves to it.
    /// </summary>
    public static HalyardClientConfig Unconfigured { get; } =
        new(string.Empty, string.Empty, DefaultRedirectUri, DefaultScopes);

    /// <summary>
    /// Whether this configuration can be used to sign in. Checked before any surface offers a sign-in affordance.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret)
        && !string.IsNullOrWhiteSpace(RedirectUri);

    public string ScopeString => string.Join(' ', Scopes);

    /// <summary>
    /// Read a configuration from the environment, for the console harness and developer builds. Returns the
    /// <see cref="Unconfigured"/> shape when the variables are absent.
    /// </summary>
    public static HalyardClientConfig FromEnvironment() => new(
        ClientId: Environment.GetEnvironmentVariable("RIPCORD_CLIENT_ID") ?? string.Empty,
        ClientSecret: Environment.GetEnvironmentVariable("RIPCORD_CLIENT_SECRET") ?? string.Empty,
        RedirectUri: Environment.GetEnvironmentVariable("RIPCORD_REDIRECT_URI") ?? DefaultRedirectUri,
        Scopes: DefaultScopes);
}

/// <summary>Tokens for the signed-in account. The refresh token is the long-lived credential.</summary>
public sealed record HalyardTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt)
{
    public bool IsExpired => DateTimeOffset.UtcNow >= ExpiresAt - TimeSpan.FromMinutes(1);
}
