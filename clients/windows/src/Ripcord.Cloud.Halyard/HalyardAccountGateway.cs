using System.Text.Json;
using Ripcord.Core.Accounts;
using Ripcord.Core.Platform;

namespace Ripcord.Cloud.Halyard;

/// <summary>Who is signed in, as far as the cloud tier is concerned.</summary>
/// <param name="AccountId">
/// The account identifier, decimal: the form the console pairing exchange takes, which encodes it to the 8
/// bytes that travel inside the encrypted registration body.
/// </param>
public sealed record HalyardAccount(string AccountId, string OnlineId, string Region);

/// <summary>
/// The sign-in lifecycle: <see cref="BeginSignIn"/> gives the URL a web view opens;
/// <see cref="CompleteSignInAsync"/> exchanges the redirect for tokens, identifies the account and persists the
/// refresh token; <see cref="RestoreAsync"/> trades the stored refresh token for a live session on later
/// launches; <see cref="SignOut"/> destroys the stored credential.
///
/// <para>
/// Not marshalled. It holds mutable session state. One gate (<c>_restoreGate</c>) and a sign-in generation make
/// a restore, a sign-in and a sign-out commit consistently when they overlap; nothing else is synchronized.
/// Callers in the app reach it through the presentation seam, which is dispatcher-confined.
/// </para>
/// </summary>
public sealed class HalyardAccountGateway
{
    private readonly HalyardAuthClient _auth;
    private readonly HalyardTokenProvider _tokens;
    private readonly HalyardCloudClient _cloud;
    private readonly IAccountTokenStore _store;
    private readonly HalyardClientConfig _config;
    private readonly string _clientDeviceId;

    private HalyardAccount? _account;

    public HalyardAccountGateway(
        HttpClient http,
        HalyardClientConfig config,
        IAccountTokenStore store,
        IDeviceIdentity deviceIdentity)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(deviceIdentity);

        _config = config;
        _store = store;
        _auth = new HalyardAuthClient(http, config);
        _tokens = new HalyardTokenProvider(_auth);
        _tokens.OnRefreshed(PersistRefreshed);
        _cloud = new HalyardCloudClient(http, _tokens);

