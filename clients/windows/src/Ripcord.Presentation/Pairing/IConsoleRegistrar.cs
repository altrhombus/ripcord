using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Pairing;

/// <summary>Whether pairing can even be attempted, and if not, what to tell the user.</summary>
/// <param name="Available">True when pairing can be attempted.</param>
/// <param name="Detail">
/// Shown to the user verbatim when unavailable. Names which source of the interop constants was tried and why
/// it failed.
/// </param>
public sealed record RegistrarAvailability(bool Available, string Detail);

/// <summary>What the user supplied, plus which console it is for.</summary>
public sealed record ConsoleRegistration(
    string Host,
    string AccountId,
    string Passcode,
    ConsoleFamily Family);

/// <param name="CredentialRecord">
/// The serialized pairing record, in plaintext. The store encrypts it on the way to disk; nothing else does.
/// </param>
/// <param name="ConsoleLocalAddress">
/// The console's address on its own network, as its OFFER gave it (its LOCAL candidate), when pairing went
/// through the account: where to look for it at home (docs/console-flow.md, step 4).
/// </param>
public sealed record ConsoleRegistrationResult(
    bool Succeeded,
    string? FailureReason,
    byte[]? CredentialRecord,
    string? ConsoleLocalAddress = null);

/// <summary>
/// Performs the pairing exchange with a console. Availability is checked before the user commits; a rejected
/// code is only known after asking.
/// </summary>
public interface IConsoleRegistrar
{
    /// <summary>
    /// Whether the constants needed to pair <paramref name="family"/> are present. A synchronous file and
    /// bundle lookup, checked before the flow enters its pairing step.
    /// </summary>
    RegistrarAvailability CheckAvailability(ConsoleFamily family);

    /// <summary>
    /// Attempts the pairing exchange. An ordinary rejection is a result with <c>Succeeded: false</c> and a
    /// reason, not an exception. Callers still guard against a throw.
    /// </summary>
    Task<ConsoleRegistrationResult> RegisterAsync(ConsoleRegistration registration, CancellationToken cancellationToken);
}
