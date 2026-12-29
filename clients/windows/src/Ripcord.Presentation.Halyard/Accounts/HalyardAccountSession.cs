using Ripcord.Cloud.Halyard;
using Ripcord.Presentation.Accounts;

namespace Ripcord.Presentation.Halyard.Accounts;

/// <summary>
/// The PlayStation backend for <see cref="IAccountSession"/>: a thin adapter over
/// <see cref="HalyardAccountGateway"/>, which holds the lifecycle logic. This translates between Halyard's
/// vocabulary and the portable one.
/// </summary>
public sealed class HalyardAccountSession(HalyardAccountGateway gateway) : IAccountSession
{
    private readonly HalyardAccountGateway _gateway = gateway
        ?? throw new ArgumentNullException(nameof(gateway));

    public bool CanSignIn => _gateway.CanSignIn;

    public AccountIdentity? Current => Translate(_gateway.Account);

    public bool HasStoredSession => _gateway.HasStoredSession;

    public async Task<AccountIdentity?> RestoreAsync(CancellationToken cancellationToken)
        => Translate(await _gateway.RestoreAsync(cancellationToken).ConfigureAwait(false));

    public string BeginSignIn() => _gateway.BeginSignIn();

    public bool IsCompletionRedirect(Uri navigated) => _gateway.IsCompletionRedirect(navigated);

    public async Task<AccountIdentity> CompleteSignInAsync(Uri redirected, CancellationToken cancellationToken)
    {
        HalyardAccount account = await _gateway
            .CompleteSignInAsync(redirected, cancellationToken)
            .ConfigureAwait(false);
        return Translate(account)!;
    }

    public async Task<IReadOnlyList<CloudConsole>> ListConsolesAsync(CancellationToken cancellationToken)
    {
        // Restores the session if it is only on disk. IsSignedIn alone would return an empty list on a fresh
        // launch, which is indistinguishable from "the account has no consoles".
        if (!await _gateway.EnsureSignedInAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        IReadOnlyList<HalyardConsoleClient> clients = await _gateway.Cloud
            .ListConsolesAsync(cancellationToken)
            .ConfigureAwait(false);

        return [.. clients.Select(c => new CloudConsole(
            Id: c.Duid,
            Name: c.Device.Name,
            RemotePlayEnabled: c.RemotePlayEnabled,
            CanWakeRemotely: c.CanWake,
            Platform: c.Platform))];
    }

    public async Task<Uri?> GetAvatarAsync(CancellationToken cancellationToken)
    {
        if (!await _gateway.EnsureSignedInAsync(cancellationToken).ConfigureAwait(false)
            || _gateway.Account is not { OnlineId.Length: > 0 } account)
        {
            return null;
        }

        return await _gateway.Cloud.GetAvatarUrlAsync(account.OnlineId, cancellationToken).ConfigureAwait(false);
    }

    public async Task WakeAsync(string cloudDeviceId, CancellationToken cancellationToken)
    {
        // Same restore: without it a cloud wake on a fresh launch throws "not signed in" at a signed-in user.
        if (!await _gateway.EnsureSignedInAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Not signed in, so the account service cannot be asked to wake a console.");
        }

        await new HalyardSessionCoordinator(_gateway.Cloud)
            .WakeAsync(cloudDeviceId, cancellationToken)
            .ConfigureAwait(false);
    }

    public void SignOut() => _gateway.SignOut();

    /// <summary>Halyard's account record in portable terms. The online id becomes the display name.</summary>
    private static AccountIdentity? Translate(HalyardAccount? account)
        => account is null ? null : new AccountIdentity(account.AccountId, account.OnlineId, account.Region);
}
