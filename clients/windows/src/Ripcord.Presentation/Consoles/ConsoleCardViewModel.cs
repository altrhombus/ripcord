using Ripcord.Core.Consoles;
using Ripcord.Presentation.Threading;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// A card in the console list: the persisted <see cref="PairedConsole"/> plus the live reachability a background
/// probe fills in. The status is a snapshot from the last probe, refreshed on navigation, not polled.
/// </summary>
public sealed class ConsoleCardViewModel : ObservableState<ConsoleCardState>
{
    private readonly Func<DateTimeOffset> _clock;

    private PairedConsole _console;
    private ConsoleReachability _reachability = ConsoleReachability.Checking;
    private bool _highlighted;
    private CardDensity _density = CardDensity.Grid;
    private CardGeometry _geometry = CardMetrics.For(0, consoleCount: 2).Geometry;
    private bool _pointerOver;
    private bool _pressed;

    /// <param name="console">The stored record.</param>
    /// <param name="dispatcher">The UI dispatcher.</param>
    /// <param name="clock">The clock for the last-played caption. Defaults to UTC now.</param>
    public ConsoleCardViewModel(
        PairedConsole console,
        IUiDispatcher dispatcher,
        Func<DateTimeOffset>? clock = null)
        : base(dispatcher)
    {
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The stored record. Replaced wholesale by <see cref="Update"/>, never mutated.</summary>
    public PairedConsole Console => _console;

    /// <summary>The family this console belongs to.</summary>
    public ConsoleFamily Family => ConsoleFamily.ForPlatformName(_console.Platform);

    /// <summary>What a probe last reported. Setting it recomposes the whole card.</summary>
    public ConsoleReachability Reachability
    {
        get => _reachability;
        set => Mutate(() => _reachability = value);
    }

    /// <summary>
    /// Set while the pointer is over this card; drives the card's hover wash. Pointer only, never focus:
    /// hover is a wash and focus is a ring (design.md).
    /// </summary>
    public bool IsHighlighted
    {
        get => _highlighted;
        set => Mutate(() => _highlighted = value);
    }

    /// <summary>
    /// How large this card is drawn. Set by the page from <see cref="CardMetrics.For"/> when the viewport or
    /// the console count changes.
    /// </summary>
    public CardDensity Density
    {
        get => _density;
        set => Mutate(() => _density = value);
    }

    /// <summary>
    /// The wedge, insets and type steps at the card's size. Set with <see cref="Density"/>, from the same
    /// <see cref="CardMetrics.For"/> answer.
    /// </summary>
    public CardGeometry Geometry
    {
        get => _geometry;
        set => Mutate(() => _geometry = value);
    }

    /// <summary>
    /// The pointer is over this card; drives the wedge's response, as <see cref="IsHighlighted"/> drives the
    /// card's wash. Pointer only, never focus.
    /// </summary>
    public bool IsPointerOver
    {
        get => _pointerOver;
        set => Mutate(() => _pointerOver = value);
    }

    /// <summary>The card is being pressed.</summary>
    public bool IsPressed
    {
        get => _pressed;
        set => Mutate(() => _pressed = value);
    }

    /// <summary>
    /// Swaps in an updated record, after a rename or a connect, so the card updates in place. Rebuilding the
    /// list would lose gamepad focus.
    /// </summary>
    public void Update(PairedConsole updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        Mutate(() => _console = updated);
    }

    /// <summary>Re-derives the last-played caption, which goes stale as the clock moves.</summary>
    public void RefreshElapsed() => Refresh();

    protected override ConsoleCardState Compose()
    {
        ConsoleFamily family = Family;
        bool wake = _reachability is ConsoleReachability.Resting or ConsoleReachability.PreparingForRest;

        // A word beside the dot: colour must not be the only carrier of the status.
        string statusLabel = _reachability switch
        {
            ConsoleReachability.Online => "Ready",
            ConsoleReachability.Resting => Strings.Console_RestMode,
            ConsoleReachability.Offline => "Offline",

            ConsoleReachability.Away => "Away",

            // Not "Offline": we don't know it's off, only that it can't be reached from this PC.
            ConsoleReachability.HomeOnly => Strings.Console_HomeOnly,
            ConsoleReachability.NeedsSignIn => Strings.Console_NeedsSignIn,
            ConsoleReachability.PreparingForRest => Strings.Console_GoingToSleep,
            _ => Strings.Console_Checking,
        };

        // What activating the card does. Playing wakes a resting console, so its label promises both.
        string actionLabel = _reachability switch
        {
            ConsoleReachability.Resting or ConsoleReachability.PreparingForRest => Strings.Console_WakeAndPlay,

            ConsoleReachability.Offline => Strings.Console_CannotReach,
            ConsoleReachability.HomeOnly or ConsoleReachability.NeedsSignIn => Strings.Console_CannotReach,

            // The same verb as a local console.
            ConsoleReachability.Away => "Play",
            _ => "Play",
        };

        return new ConsoleCardState(
            DisplayName: _console.DisplayName,
            Host: _console.Host,

            // The family alone. The address stays off the card; the details dialog has it.
            Details: family.ShortName,
            Accent: family.Accent,
            Reachability: _reachability,
            StatusLabel: statusLabel,
            StatusTone: _reachability switch
            {
                ConsoleReachability.Online => StatusTone.Positive,
                // In transit shares rest's tone, so the dot does not jump hue when it lands.
                ConsoleReachability.Resting or ConsoleReachability.PreparingForRest => StatusTone.Caution,
                ConsoleReachability.Offline or ConsoleReachability.HomeOnly or ConsoleReachability.NeedsSignIn
                    => StatusTone.Neutral,

                // Caution, not Positive: Away means the account lists the console, not that it is awake.
                ConsoleReachability.Away => StatusTone.Caution,
                _ => StatusTone.Unknown,
            },

            // While the probe is in flight the dot is replaced by a spinner.
            IsChecking: _reachability == ConsoleReachability.Checking,
            PrimaryActionLabel: actionLabel,

            // Offline keeps the play glyph: a console being switched off is not a fault.
            ActionGlyph: wake ? ActionGlyph.Wake : ActionGlyph.Play,

            // False only when the console did not answer at all. Presentation only: it dims the action. It does
            // not gate connecting, and a front end must not wire it to IsEnabled: one lost datagram can report
            // a powered-on console as unreachable. Away is reachable.
            IsReachable: _reachability is not
                (ConsoleReachability.Offline or ConsoleReachability.HomeOnly or ConsoleReachability.NeedsSignIn),
            LastConnectedLabel: LastPlayed.Describe(_console.LastConnectedUtc, _clock()),
            IsHighlighted: _highlighted,
            Density: _density,
            Geometry: _geometry,
            IsPointerOver: _pointerOver,
            IsPressed: _pressed,

            // The grid item's accessible name, as one sentence: name, family, state, and what activating it does.
            AutomationName: $"{_console.DisplayName}, {family.ShortName}, {statusLabel}. {actionLabel}");
    }
}
