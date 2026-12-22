using Ripcord.Core.Sessions;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Sessions;

/// <summary>
/// How a pad is attached. A portable mirror of the input stack's own transport enum; the front end maps onto it.
/// </summary>
public enum ControllerLink
{
    Unknown,
    Usb,
    Bluetooth,
}

/// <summary>
/// What route, if any, the rung-1 notice may offer for going a rung deeper. Semantic, never a key name: the
/// front end chooses the glyph or word.
/// </summary>
public enum AlertHint
{
    /// <summary>Say nothing. The pad case: nothing in the stream layer takes gamepad input.</summary>
    None,

    /// <summary>A keyboard shortcut is available. The front end names the key.</summary>
    Key,

    /// <summary>The notice itself is the control. The touch case.</summary>
    Tap,
}

/// <summary>One capability worth advertising about the picture currently on screen.</summary>
/// <param name="Accent">
/// Whether it is the headline capability, not a supporting one. Emphasis, not colour: the front end picks the brush.
/// </param>
public readonly record struct CapabilityPill(string Label, bool Accent);

/// <summary>
/// Everything the streaming surface shows, as one value. The overlay fields change a handful of times per
/// session; <see cref="SessionDiagnosticsState"/> changes twice a second.
/// </summary>
public sealed record SessionViewState(
    bool StatusVisible,
    string StatusHeadline,
    string StatusDetail,
    /// <summary>The raw reason behind a failure, shown small under it for a bug report; empty otherwise.</summary>
    string StatusTechnical,

    /// <summary>Whether to show a busy indicator: something is still in progress.</summary>
    bool StatusBusy,

    /// <summary>
    /// Whether to offer the retry/leave actions. True exactly when the status is terminal: a state the session
    /// will not leave on its own.
    /// </summary>
    bool StatusActionsVisible,

    /// <summary>
    /// Whether "Back to consoles" is the action that leads, not trying again. True when the console ended the
    /// stream itself, most often because the player just put it into rest mode.
    /// </summary>
    bool StatusLeadsBack,

    /// <summary>
    /// The failure says to sign in again, so the actions include the way to the account settings. Without it
    /// the message names a place and offers no way there.
    /// </summary>
    bool StatusSignInVisible,
    string StatusSignInLabel,

    /// <summary>What the try-again action says: "Try again" after a failure, "Wake &amp; play" once the console ended it.</summary>
    string StatusRetryLabel,

    /// <summary>
    /// The status is up over a picture, not over black: this stream has shown video, and its last frame stays
    /// on screen while it reconnects. The cue for the front end to put something behind the words.
    /// </summary>
    bool StatusOverPicture,

    /// <summary>
    /// What the quiet way out says: "Stop trying" while reconnecting, "Back to consoles" while connecting
    /// (design.md).
    /// </summary>
    string ConnectEscapeLabel,

    /// <summary>A quiet way out of a connect that has run long enough to feel stuck. Not offered on entry.</summary>
    bool ConnectEscapeVisible,

    /// <summary>
    /// The session is live and a picture is arriving. The front end's cue to go immersive.
    /// </summary>
    bool IsStreamLive,

    /// <summary>
    /// Rung 1 of the HUD: something is wrong and has stayed wrong long enough to say over a running game.
    /// Gated by <see cref="HealthAlertGate"/>, and suppressed while the status overlay is up and once the HUD
    /// is open.
    /// </summary>
    bool AlertVisible,

    /// <summary>Whether the notice may offer a way deeper, and by what route.</summary>
    AlertHint AlertHint,

    /// <summary>How much of the HUD is on screen.</summary>
    DiagnosticsRung Rung,

    /// <summary>
    /// How far the connect sequence has got, for the trail. <see langword="null"/> whenever the status on
    /// screen is not a step of a connect: a stall, a failure, a close.
    /// </summary>
    ConnectPhase? Phase,

    /// <summary>
    /// Which pads are attached, one per line. Changes when hardware is plugged in, not on the stats cadence.
    /// </summary>
    string ConnectedControllers,

    SessionDiagnosticsState Diagnostics)
{
    public static SessionViewState Initial { get; } = new(
        StatusVisible: true,
        StatusHeadline: Strings.Session_Starting,
        StatusDetail: string.Empty,
        StatusTechnical: string.Empty,
        StatusBusy: true,
        StatusActionsVisible: false,
        StatusLeadsBack: false,
        StatusSignInVisible: false,
        StatusSignInLabel: Strings.Session_OpenSettings,
        StatusRetryLabel: Strings.Session_TryAgain,
        StatusOverPicture: false,
        ConnectEscapeLabel: Strings.Session_BackToConsoles,
        ConnectEscapeVisible: false,
        IsStreamLive: false,
        AlertVisible: false,
        AlertHint: AlertHint.Key,
        Rung: DiagnosticsRung.Hidden,
        Phase: null,
        ConnectedControllers: Strings.Session_NoControllers,
        Diagnostics: SessionDiagnosticsState.Empty);
}

