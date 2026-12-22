using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Core.Platform;
using Ripcord.Core.Security;

namespace Ripcord.Core.Accounts;

/// <summary>
/// File-backed account persistence: a JSON file in the platform config directory with the refresh token
/// encrypted at rest via <see cref="ICredentialProtector"/> (DPAPI on Windows). A separate file from
/// <c>consoles.json</c>: signing out must not disturb pairings, and forgetting a console must not sign you out.
/// </summary>
public sealed partial class AccountTokenStore : IAccountTokenStore
{
    /// <summary>
    /// The persisted shape. Separate from <see cref="StoredAccountSession"/> because the token on disk is
    /// ciphertext and the token in memory is not.
    /// </summary>
    private sealed record PersistedAccount(
        [property: JsonPropertyName("refreshToken")] string ProtectedRefreshToken,
        [property: JsonPropertyName("accountId")] string? AccountId,
        [property: JsonPropertyName("displayName")] string? DisplayName,
        [property: JsonPropertyName("savedAt")] DateTimeOffset SavedAt);

    // Source-generated: reflection-based JSON does not survive trimming.
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(PersistedAccount))]
    private partial class AccountContext : JsonSerializerContext;

    private readonly string _path;
    private readonly ICredentialProtector _protector;

    public AccountTokenStore(IPlatformPaths? paths = null, ICredentialProtector? protector = null)
    {
        IPlatformPaths resolved = paths ?? new DefaultPlatformPaths();
        _path = Path.Combine(resolved.ConfigDirectory, "account.json");
        _protector = protector ?? CredentialProtection.ForCurrentPlatform();
    }

    public string ProtectionDescription => _protector.Description;

    public bool TokenEncrypted => _protector.IsRealProtection;

    public StoredAccountSession? Load()
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        try
        {
            PersistedAccount? persisted = JsonSerializer.Deserialize(
                File.ReadAllText(_path), AccountContext.Default.PersistedAccount);
            if (persisted is null)
            {
                return null;
            }

            // An undecryptable token (another user or machine) reads as signed out; the next sign-in overwrites it.
            string? token = Unwrap(persisted.ProtectedRefreshToken);
            return token is null
                ? null
                : new StoredAccountSession(token, persisted.AccountId, persisted.DisplayName, persisted.SavedAt);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(StoredAccountSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        string protectedToken;
        try
        {
            protectedToken = Wrap(session.RefreshToken);
        }
        catch (NoCredentialProtectionException)
        {
            // Nothing can be encrypted here, and a refresh token is never written in the clear. The sign-in
            // carries on in memory for this run, and any older file is removed.
            Clear();
            return;
        }

        var persisted = new PersistedAccount(
            protectedToken,
            session.AccountId,
            session.DisplayName,
            session.SavedAt == default ? DateTimeOffset.UtcNow : session.SavedAt);

        // Temp file + move, so an interrupted write cannot leave a truncated file.
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(persisted, AccountContext.Default.PersistedAccount));
        File.Move(tmp, _path, overwrite: true);
    }

    public void Clear()
    {
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sign-out must not throw. If the file cannot be removed, the token is still on disk.
        }
    }

    private string Wrap(string refreshToken)
        => Consoles.PairedConsoleBlob.ProtectedPrefix
           + Convert.ToBase64String(_protector.Protect(Encoding.UTF8.GetBytes(refreshToken)));

    private string? Unwrap(string stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        // No legacy plaintext path here, unlike the console store: anything without the prefix is corrupt.
        if (!stored.StartsWith(Consoles.PairedConsoleBlob.ProtectedPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            byte[]? plain = _protector.Unprotect(
                Convert.FromBase64String(stored[Consoles.PairedConsoleBlob.ProtectedPrefix.Length..]));
            return plain is null ? null : Encoding.UTF8.GetString(plain);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>A non-persistent store, for tests and for hosts that decline to keep a token on disk.</summary>
public sealed class InMemoryAccountTokenStore : IAccountTokenStore
{
    private StoredAccountSession? _session;

    public string ProtectionDescription => "held in memory only (not persisted)";

    public bool TokenEncrypted => false;

    public StoredAccountSession? Load() => _session;

    public void Save(StoredAccountSession session) => _session = session;

    public void Clear() => _session = null;
}
