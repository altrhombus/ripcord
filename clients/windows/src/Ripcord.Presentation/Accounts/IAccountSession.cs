using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Accounts;

/// <summary>Who is signed in.</summary>
/// <param name="AccountId">The account's identifier, in the form the pairing exchange wants.</param>
/// <param name="DisplayName">The user-visible account name.</param>
/// <param name="Region">The account's region, or empty when it is not known (a cached, offline identity).</param>
public sealed record AccountIdentity(string AccountId, string DisplayName, string Region);

/// <summary>
/// A console the account owns, as the cloud reports it. The list includes consoles that are asleep and says
/// whether each can be woken remotely. It carries no address.
/// </summary>
/// <param name="Id">The console's stable device id, used to target it for wake and signaling.</param>
/// <param name="Name">Its display name, the same string a local scan reports.</param>
/// <param name="RemotePlayEnabled">Whether the console is set up for remote play at all.</param>
/// <param name="CanWakeRemotely">Whether its standby settings permit a remote wake.</param>
/// <param name="Platform">
/// The family as the account service names it, the console's own <c>host-type</c> ("PS5", "PS4"), or null when
/// it didn't say. <see cref="ConsoleFamily.ForHostType"/> reads it.
/// </param>
public sealed record CloudConsole(
    string Id, string Name, bool RemotePlayEnabled, bool CanWakeRemotely, string? Platform = null);

/// <summary>
/// The account tier: signing in, staying signed in, and what that makes available.
///
/// <para>
/// The browser stays in the front end. This layer says which URL to open (<see cref="BeginSignIn"/>), the
/// front end drives its browser and hands back the URL it landed on (<see cref="CompleteSignInAsync"/>).
/// </para>
///
/// <para>
/// Every member may fail, and callers guard each independently. When <see cref="CanSignIn"/> is false every
/// other member declines. Being signed out is an ordinary state, not an error.
/// </para>
/// </summary>
public interface IAccountSession
{
    /// <summary>
    /// Whether this build can sign in. False when no OAuth client credential is configured. Check it before
    /// offering sign-in.
    /// </summary>
    bool CanSignIn { get; }

    /// <summary>The signed-in account, or null.</summary>
    AccountIdentity? Current { get; }

    /// <summary>Whether a stored credential exists to restore from, answered without touching the network.</summary>
    bool HasStoredSession { get; }

    /// <summary>
    /// Re-establishes a session from the stored credential. Null means not signed in, including when the
    /// stored credential was stale, which clears itself.
    /// </summary>
    Task<AccountIdentity?> RestoreAsync(CancellationToken cancellationToken);

    /// <summary>The URL the front end should open to begin sign-in.</summary>
    /// <exception cref="InvalidOperationException">When <see cref="CanSignIn"/> is false.</exception>
    string BeginSignIn();

    /// <summary>
    /// Whether a URL the front end has navigated to carries the sign-in result. Asked on each navigation.
    /// </summary>
    bool IsCompletionRedirect(Uri navigated);

    /// <summary>Finishes sign-in from the redirect the front end landed on.</summary>
    Task<AccountIdentity> CompleteSignInAsync(Uri redirected, CancellationToken cancellationToken);

    /// <summary>The account's consoles, from the cloud. Empty when signed out.</summary>
    Task<IReadOnlyList<CloudConsole>> ListConsolesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Where the signed-in account's picture is, or null when it has none or nobody is signed in. The front
    /// end downloads it. May throw; the picture is optional and its absence is not shown as an error.
    /// </summary>
    Task<Uri?> GetAvatarAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Asks the account service to wake the console with this id, the only wake that works off the console's
    /// network. Completing means the request was accepted, not that the console is awake; probe it to find out.
    /// </summary>
    Task WakeAsync(string cloudDeviceId, CancellationToken cancellationToken);

    /// <summary>Destroys the stored credential and forgets the session.</summary>
    void SignOut();
}
