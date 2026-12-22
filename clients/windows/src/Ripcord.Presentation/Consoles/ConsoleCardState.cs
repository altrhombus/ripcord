namespace Ripcord.Presentation.Consoles;

/// <summary>Reachability of a paired console, as a discovery probe reports it.</summary>
public enum ConsoleReachability
{
    /// <summary>Probe in flight; nothing known yet. The initial state of every row.</summary>
    Checking,

    /// <summary>Answered discovery with 200: awake and ready to stream.</summary>
    Online,

    /// <summary>Answered discovery with 620: in rest mode. Connecting will wake it.</summary>
    Resting,

    /// <summary>Did not answer. Powered off, off the LAN, or its stored address has changed.</summary>
    Offline,

    /// <summary>
    /// Did not answer on this network, but the account service lists it as available for remote play, so the
    /// account route can reach it. A discovery probe cannot tell this from <see cref="Offline"/>.
    /// </summary>
    Away,
    /// <summary>
    /// Did not answer, this PC is not on the network its address belongs to, and the account can't reach it:
    /// a console that can only be played at home (docs/console-flow.md). Not a fault.
    /// </summary>
    HomeOnly,

    /// <summary>Away from its network, and the account could reach it, but nobody is signed in.</summary>
    NeedsSignIn,

    /// <summary>
    /// We asked the console to rest as we disconnected and it has not settled yet. Transitional: a bounded
    /// re-check watches it until it reaches <see cref="Resting"/> or <see cref="Offline"/>.
    /// </summary>
    PreparingForRest,
}

/// <summary>
/// What a status colour means, never the colour itself. Each front end maps these to its own palette.
/// </summary>
public enum StatusTone
{
    /// <summary>Nothing known yet.</summary>
    Unknown,

    /// <summary>Ready.</summary>
    Positive,

    /// <summary>Needs an extra step, but will work: rest mode, or settling into it.</summary>
    Caution,

    /// <summary>Not available, and that is not a fault. Offline uses this, not an error tone.</summary>
    Neutral,
}

/// <summary>Which glyph the card's primary action shows.</summary>
public enum ActionGlyph
{
    /// <summary>Play. Also used for an unreachable console; see <see cref="ConsoleCardState.IsReachable"/>.</summary>
    Play,

    /// <summary>Power, for when connecting implies waking the console first.</summary>
    Wake,
}

/// <summary>
/// Everything a console card shows, as one immutable value, recomposed whole. Carries semantic tokens and
/// bools, never a UI type; each front end maps them to its own.
/// </summary>
public sealed record ConsoleCardState(
    string DisplayName,
    string Host,
    string Details,
    AccentRole Accent,
    ConsoleReachability Reachability,
    string StatusLabel,
    StatusTone StatusTone,
    bool IsChecking,
    string PrimaryActionLabel,
    ActionGlyph ActionGlyph,
    bool IsReachable,
    string? LastConnectedLabel,
    bool IsHighlighted,

    /// <summary>How large the card is drawn; see <see cref="CardMetrics"/>.</summary>
    CardDensity Density,

    /// <summary>The wedge, insets and type steps at the size the card is drawn. See <see cref="CardGeometry"/>.</summary>
    CardGeometry Geometry,

    /// <summary>The pointer is over the card. Hover only, not focus.</summary>
    bool IsPointerOver,

    /// <summary>The card is being pressed.</summary>
    bool IsPressed,
    string AutomationName)
{
    /// <summary>True when there is a last-played caption to show.</summary>
    public bool HasLastConnected => LastConnectedLabel is not null;
}
