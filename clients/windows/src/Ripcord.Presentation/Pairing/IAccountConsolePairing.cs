using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Pairing;

/// <summary>Whether this build can pair through the signed-in account, and if not, what to say.</summary>
/// <param name="Available">True when the route can be offered.</param>
/// <param name="Detail">
/// Shown to the user verbatim when unavailable. Names what is missing: the interop constants, or the account
/// credential this build was made without.
/// </param>
public sealed record AccountPairingAvailability(bool Available, string Detail);

/// <summary>
/// What an account pairing needs: where the console is, who is asking, and which console the account service
/// should be told to talk to.
/// </summary>
/// <param name="Host">
/// The console's address on this network, or null for a console that didn't answer here. The registration
/// exchange is still a direct one, but the console's own OFFER says where to reach it: with no host, pairing aims
/// only at what the console offers, as an internet connect does (docs/console-flow.md, step 4).
/// </param>
/// <param name="AccountId">The signed-in account's id.</param>
/// <param name="CloudDeviceId">
/// The console's id in the account's own console list. Required: only the cloud id names the console to the
/// account service, so a hand-typed address cannot take this route.
/// </param>
public sealed record AccountPairingRequest(
    string? Host,
    string AccountId,
    string CloudDeviceId,
    ConsoleFamily Family);

/// <summary>
/// Pairs a console through the signed-in account, with no code read off the console's screen. Separate from
/// <see cref="IConsoleRegistrar"/>, the local code route, which must work in a build with no account
/// credential. Both return a <see cref="ConsoleRegistrationResult"/>: a pairing record, in plaintext, for the
/// store to encrypt.
/// </summary>
public interface IAccountConsolePairing
{
    /// <summary>
    /// Whether this build and machine could pair through an account: the constants are present and there is a
    /// credential to reach the account service with. Says nothing about the current user or console.
    /// Synchronous; it reads files.
    /// </summary>
    AccountPairingAvailability CheckAvailability(ConsoleFamily family);

    /// <summary>
    /// Runs the account pairing. An ordinary refusal (a console that never answers, an expired token) is a
    /// result with <c>Succeeded: false</c> and a reason, not an exception. Callers still guard against a throw.
    /// </summary>
    Task<ConsoleRegistrationResult> PairAsync(AccountPairingRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The null object for a build with no account credential, or a front end that composed no account tier.
/// </summary>
public sealed class UnavailableAccountPairing : IAccountConsolePairing
{
    /// <param name="detail">
    /// Why it is unavailable, in the user's terms. Defaults to the reason for a build made without the OAuth
    /// credential.
    /// </param>
    public UnavailableAccountPairing(string? detail = null)
        => Detail = detail ?? Strings.Pairing_NoSignInUseCode;

    public string Detail { get; }

    public AccountPairingAvailability CheckAvailability(ConsoleFamily family)
        => new(false, Detail);

    public Task<ConsoleRegistrationResult> PairAsync(
        AccountPairingRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ConsoleRegistrationResult(false, Detail, null));
}