        // Resolved eagerly, so a machine that cannot supply a device id fails at construction, not mid sign-in.
        _clientDeviceId = config.IsConfigured ? HalyardClientDeviceId.For(deviceIdentity) : string.Empty;
    }

    /// <summary>Whether this build has a credential at all. False means every method below will decline.</summary>
    public bool CanSignIn => _config.IsConfigured;

    /// <summary>The signed-in account, or null. Populated by a successful sign-in or restore.</summary>
    public HalyardAccount? Account => _account;

    /// <summary>
    /// True once there is a usable session in memory. A stored refresh token that has not been restored reports
    /// false; to decide whether a feature is available, use <see cref="EnsureSignedInAsync"/>.
    /// </summary>
    public bool IsSignedIn => _account is not null;

    /// <summary>
    /// Make sure the session is loaded, restoring it from the stored refresh token if it is not, and report
    /// whether there is one. Safe to call repeatedly and from anywhere; the restore happens at most once. Every
    /// path that needs the account goes through this.
    /// </summary>
    public async Task<bool> EnsureSignedInAsync(CancellationToken cancellationToken)
    {
        if (_account is not null)
        {
            return true;
        }

        if (!CanSignIn || !HasStoredSession)
        {
            return false;
        }

        try
        {
            return await RestoreAsync(cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (Exception)
        {
            // A failed restore is "not signed in", which is what the caller asked.
            return false;
        }
    }

    /// <summary>
    /// The authenticated cloud surface. Only meaningful once signed in; otherwise calls throw from the token
    /// provider.
    /// </summary>
    public HalyardCloudClient Cloud => _cloud;

    /// <summary>
    /// The client device id this gateway signs in with. Exposed because the signaling <c>localHashedId</c> must
    /// derive from the same one. Empty when this build has no credential.
    /// </summary>
    public string ClientDeviceId => _clientDeviceId;

    /// <summary>
    /// A currently-valid access token, refreshing if needed. For callers that present the token somewhere other
    /// than the cloud REST surface, the push WebSocket upgrade in particular.
    /// </summary>
    public Task<string> AccessTokenAsync(CancellationToken cancellationToken)
        => _tokens.GetAccessTokenAsync(cancellationToken);

    /// <summary>Whether a stored credential exists to restore from, without touching the network.</summary>
    public bool HasStoredSession => _store.Load() is not null;

    private readonly object _restoreGate = new();
    private Task<HalyardAccount?>? _restore;

    // Bumped by SignOut, under _restoreGate. A sign-in or restore captures it when it starts and commits its
    // result (the stored session, the account) only while it is unchanged, also under _restoreGate, so a
    // sign-out landing mid-restore is final.
    private int _signInGeneration;

    /// <summary>Run <paramref name="commit"/> only if no sign-out has happened since <paramref name="generation"/>.</summary>
    private bool CommitIfCurrent(int generation, Action commit)
    {
        lock (_restoreGate)
        {
            if (_signInGeneration != generation)
            {
                return false;
            }

            commit();
            return true;
        }
    }

    private int CurrentGeneration()
    {
        lock (_restoreGate)
        {
            return _signInGeneration;
        }
    }

    /// <summary>The URL to open in the account web flow.</summary>
    public string BeginSignIn()
    {
        if (!CanSignIn)
        {
            throw new InvalidOperationException(
                "No OAuth client credential is configured, so sign-in cannot start. Check CanSignIn first.");
        }

        return _auth.BuildAuthorizeUrl(_clientDeviceId);
    }

    /// <summary>
    /// Whether <paramref name="redirected"/> is the redirect carrying the authorization code. A web view asks
    /// this on each navigation so it knows when the flow is done.
    /// </summary>
    public bool IsCompletionRedirect(Uri redirected) => _auth.TryReadAuthorizationCode(redirected) is not null;

    /// <summary>
    /// Finish a sign-in from the redirect the web view landed on: exchange the code, identify the account, and
    /// persist the refresh token.
    /// </summary>
    /// <returns>The signed-in account.</returns>
    /// <exception cref="HalyardCloudException">
    /// When the redirect carries no code, or the exchange or account lookup fails.
    /// </exception>
    public async Task<HalyardAccount> CompleteSignInAsync(Uri redirected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redirected);

        string code = _auth.TryReadAuthorizationCode(redirected)
            ?? throw new HalyardCloudException("That redirect carried no authorization code.");

        int generation = CurrentGeneration();
        HalyardTokens tokens = await _auth
            .ExchangeCodeAsync(code, _clientDeviceId, cancellationToken)
            .ConfigureAwait(false);
        _tokens.Seed(tokens);

        try
        {
            return await IdentifyAndPersistAsync(tokens, generation, cancellationToken).ConfigureAwait(false)
                ?? throw new HalyardCloudException("Signed out while the sign-in was finishing.");
        }
        catch (Exception)
        {
            // A failed sign-in must not leave the provider seeded with the new tokens, or every later cloud call
            // would go out as that account.
            _tokens.Clear();
            _account = null;
            throw;
        }
    }

    /// <summary>
    /// Re-establish a session from the stored refresh token. Returns null when nothing is stored or the stored
    /// token is no longer good. A rejected refresh token clears the store; a failure that says nothing about the
    /// credential (a 503 at launch, say) returns null and keeps it.
    ///
    /// <para>
    /// One restore at a time, from every caller: two racing restores would both spend the refresh token, and the
    /// loser's rejection would clear the winner's stored sign-in. An account already signed in is returned
    /// without touching the network.
    /// </para>
    /// </summary>
    public async Task<HalyardAccount?> RestoreAsync(CancellationToken cancellationToken)
    {
        if (_account is { } signedIn)
        {
            return signedIn;
        }

        Task<HalyardAccount?> restore;
        lock (_restoreGate)
        {
            restore = _restore ??= RestoreOnceAsync(cancellationToken);
        }

        try
        {
            return await restore.ConfigureAwait(false);
        }
        finally
        {
            lock (_restoreGate)
            {
                // Kept only while it holds a signed-in result (and SignOut clears it then); a restore that failed
                // or found nothing can be tried again.
                if (ReferenceEquals(_restore, restore) && restore.IsCompleted && _account is null)
                {
                    _restore = null;
                }
            }
        }
    }

    private async Task<HalyardAccount?> RestoreOnceAsync(CancellationToken cancellationToken)
    {
        if (!CanSignIn)
        {
            return null;
        }

        int generation = CurrentGeneration();

        StoredAccountSession? stored = _store.Load();
        if (stored is null)
        {
            return null;
        }

        try
        {
            await _tokens.SeedFromRefreshTokenAsync(stored.RefreshToken, cancellationToken).ConfigureAwait(false);
        }
        catch (HalyardCloudException ex)
        {
            if (ex.IsCredentialRejected)
            {
                _store.Clear();
            }

            return null;
        }
        catch (Exception ex) when (IsNetworkFailure(ex, cancellationToken))
        {
            return null;   // nothing learned about the token, so the store stays as it is
        }

        HalyardTokens current = _tokens.Current
            ?? throw new HalyardCloudException("The refresh succeeded but produced no tokens.");

        // Stored now, before anything else can fail: the refresh spent the stored token, so the store must hold
        // the new one whatever happens next.
        if (!CommitIfCurrent(generation, () =>
                _store.Save(stored with { RefreshToken = current.RefreshToken, SavedAt = DateTimeOffset.UtcNow })))
        {
            // Signed out while the refresh was in flight, and the refresh then seeded the provider anyway. Unseed
            // it, unless a newer sign-in has finished since, whose tokens those now are.
            lock (_restoreGate)
            {
                if (_account is null)
                {
                    _tokens.Clear();
                }
            }

            return null;
        }

        try
        {
            return await IdentifyAndPersistAsync(current, generation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HalyardCloudException or JsonException || IsNetworkFailure(ex, cancellationToken))
        {
            // The token refreshed but the account lookup failed: a service problem, not a credential one. Fall
            // back to the cached identity, and store the new refresh token, since the refresh spent the old one.
            HalyardTokens latest = _tokens.Current ?? current;
            HalyardAccount? cached = stored.AccountId is null
                ? null
                : new HalyardAccount(stored.AccountId, stored.DisplayName ?? string.Empty, string.Empty);

            bool committed = CommitIfCurrent(generation, () =>
            {
                _store.Save(stored with { RefreshToken = latest.RefreshToken, SavedAt = DateTimeOffset.UtcNow });
                _account = cached;
            });

            return committed ? cached : null;
        }
    }

    /// <summary>Destroy the stored credential and forget the session.</summary>
    public void SignOut()
    {
        lock (_restoreGate)
        {
            // The generation first, so a sign-in or restore still running commits nothing after this.
            _signInGeneration++;

            // Then the provider: clearing it is what stops a refresh in flight from storing its tokens
            // (OnRefreshed), so the store cleared after it stays cleared.
            _tokens.Clear();   // or the next cloud call still goes out as the signed-out account
            _store.Clear();
            _account = null;

            // And the finished restore, or the next RestoreAsync would hand back the account just signed out.
            _restore = null;
        }
    }

    /// <summary>
    /// The network failed rather than the service answering: no connection, or a request timing out. A
    /// cancellation the caller asked for is not one, and still propagates.
    /// </summary>
    private static bool IsNetworkFailure(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>
    /// Store the refresh token a background refresh just received, keeping the stored identity. Without this the
    /// store would hold the token from sign-in or restore, which the first refresh spends.
    /// </summary>
    private void PersistRefreshed(HalyardTokens fresh)
    {
        try
        {
            StoredAccountSession? stored = _store.Load();
            _store.Save(new StoredAccountSession(
                fresh.RefreshToken,
                _account?.AccountId ?? stored?.AccountId,
                _account?.OnlineId ?? stored?.DisplayName,
                DateTimeOffset.UtcNow));
        }
        catch (Exception)
        {
            // The refresh worked, and callers are waiting on the token, not the disk. A store that can't be
            // written costs the next launch its sign-in; failing the refresh would cost this session too.
        }
    }

    /// <summary>Identify the account and store the session; null when a sign-out overtook it.</summary>
    private async Task<HalyardAccount?> IdentifyAndPersistAsync(
        HalyardTokens tokens, int generation, CancellationToken cancellationToken)
    {
        HalyardAccountInfo info = await _cloud.GetAccountInfoAsync(cancellationToken).ConfigureAwait(false);
        var account = new HalyardAccount(info.AccountId, info.OnlineId, info.Region);

        // Persist the refresh token the provider holds now, not the one we started with: a refresh grant returns
        // a new refresh token and spends the old one.
        HalyardTokens latest = _tokens.Current ?? tokens;
        bool committed = CommitIfCurrent(generation, () =>
        {
            _account = account;
            _store.Save(new StoredAccountSession(
                latest.RefreshToken, account.AccountId, account.OnlineId, DateTimeOffset.UtcNow));
        });

        return committed ? account : null;
    }
}
