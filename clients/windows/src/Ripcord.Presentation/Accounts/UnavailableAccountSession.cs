namespace Ripcord.Presentation.Accounts;

/// <summary>
/// The account seam for a build or machine that cannot sign in: no OAuth client credential is configured, or
/// the host cannot supply a stable device id. The composition root uses it when it has no account gateway.
///
/// <para>
/// <see cref="CanSignIn"/> is false. The members that need a sign-in (<see cref="BeginSignIn"/>,
/// <see cref="CompleteSignInAsync"/>, <see cref="WakeAsync"/>) throw <see cref="InvalidOperationException"/>;
/// the rest return empty results.
/// </para>
/// </summary>
public sealed class UnavailableAccountSession : IAccountSession
{
    public bool CanSignIn => false;

    public AccountIdentity? Current => null;

    public bool HasStoredSession => false;

    public Task<AccountIdentity?> RestoreAsync(CancellationToken cancellationToken)
        => Task.FromResult<AccountIdentity?>(null);

    public string BeginSignIn() => throw new InvalidOperationException(
        "This build cannot sign in (no OAuth client credential is configured). Check CanSignIn first.");

    public bool IsCompletionRedirect(Uri navigated) => false;

    public Task<AccountIdentity> CompleteSignInAsync(Uri redirected, CancellationToken cancellationToken)
        => throw new InvalidOperationException(
            "This build cannot sign in, so there is no sign-in to complete.");

    public Task<IReadOnlyList<CloudConsole>> ListConsolesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<CloudConsole>>([]);

    public Task<Uri?> GetAvatarAsync(CancellationToken cancellationToken) => Task.FromResult<Uri?>(null);

    public Task WakeAsync(string cloudDeviceId, CancellationToken cancellationToken)
        => throw new InvalidOperationException(
            "This build cannot sign in, so it cannot wake a console through the account service.");

    public void SignOut()
    {
        // Signing out of nothing is not an error.
    }
}
