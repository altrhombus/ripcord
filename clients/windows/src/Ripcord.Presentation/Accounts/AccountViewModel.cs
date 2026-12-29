using System.Globalization;
using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Threading;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Accounts;

/// <summary>
/// The account surface: sign in, stay signed in, sign out, and list the account's consoles. One instance is
/// shared by every surface that shows or reads the account.
///
/// <para>
/// Freshness is decided synchronously: each asynchronous entry point captures its generation before awaiting
/// and compares it after, on the continuation, never inside a posted <c>Mutate</c> closure.
/// </para>
/// </summary>
public sealed class AccountViewModel : ObservableState<AccountViewState>
{
    private readonly IAccountSession _session;

    /// <summary>
    /// The paired-console store, used to backfill cloud ids when the console list loads. Null skips the repair.
    /// </summary>
    private readonly IPairedConsoleStore? _consoles;

    private AccountIdentity? _identity;
    private bool _isBusy;
    private string? _error;
    private string? _errorDetail;
    private Uri? _avatar;
    private IReadOnlyList<CloudConsole> _cloudConsoles = [];
    private bool _consolesLoaded;

    /// <summary>
    /// Bumped by every operation that replaces the session, so a result from a superseded one is discarded.
    /// </summary>
    private int _generation;

    public AccountViewModel(
        IAccountSession session,
        IUiDispatcher dispatcher,
        IPairedConsoleStore? consoles = null)
        : base(dispatcher)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _consoles = consoles;
        _identity = session.Current;
    }

    /// <summary>
    /// Raised on the dispatcher whenever the signed-in account changes, including to null on sign-out.
    /// </summary>
    public event Action<AccountIdentity?>? IdentityChanged;

    /// <summary>The signed-in account's id, or empty.</summary>
    public string AccountId => _identity?.AccountId ?? string.Empty;

    /// <summary>
    /// Restores a stored session at startup. Returns without touching the network when nothing is stored or
    /// the build has no credential.
    /// </summary>
    public async Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        if (!_session.CanSignIn || !_session.HasStoredSession)
        {
            return;
        }

        int generation = BeginWork();

        try
        {
            AccountIdentity? identity = await _session.RestoreAsync(cancellationToken).ConfigureAwait(false);

            // Judged here, synchronously, before any Mutate.
            if (generation != _generation)
            {
                return;
            }

            Settle(identity, error: null);
        }
        catch (OperationCanceledException)
        {
            if (generation == _generation)
            {
                Settle(_identity, error: null);
            }
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                // A failed restore reports as signed out, with the reason.
                Settle(null, Strings.Account_RestoreFailed, ex.Message);
            }
        }
    }

    /// <summary>The URL the front end should open, or null when sign-in is unavailable.</summary>
    public string? BeginSignIn()
    {
        if (!_session.CanSignIn)
        {
            return null;
        }

        // The generation bump abandons any restore still in flight. Not busy: the sign-in page may be
        // closed without an answer, and nothing would clear it. CompleteSignInAsync marks its own work.
        _generation++;
        Mutate(() =>
        {
            _isBusy = false;
            _error = null;
        });
        return _session.BeginSignIn();
    }

    /// <summary>Whether a URL the front end navigated to carries the sign-in result.</summary>
    public bool IsCompletionRedirect(Uri navigated)
        => _session.CanSignIn && _session.IsCompletionRedirect(navigated);

    /// <summary>
    /// Finishes sign-in with the redirect the front end caught. Failure is reported through the state, not
    /// thrown: the caller is a web-view event handler.
    /// </summary>
    public async Task CompleteSignInAsync(Uri redirected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(redirected);

        int generation = _generation;
        Mutate(() =>
        {
            _isBusy = true;
            _error = null;
            _errorDetail = null;
        });

        try
        {
            AccountIdentity identity = await _session
                .CompleteSignInAsync(redirected, cancellationToken)
                .ConfigureAwait(false);

            if (generation != _generation)
            {
                return;
            }

            Settle(identity, error: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation == _generation)
            {
                Settle(null, Strings.Account_SignInIncomplete, ex.Message);
            }
        }
    }

    /// <summary>
    /// Finds the account's picture. Optional: a failure leaves the picture absent and says nothing.
    /// </summary>
    public async Task LoadAvatarAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is null || _avatar is not null)
        {
            return;
        }

        int generation = _generation;

        try
        {
            Uri? avatar = await _session.GetAvatarAsync(cancellationToken).ConfigureAwait(false);
            if (generation == _generation && avatar is not null)
            {
                Mutate(() => _avatar = avatar);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Loads the account's consoles. A failure keeps whatever was already loaded and reports the reason.
    /// </summary>
    public async Task LoadConsolesAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is null)
        {
            return;
        }

        int generation = _generation;

        try
        {
            IReadOnlyList<CloudConsole> consoles = await _session
                .ListConsolesAsync(cancellationToken)
                .ConfigureAwait(false);

            if (generation != _generation)
            {
                return;
            }

            // Repair before publishing, while both the account's list and the stored pairings are in hand.
            RepairStoredConsoles(consoles);

            Mutate(() =>
            {
                _cloudConsoles = consoles;
                _consolesLoaded = true;
                _error = null;
                _errorDetail = null;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation == _generation)
            {
                string detail = ex.Message;
                Mutate(() =>
                {
                    _error = Strings.Account_LoadConsolesFailed;
                    _errorDetail = detail;
                });
            }
        }
    }

    /// <summary>Signs out, destroying the stored credential.</summary>
    public void SignOut()
    {
        BeginWork();
        _session.SignOut();
        Settle(null, error: null);
    }

    /// <summary>
    /// Stamps the account service's id onto stored consoles that lack one, so remote wake works without
    /// re-pairing. Never throws; the repair runs again on the next load.
    /// </summary>
    private void RepairStoredConsoles(IReadOnlyList<CloudConsole> cloudConsoles)
    {
        if (_consoles is null)
        {
            return;
        }

        try
        {
            CloudConsoleMatch.Backfill(_consoles, cloudConsoles);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Starts a new operation, abandoning any in flight. Returns its generation.</summary>
    private int BeginWork()
    {
        int generation = ++_generation;
        Mutate(() =>
        {
            _isBusy = true;
            _error = null;
            _errorDetail = null;
        });
        return generation;
    }

    /// <summary>
    /// Lands on a final identity. Clears the console list when the account changes, so one account's consoles
    /// are never shown to the next.
    /// </summary>
    private void Settle(AccountIdentity? identity, string? error, string? detail = null)
    {
        bool changed = !Equals(_identity?.AccountId, identity?.AccountId);

        Mutate(() =>
        {
            _identity = identity;
            _isBusy = false;
            _error = error;
            _errorDetail = detail;

            if (changed)
            {
                _cloudConsoles = [];
                _consolesLoaded = false;
                _avatar = null;
            }
        });

        if (changed)
        {
            IdentityChanged?.Invoke(identity);
        }
    }

    protected override AccountViewState Compose()
    {
        AccountStep step = !_session.CanSignIn ? AccountStep.Unavailable
            : _isBusy ? AccountStep.Working
            : _identity is not null ? AccountStep.SignedIn
            : AccountStep.SignedOut;

        (string heading, string detail, StatusTone tone) = step switch
        {
            AccountStep.Unavailable => (
                Strings.Account_SignInUnavailableTitle,
                Strings.Account_SignInUnavailableBody,
                StatusTone.Neutral),

            AccountStep.Working => (
                Strings.Account_SigningIn,
                Strings.Account_CheckingWithPsn,
                StatusTone.Unknown),

            AccountStep.SignedIn => (
                _identity!.DisplayName.Length > 0 ? _identity.DisplayName : Strings.Account_SignedIn,
                RegionName(_identity.Region) is { } region
                    ? string.Format(CultureInfo.CurrentCulture, Strings.Account_SignedInWithRegion, region)
                    : Strings.Account_SignedInNoRegion,
                StatusTone.Positive),

            _ => (
                Strings.Account_NotSignedIn,
                Strings.Account_SignInPitch,
                StatusTone.Neutral),
        };

        return new AccountViewState(
            Step: step,
            Heading: heading,
            Detail: detail,
            Tone: tone,
            CanSignIn: _session.CanSignIn && _identity is null && !_isBusy,
            CanSignOut: _identity is not null && !_isBusy,
            IsBusy: _isBusy,
            Error: _error,
            ErrorDetail: _errorDetail,
            Avatar: _avatar,
            AccountName: _identity?.DisplayName ?? string.Empty,
            AccountId: _identity?.AccountId ?? string.Empty,
            Consoles: _cloudConsoles,
            ConsolesLoaded: _consolesLoaded);
    }

    /// <summary>
    /// The account's region as a display name, or null when <paramref name="code"/> is not a recognisable
    /// two-letter country code. The service reports the code in lowercase.
    /// </summary>
    internal static string? RegionName(string code)
    {
        if (code.Length != 2 || !code.All(char.IsAsciiLetter))
        {
            return null;
        }

        try
        {
            return new RegionInfo(code.ToUpperInvariant()).DisplayName;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
