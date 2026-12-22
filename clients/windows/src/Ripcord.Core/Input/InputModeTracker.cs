namespace Ripcord.Core.Input;

/// <summary>How the person is driving the app right now.</summary>
public enum InputMode
{
    /// <summary>Mouse, trackpad or pen. The desk case, and the startup assumption.</summary>
    Pointer,

    /// <summary>A gamepad. The couch case: prompts stay on screen and focus visuals matter at distance.</summary>
    Controller,

    /// <summary>Physical keys. Directional model matches the pad's; prompts only for non-obvious keys.</summary>
    Keyboard,

    /// <summary>Direct touch. Every action already corresponds to a visible control, so prompts are noise.</summary>
    Touch,
}

/// <summary>
/// Decides which input mode the app is in, and keeps it stable: the hint bar's button prompts and the focus
/// visuals follow it. Switching to Controller is immediate. Switching away from Controller needs a deliberate
/// act (a click, a key, a touch) and then a dwell. Pointer movement never switches modes. Pure and
/// clock-injected.
/// </summary>
public sealed class InputModeTracker
{
    /// <summary>
    /// How long a non-controller signal must persist before it takes the mode away from Controller.
    /// </summary>
    public static readonly TimeSpan DefaultSwitchAwayDwell = TimeSpan.FromMilliseconds(700);

    private readonly TimeSpan _dwell;

    private InputMode _pending;
    private DateTimeOffset? _pendingSince;

    public InputModeTracker(InputMode initial = InputMode.Pointer, TimeSpan? switchAwayDwell = null)
    {
        Mode = initial;
        _pending = initial;
        _dwell = switchAwayDwell ?? DefaultSwitchAwayDwell;
    }

    /// <summary>The current mode. Only ever changes inside a <c>Report*</c> call, never on its own.</summary>
    public InputMode Mode { get; private set; }

    /// <summary>Raised when <see cref="Mode"/> changes.</summary>
    public event Action<InputMode>? ModeChanged;

    /// <summary>
    /// A gamepad did something deliberate: a button, or a stick past its deadzone. Takes effect at once.
    /// </summary>
    public void ReportControllerActivity(DateTimeOffset now) => Apply(InputMode.Controller, now);

    /// <summary>A key was pressed. Deliberate, so it starts the dwell.</summary>
    public void ReportKeyboardActivity(DateTimeOffset now) => Apply(InputMode.Keyboard, now);

    /// <summary>
    /// A pointer button was pressed, or the wheel turned. Movement is not reported here and cannot change the
    /// mode.
    /// </summary>
    public void ReportPointerActivity(DateTimeOffset now) => Apply(InputMode.Pointer, now);

    /// <summary>A touch contact began.</summary>
    public void ReportTouchActivity(DateTimeOffset now) => Apply(InputMode.Touch, now);

    private void Apply(InputMode signal, DateTimeOffset now)
    {
        // Already there. A signal for the current mode clears any pending switch.
        if (signal == Mode)
        {
            _pending = Mode;
            _pendingSince = null;
            return;
        }

        // To Controller: no dwell.
        if (signal == InputMode.Controller)
        {
            _pending = InputMode.Controller;
            _pendingSince = null;
            Set(InputMode.Controller);
            return;
        }

        // Only leaving Controller dwells; any other switch is immediate.
        if (Mode != InputMode.Controller)
        {
            Set(signal);
            return;
        }

        if (signal != _pending || _pendingSince is null)
        {
            _pending = signal;
            _pendingSince = now;
            return;
        }

        if (now - _pendingSince >= _dwell)
        {
            _pendingSince = null;
            Set(signal);
        }
    }

    private void Set(InputMode mode)
    {
        if (mode == Mode)
        {
            return;
        }

        Mode = mode;
        ModeChanged?.Invoke(mode);
    }
}
