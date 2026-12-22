namespace Ripcord.Core.Input;

/// <summary>Which way the user asked to move.</summary>
public enum NavDirection
{
    None,
    Up,
    Down,
    Left,
    Right,
}

/// <summary>What one controller frame asked the interface to do.</summary>
/// <param name="Direction">
/// A movement to perform now: a fresh press or an auto-repeat tick. <see cref="NavDirection.None"/> while the
/// stick is centred, and on the frames between repeats.
/// </param>
/// <param name="Accept">The South button was pressed this frame: activate whatever has focus.</param>
/// <param name="Back">The East button was pressed this frame.</param>
/// <param name="Context">The North button was pressed: open the focused item's context menu.</param>
/// <param name="Scroll">
/// Right-stick deflection, -1..1, positive meaning "scroll up". Continuous, and not subject to auto-repeat.
/// </param>
public readonly record struct NavIntent(
    NavDirection Direction,
    bool Accept,
    bool Back,
    bool Context = false,
    float Scroll = 0)
{
    /// <summary>Nothing to do this frame.</summary>
    public static NavIntent None { get; }

    /// <summary>True when this frame asks for nothing, so a caller can return early.</summary>
    public bool IsEmpty
        => Direction == NavDirection.None && !Accept && !Back && !Context && Scroll == 0;
}

/// <summary>
/// Turns a stream of absolute controller frames into discrete navigation intents: auto-repeat after an
/// initial delay for a held stick or D-pad, rising-edge detection on buttons, and a stick deadzone the user
/// sets. Pure and clock-injected: the caller supplies <c>now</c>.
/// </summary>
public sealed class NavIntentReader
{
    /// <summary>How long a direction must be held before it starts repeating.</summary>
    public static readonly TimeSpan DefaultRepeatDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>Cadence once repeating has started.</summary>
    public static readonly TimeSpan DefaultRepeatInterval = TimeSpan.FromMilliseconds(120);

    private readonly TimeSpan _repeatDelay;
    private readonly TimeSpan _repeatInterval;

    private ControllerButtons _previousButtons = ControllerButtons.None;
    private NavDirection _heldDirection = NavDirection.None;
    private DateTimeOffset _directionHeldSince;
    private DateTimeOffset _lastRepeat;

    public NavIntentReader(TimeSpan? repeatDelay = null, TimeSpan? repeatInterval = null)
    {
        _repeatDelay = repeatDelay ?? DefaultRepeatDelay;
        _repeatInterval = repeatInterval ?? DefaultRepeatInterval;
    }

    /// <summary>
    /// How far the stick must travel before it counts as a direction. A user setting, so it can change while the
    /// app runs.
    /// </summary>
    public double StickDeadzone { get; set; } = 0.5;

    /// <summary>
    /// Read one frame. <paramref name="now"/> is the caller's clock; a caller polling a real pad passes
    /// <see cref="DateTimeOffset.UtcNow"/>.
    /// </summary>
    public NavIntent Read(in ControllerStateFrame frame, DateTimeOffset now)
    {
        NavIntent intent = new(
            ReadDirection(frame, now),
            Accept: IsRisingEdge(frame.Buttons, ControllerButtons.South),
            Back: IsRisingEdge(frame.Buttons, ControllerButtons.East),
            // North (Y, triangle) or Start (Menu, Options), the Windows and Xbox convention for "the menu for this".
            // Inside a stream neither reaches here; the session scope keeps the pad.
            Context: IsRisingEdge(frame.Buttons, ControllerButtons.North)
                || IsRisingEdge(frame.Buttons, ControllerButtons.Start),
            Scroll: ScrollOf(frame));

        _previousButtons = frame.Buttons;
        return intent;
    }

    /// <summary>
    /// Forget what is currently held, without emitting anything. For handing the pad to someone else and taking
    /// it back (a stream capturing input, a modal opening). Takes the frame, not zero, so buttons still down when
    /// control returns do not read as a fresh press.
    /// </summary>
    public void Reset(in ControllerStateFrame frame)
    {
        _previousButtons = frame.Buttons;
        _heldDirection = NavDirection.None;
    }

    private NavDirection ReadDirection(in ControllerStateFrame frame, DateTimeOffset now)
    {
        NavDirection direction = DirectionOf(frame);

        if (direction == NavDirection.None)
        {
            _heldDirection = NavDirection.None;
            return NavDirection.None;
        }

        // A new direction moves immediately and starts the clock.
        if (direction != _heldDirection)
        {
            _heldDirection = direction;
            _directionHeldSince = now;
            _lastRepeat = now;
            return direction;
        }

        // Still held: silent until the initial delay has passed, then one movement per interval.
        if (now - _directionHeldSince < _repeatDelay || now - _lastRepeat < _repeatInterval)
        {
            return NavDirection.None;
        }

        _lastRepeat = now;
        return direction;
    }

    /// <summary>
    /// D-pad or stick, whichever is asking. Checked in a fixed order, not by magnitude, so a diagonal resolves the
    /// same way every time.
    /// </summary>
    private NavDirection DirectionOf(in ControllerStateFrame frame)
    {
        float deadzone = (float)StickDeadzone;

        if ((frame.Buttons & ControllerButtons.DPadUp) != 0 || frame.LeftStickY > deadzone)
        {
            return NavDirection.Up;
        }

        if ((frame.Buttons & ControllerButtons.DPadDown) != 0 || frame.LeftStickY < -deadzone)
        {
            return NavDirection.Down;
        }

        if ((frame.Buttons & ControllerButtons.DPadLeft) != 0 || frame.LeftStickX < -deadzone)
        {
            return NavDirection.Left;
        }

        if ((frame.Buttons & ControllerButtons.DPadRight) != 0 || frame.LeftStickX > deadzone)
        {
            return NavDirection.Right;
        }

        return NavDirection.None;
    }

    /// <summary>
    /// Right-stick deflection past the deadzone, at full resolution. Zero inside the deadzone.
    /// </summary>
    private float ScrollOf(in ControllerStateFrame frame)
        => Math.Abs(frame.RightStickY) > (float)StickDeadzone ? frame.RightStickY : 0;

    private bool IsRisingEdge(ControllerButtons current, ControllerButtons button)
        => (current & button) != 0 && (_previousButtons & button) == 0;
}