/// <summary>
/// The diagnostics overlay's readout. The strings are finished: <see cref="SessionViewModel"/> does the
/// formatting, arithmetic and threshold judgement.
/// </summary>
public sealed record SessionDiagnosticsState(
    // ---- device ----
    string Adapter,

    // ---- video ----
    string Colour,
    string VideoFormat,
    string HdrOutput,
    /// <summary>The tone-map's source peak and the frame's measured one; empty, and the row hidden, unless Ripcord is
    /// tone-mapping.</summary>
    string ToneMapPeak,
    string HeroResolution,
    string HeroFps,
    string HeroBitrate,
    IReadOnlyList<CapabilityPill> CapabilityPills,

    /// <summary>
    /// A stable identity for the pill set, so a front end that builds elements for each pill can skip the
    /// rebuild when nothing has changed.
    /// </summary>
    string CapabilityPillSignature,

    string Decoder,

    // ---- target ----
    string Requested,
    string Adaptive,
    bool AdaptiveVisible,
    string Reason,
    bool ReasonVisible,

    // ---- link ----
    string Link,

    /// <summary>Fraction of the configured bitrate cap currently in use, clamped to 0..1.</summary>
    double HeadroomUsedFraction,
    string Headroom,
    string Power,

    // ---- pipeline ----
    string Audio,
    string Decode,
    string Queues,
    string Path,

    // ---- verdict ----
    string Health,
    string HealthTip,

    /// <summary>
    /// The rung-1 line: the same verdict as <see cref="Health"/>, plus the single clause a player can act on
    /// (<see cref="StreamHealthVerdict.Notice"/>).
    /// </summary>
    string HealthNotice,
    StreamHealthLevel HealthLevel,

    /// <summary>Loss as a percentage, for rung 2. The panel plots it; the summary strip states it.</summary>
    string HeroLoss,

    /// <summary>
    /// The decoded picture size as numbers, for the front end's letterbox computation
    /// (<see cref="HudPlacement"/>).
    /// </summary>
    int VideoWidth,
    int VideoHeight,

    // ---- instrument severities ----

    /// <summary>
    /// How each plotted metric stands against its own threshold; it sets the stroke's colour
    /// (<see cref="MetricPlot"/>). Bitrate has no severity.
    /// </summary>
    MetricSeverity FramesSeverity,
    MetricSeverity LatencySeverity,
    MetricSeverity LossSeverity)
{
    public static SessionDiagnosticsState Empty { get; } = new(
        Adapter: "—",
        Colour: "—",
        VideoFormat: "—",
        HdrOutput: "—",
        ToneMapPeak: string.Empty,
        HeroResolution: "—",
        HeroFps: "0",
        HeroBitrate: "—",
        CapabilityPills: [],
        CapabilityPillSignature: string.Empty,
        Decoder: "—",
        Requested: string.Empty,
        Adaptive: string.Empty,
        AdaptiveVisible: false,
        Reason: string.Empty,
        ReasonVisible: false,
        Link: "—",
        HeadroomUsedFraction: 0,
        Headroom: string.Empty,
        Power: string.Empty,
        Audio: string.Empty,
        Decode: string.Empty,
        Queues: string.Empty,
        Path: string.Empty,
        Health: Strings.Session_NotConnectedYet,
        HealthTip: Strings.Session_WaitingToStart,
        HealthNotice: Strings.Session_NotConnectedYet,
        HealthLevel: StreamHealthLevel.Info,
        HeroLoss: "—",
        VideoWidth: 0,
        VideoHeight: 0,
        FramesSeverity: MetricSeverity.Normal,
        LatencySeverity: MetricSeverity.Normal,
        LossSeverity: MetricSeverity.Normal);
}
