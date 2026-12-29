using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Accounts;

/// <summary>Where the account surface currently is.</summary>
public enum AccountStep
{
    /// <summary>No credential in this build: sign-in cannot be offered.</summary>
    Unavailable,

    /// <summary>Signed out, with sign-in available.</summary>
    SignedOut,

    /// <summary>Restoring a stored session, or exchanging a fresh authorization code.</summary>
    Working,

    /// <summary>Signed in.</summary>
    SignedIn,
}

/// <summary>Everything the account surface currently shows, as one immutable value.</summary>
public sealed record AccountViewState(
    AccountStep Step,
    string Heading,
    string Detail,
    StatusTone Tone,
    bool CanSignIn,
    bool CanSignOut,
    bool IsBusy,
    string? Error,
    string AccountName,
    string AccountId,
    IReadOnlyList<CloudConsole> Consoles,
    bool ConsolesLoaded,

    // The raw reason behind Error, for a bug report. Shown small beneath it.
    string? ErrorDetail = null,

    // Where the account's picture is, for the front end to download. Null until known, and when there is none.
    Uri? Avatar = null)
{
    /// <summary>
    /// True when the account id is known, so pairing need not ask for it. Also true for a cached identity
    /// restored while offline.
    /// </summary>
    public bool HasAccountId => AccountId.Length > 0;
}
