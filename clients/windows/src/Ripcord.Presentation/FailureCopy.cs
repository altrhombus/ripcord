using System.Text.RegularExpressions;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation;

/// <summary>
/// A failure in plain words, and the raw text it came from, kept for a bug report.
/// <see cref="Technical"/> is empty when the message was already plain.
/// </summary>
/// <param name="OffersSignIn">The message tells the player to sign in again, so the screen offers the way there.</param>
public sealed record PlainFailure(string Message, string Technical, bool OffersSignIn = false);

/// <summary>
/// Plain words for the failures that reach a screen. Matches markers in the raw text the backends write and
/// keeps that text as <see cref="PlainFailure.Technical"/>.
/// </summary>
public static partial class FailureCopy
{
    private static readonly (string Marker, Func<string> Message)[] PairingRules =
    [
        // Order matters: the 403 case before the general rejection.
        ("rejected by the console (HTTP 403", () => Strings.Failure_PairingCodeRejected),
        ("rejected by the console", () => Strings.Failure_PairingRefused),
        ("Could not reach the console", () => Strings.Failure_PairingUnreachable),
        ("did not contain a valid pairing record", () => Strings.Failure_PairingBadAnswer),
        ("Registration cipher is not available", () => Strings.Failure_PairingNoConstants),
        ("PlayStation Network refused the request", () => Strings.Failure_PsnRefused),
        ("Couldn't reach PlayStation Network", () => Strings.Failure_PsnUnreachable),

        // The account's pairing, when the console never joined its session. The usual cause is a console still
        // settling after a session that just ended.
        ("never joined the session", () => Strings.Failure_PairingNoAnswer),

        // The same console, having joined and then gone quiet: seen on a pairing started straight after another
        // was stopped.
        ("stopped answering on it", () => Strings.Failure_PairingNoAnswer),
    ];

    // Opens every sentence that asks for a sign-in; a connect failure carrying it offers the way to Settings.
    private const string SignInMarker = "Sign in to your PlayStation Network account";

    // Failures already written for a person, shown as they are. Checked before ConnectRules.
    private static readonly string[] AlreadyPlain =
    [
        "This PC has no network connection",
        "login passcode", "rejected the passcode", "accepted the passcode",
        "didn't start a session after sign-in",
        "Only a PS4 Pro streams at 1080p", "This PS4 doesn't stream above 720p",
        "paired without an account", "isn't linked to your account", SignInMarker,
        "is not an address this console can be reached at", "dropped each one immediately",
        "This build cannot connect through an account", "the PS4 activated as your primary PS4",
    ];

    private static readonly (string Marker, Func<string> Message)[] ConnectRules =
    [
        ("rejected (HTTP 403", () => Strings.Failure_ConnectRefused),
        ("rejected (HTTP 401", () => Strings.Failure_ConnectRefused),

        // The account route's session registration, refused. Worded differently from /sess/init's.
        ("rejected by the console (HTTP 403", () => Strings.Failure_ConnectRefused),
        ("Pair the console again", () => Strings.Failure_ConnectRepair),
        ("did not wake", () => Strings.Connect_DidNotWakeDetail),
        ("didn't wake", () => Strings.Connect_DidNotWakeDetail),
        ("The console ended the session", () => Strings.Failure_ConnectEndedWhileStarting),
        ("Control setup timed out", () => Strings.Failure_ConnectNoAnswer),
        ("didn't answer within", () => Strings.Failure_ConnectNoAnswer),
        ("no INIT_ACK", () => Strings.Failure_ConnectStreamDidNotStart),
        ("Stream key agreement did not complete", () => Strings.Failure_ConnectStreamDidNotStart),
        ("stream bring-up did not complete", () => Strings.Failure_ConnectStreamDidNotStart),
        ("never joined the session", () => Strings.Failure_ConnectOverInternet),
        ("registration seed", () => Strings.Failure_ConnectOverInternet),
        ("never offered its candidates", () => Strings.Failure_ConnectOverInternet),
        ("offered no candidate address", () => Strings.Failure_ConnectOverInternet),
        ("control association", () => Strings.Failure_ConnectOverInternet),
        ("did not open a connection to this console", () => Strings.Failure_ConnectOverInternet),
        ("Couldn't reach PlayStation Network", () => Strings.Failure_ConnectPsnUnreachable),
        ("PlayStation Network refused the request", () => Strings.Failure_ConnectPsnRefused),
        ("Signed out while", () => Strings.Failure_ConnectSignIn),
        ("Not signed in", () => Strings.Failure_ConnectSignIn),
    ];

    /// <summary>
    /// A connect failure, from the session controller's final reason. Anything unrecognised gets a general
    /// sentence and keeps its raw text as the technical detail.
    /// </summary>
    [GeneratedRegex(@"\((?:HTTP )?40[13]\)")]
    private static partial Regex AuthStatus();

    public static PlainFailure ForConnect(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new PlainFailure(Strings.Failure_ConnectGeneral, string.Empty);
        }

        foreach (string marker in AlreadyPlain)
        {
            if (raw.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return new PlainFailure(raw, string.Empty, OffersSignIn: marker == SignInMarker);
            }
        }

        foreach ((string marker, Func<string> message) in ConnectRules)
        {
            if (raw.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                string plain = message();

                // Only a 401 or 403 is about the sign-in; any other refusal is not mended by signing in again.
                if (plain == Strings.Failure_ConnectPsnRefused && !AuthStatus().IsMatch(raw))
                {
                    plain = Strings.Failure_ConnectPsnDeclined;
                }

                return new PlainFailure(
                    plain, raw, OffersSignIn: plain == Strings.Failure_ConnectPsnRefused || plain == Strings.Failure_ConnectSignIn);
            }
        }

        return new PlainFailure(Strings.Failure_ConnectGeneral, raw);
    }

    /// <summary>
    /// A pairing failure, from the registrar's or the account pairing's reason. Anything unrecognised is shown
    /// as it is.
    /// </summary>
    public static PlainFailure ForPairing(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new PlainFailure(Strings.Pairing_Failed, string.Empty);
        }

        foreach ((string marker, Func<string> message) in PairingRules)
        {
            if (raw.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return new PlainFailure(message(), raw);
            }
        }

        return new PlainFailure(raw, string.Empty);
    }
}
