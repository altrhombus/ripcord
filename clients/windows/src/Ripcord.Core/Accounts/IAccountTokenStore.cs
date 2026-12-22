namespace Ripcord.Core.Accounts;

/// <summary>
/// What survives between runs after the user has signed in to their account. The refresh token is the whole
/// credential; access tokens are never persisted. <see cref="AccountId"/> and <see cref="DisplayName"/> are a
/// cache for display and pairing pre-fill, not authority.
/// </summary>
/// <param name="RefreshToken">The long-lived credential. Encrypted at rest by the store, never logged.</param>
/// <param name="AccountId">
/// The signed-in account's identifier, cached from the last successful account lookup. Null until one has
/// succeeded.
/// </param>
/// <param name="DisplayName">The account's user-visible name, cached likewise.</param>
/// <param name="SavedAt">When this record was written.</param>
public sealed record StoredAccountSession(
    string RefreshToken,
    string? AccountId = null,
    string? DisplayName = null,
    DateTimeOffset SavedAt = default);

/// <summary>
/// Local persistence for the signed-in account. Platform-neutral: the backend that fills it in stays above
/// this layer.
/// </summary>
public interface IAccountTokenStore
{
    /// <summary>The stored session, or null when nobody is signed in.</summary>
    StoredAccountSession? Load();

    /// <summary>Write the session, replacing any existing one.</summary>
    void Save(StoredAccountSession session);

    /// <summary>Forget the stored session (sign-out). Must leave no usable refresh token on disk.</summary>
    void Clear();

    /// <summary>How the refresh token is protected at rest, for a settings surface to report.</summary>
    string ProtectionDescription { get; }

    /// <summary>True when the stored token is encrypted on this platform.</summary>
    bool TokenEncrypted { get; }
}
