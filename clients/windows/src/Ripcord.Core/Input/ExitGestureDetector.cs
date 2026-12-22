using Ripcord.Core.Settings;

namespace Ripcord.Core.Input;

/// <summary>
/// Recognises the "leave the stream" controller gesture, the way out for a handheld with no keyboard or mouse
/// while input is being forwarded. The default is Start + Select + L1 + R1 held together. It avoids the
/// home (Guide) button, which must keep reaching the console, and the hold guards against an accidental
/// simultaneous press. Pure and clock-injected.
/// </summary>
public sealed class ExitGestureDetector(ExitGesture gesture, TimeSpan? holdDuration = null)
{
    /// <summary>Long enough to rule out an accident, short enough not to feel unresponsive.</summary>
    public static readonly TimeSpan DefaultHold = TimeSpan.FromMilliseconds(600);

    private readonly ExitGesture _gesture = gesture;
    private readonly TimeSpan _hold = holdDuration ?? DefaultHold;

    private DateTimeOffset? _heldSince;
    private bool _fired;

    /// <summary>Progress toward triggering, 0..1, so the UI can show the hold filling.</summary>
    public double Progress { get; private set; }

    /// <summary>
    /// Feed one controller frame. Returns true exactly once per completed gesture; the buttons must be released
    /// and re-pressed to trigger again.
    /// </summary>
    public bool Update(in ControllerStateFrame frame, DateTimeOffset now)
    {
        if (!IsComboHeld(frame.Buttons))
        {
            _heldSince = null;
            _fired = false;
            Progress = 0;
            return false;
        }

        _heldSince ??= now;

        TimeSpan held = now - _heldSince.Value;
        Progress = _hold > TimeSpan.Zero ? Math.Clamp(held / _hold, 0, 1) : 1;

        if (_fired || held < _hold)
        {
            return false;
        }

        _fired = true;
        Progress = 1;
        return true;
    }

    /// <summary>Forget any in-progress hold. Call when the stream ends or focus is lost.</summary>
    public void Reset()
    {
        _heldSince = null;
        _fired = false;
        Progress = 0;
    }

    private bool IsComboHeld(ControllerButtons buttons) => _gesture switch
    {
        ExitGesture.StartSelectShoulders =>
            buttons.HasFlag(ControllerButtons.Start)
            && buttons.HasFlag(ControllerButtons.Select)
            && buttons.HasFlag(ControllerButtons.LeftShoulder)
            && buttons.HasFlag(ControllerButtons.RightShoulder),

        ExitGesture.BothSticksClicked =>
            buttons.HasFlag(ControllerButtons.LeftStick)
            && buttons.HasFlag(ControllerButtons.RightStick),

        _ => false,
    };

    /// <summary>Short player-facing description, for the on-screen hint and the settings page.</summary>
    public static string Describe(ExitGesture gesture) => Describe(gesture, PadFamily.Vendor);

    /// <summary>The same, in the names on <paramref name="family"/>'s pad.</summary>
    public static string Describe(ExitGesture gesture, PadFamily family)
        => Buttons(gesture, family) is { } buttons ? $"Hold {buttons}" : "Press Esc";

    /// <summary>
    /// Just the buttons, "L3 + R3", in <paramref name="family"/>'s names; null for <see cref="ExitGesture.None"/>.
    /// </summary>
    public static string? Buttons(ExitGesture gesture, PadFamily family) => (gesture, family) switch
    {
        (ExitGesture.StartSelectShoulders, PadFamily.Vendor) => "Options + Create + L1 + R1",
        (ExitGesture.StartSelectShoulders, _) => "Menu + View + LB + RB",
        (ExitGesture.BothSticksClicked, PadFamily.Vendor) => "L3 + R3",
        (ExitGesture.BothSticksClicked, _) => "LS + RS",
        _ => null,
    };
}
