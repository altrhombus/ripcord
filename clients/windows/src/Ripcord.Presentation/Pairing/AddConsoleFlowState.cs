using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Pairing;

/// <summary>The steps of the add-a-console flow, in order.</summary>
public enum AddConsoleStep
{
    Family,
    Find,
    Link,
    Pairing,
    Done,
}

/// <summary>
/// How to prove to the console that this PC may connect. The user picks; both are offered wherever both can
/// work.
/// </summary>
public enum PairingRoute
{
    /// <summary>The console confirms this PC through the signed-in account. No code.</summary>
    Account,

    /// <summary>An 8-digit code read off the console's own screen.</summary>
    Code,
}

/// <summary>Everything the add-console flow currently shows, as one immutable value.</summary>
public sealed record AddConsoleFlowState(
    AddConsoleStep Step,
    int ReachedDash,
    ConsoleFamily Family,
    string? FamilyNote,
    string FindHeading,
    string FindSubheading,
    bool IsScanning,
    bool ManualEntryOpen,
    string LinkHeading,
    string ConsoleStepsText,
    bool CanPair,
    bool AccountPairingOffered,
    bool CanPairWithAccount,
    string AccountPairingNote,

    /// <summary>
    /// The tone of the note above. It follows the note, not <see cref="CanPairWithAccount"/>: the route can
    /// be available with a condition attached. Never an error tone.
    /// </summary>
    StatusTone AccountPairingNoteTone,

    /// <summary>
    /// Which route the link step is set up for. The step shows one route at a time.
    /// </summary>
    PairingRoute Route,

    /// <summary>
    /// Whether to offer the choice of route. False when only one route can work.
    /// </summary>
    bool RouteChoiceOffered,

    /// <summary>
    /// What the link to the other route says. Empty when there is only one route.
    /// </summary>
    string SwitchRouteLabel,

    /// <summary>
    /// What signing in would save this user. Empty when they are signed in already, or when this build has no
    /// account credential. An invitation: the code route works without it.
    /// </summary>
    string SignInInvitation,

    /// <summary>The invitation's own button label. Empty when there is no invitation.</summary>
    string SignInActionLabel,

    /// <summary>
    /// Sign-in is being offered ahead of the code form. When true the form is not drawn and the offer is the
    /// step's content; <see cref="CodeRouteLabel"/> is the way past it.
    /// </summary>
    bool SignInLeads,

    /// <summary>
    /// Why a sign-in started from this step could not run, or empty. Empty after a cancelled sign-in too.
    /// </summary>
    string SignInError,

    /// <summary>The label of the way to the code form, past the sign-in offer.</summary>
    string CodeRouteLabel,

    /// <summary>What the lead offer says. Empty unless <see cref="SignInLeads"/>.</summary>
    string SignInLeadText,

    bool CodeEntryShown,

    /// <summary>The label for the step's single commit button, which names the route it will take.</summary>
    string PairActionLabel,

    /// <summary>
    /// The label for leaving the last step, beside Play now. Not "Save": the record has been on disk since
    /// the console registered.
    /// </summary>
    string DoneActionLabel,
    bool AccountIdIsAutomatic,
    string AccountIdNote,
    string? LinkError,
    string LinkErrorDetail,
    string PairingStatus,
    string PairingHint,
    bool CanGoBack,

    /// <summary>The pairing step offers Stop: the wait for the console to confirm through the account.</summary>
    bool CanStopPairing,

    /// <summary>
    /// Whether going back stays in the flow, at an earlier step. False on the first step, where back means
    /// leaving, which is the title bar's job. The page draws its own Back only when this is true.
    /// </summary>
    bool HasPreviousStep,
    string SuggestedName,
    string DoneSubtext,

    /// <summary>
    /// Nothing answered and nobody is signed in: the find step leads with signing in, which would show the
    /// player's consoles wherever they are (docs/console-flow.md, "The add page is one list").
    /// </summary>
    bool FindSignInLeads = false,

    /// <summary>What that lead says. Empty unless <see cref="FindSignInLeads"/>.</summary>
    string FindSignInText = "",

    /// <summary>
    /// The short checks for a scan that found nothing and an account that offers nothing either, or empty.
    /// </summary>
    string FindChecks = "")
{
    /// <summary>True during the pairing exchange, when a step change should not be interrupted.</summary>
    public bool IsPairing => Step == AddConsoleStep.Pairing;
}

/// <summary>Raised when the flow ends with a saved console, and whether the user asked to play immediately.</summary>
public sealed record AddConsoleCompletion(Ripcord.Core.Consoles.PairedConsole Console, bool ConnectNow);

/// <summary>The flow's tunables, each with a default.</summary>
public sealed class AddConsoleFlowOptions
{
    /// <summary>How long a scan runs. Long enough for a resting console, which answers slowly.</summary>
    public TimeSpan SearchWindow { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>How long to give the console to answer a registration request before giving up.</summary>
    public TimeSpan RegistrationTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long to give the account route, which is a longer exchange than the code route: a WebSocket
    /// upgrade, a session create, a command to the console, the console generating and publishing the seed,
    /// and then the same registration POST the code route makes.
    /// </summary>
    public TimeSpan AccountPairingTimeout { get; init; } = TimeSpan.FromSeconds(75);

    /// <summary>The shortest link code that is worth sending. Consoles show eight digits.</summary>
    public int MinimumPasscodeLength { get; init; } = 8;

    /// <summary>
    /// Opened from the first-run setup, which the user goes back to once a console is paired: the last step then
    /// offers "Continue setup" in place of "Play now" and "Done", and nothing connects.
    /// </summary>
    public bool PartOfSetup { get; init; }
}
