using Ripcord.Core.Input;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The input-mode hysteresis and its asymmetry.
/// </summary>
public class InputModeTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 8, 6, 12, 0, 0, TimeSpan.Zero);

    private static InputModeTracker Tracker(InputMode initial = InputMode.Pointer)
        => new(initial, switchAwayDwell: TimeSpan.FromMilliseconds(700));

    [Fact]
    public void SwitchingToControllerIsImmediate()
    {
        // A button press switches to Controller at once.
        InputModeTracker tracker = Tracker();

        tracker.ReportControllerActivity(T0);

        Assert.Equal(InputMode.Controller, tracker.Mode);
    }

    [Fact]
    public void SwitchingAwayFromControllerNeedsTheDwell()
    {
        // A knocked pad or a bumped mouse must not strip the prompts off a session played with a controller.
        InputModeTracker tracker = Tracker(InputMode.Controller);

        tracker.ReportPointerActivity(T0);
        Assert.Equal(InputMode.Controller, tracker.Mode);

        tracker.ReportPointerActivity(T0.AddMilliseconds(400));
        Assert.Equal(InputMode.Controller, tracker.Mode);

        tracker.ReportPointerActivity(T0.AddMilliseconds(700));
        Assert.Equal(InputMode.Pointer, tracker.Mode);
    }

    [Fact]
    public void AControllerSignalDuringTheDwellCancelsIt()
    {
        // Pad input in between is evidence the user is still on the pad, and cancels the pending switch.
        InputModeTracker tracker = Tracker(InputMode.Controller);

        tracker.ReportPointerActivity(T0);
        tracker.ReportControllerActivity(T0.AddMilliseconds(300));
        tracker.ReportPointerActivity(T0.AddMilliseconds(800));

        Assert.Equal(InputMode.Controller, tracker.Mode);
    }

    [Fact]
    public void ADifferentSignalDuringTheDwellRestartsIt()
    {
        // Two different desk signals are not cumulative evidence for either one.
        InputModeTracker tracker = Tracker(InputMode.Controller);

        tracker.ReportPointerActivity(T0);
        tracker.ReportKeyboardActivity(T0.AddMilliseconds(600));
        Assert.Equal(InputMode.Controller, tracker.Mode);

        tracker.ReportKeyboardActivity(T0.AddMilliseconds(1000));
        Assert.Equal(InputMode.Controller, tracker.Mode);

        tracker.ReportKeyboardActivity(T0.AddMilliseconds(1300));
        Assert.Equal(InputMode.Keyboard, tracker.Mode);
    }

    [Fact]
    public void SwitchingBetweenDeskModesIsImmediate()
    {
        // The dwell protects a controller session only. Between keyboard, pointer and touch the switch is
        // immediate.
        InputModeTracker tracker = Tracker(InputMode.Pointer);

        tracker.ReportKeyboardActivity(T0);
        Assert.Equal(InputMode.Keyboard, tracker.Mode);

        tracker.ReportTouchActivity(T0.AddMilliseconds(10));
        Assert.Equal(InputMode.Touch, tracker.Mode);

        tracker.ReportPointerActivity(T0.AddMilliseconds(20));
        Assert.Equal(InputMode.Pointer, tracker.Mode);
    }

    [Fact]
    public void ModeChanged_FiresOnlyOnRealChanges()
    {
        // The event fires per change, not per signal: a hint bar redraws on it.
        InputModeTracker tracker = Tracker();
        List<InputMode> observed = [];
        tracker.ModeChanged += observed.Add;

        tracker.ReportPointerActivity(T0);
        tracker.ReportPointerActivity(T0.AddMilliseconds(10));
        tracker.ReportControllerActivity(T0.AddMilliseconds(20));
        tracker.ReportControllerActivity(T0.AddMilliseconds(30));

        Assert.Equal([InputMode.Controller], observed);
    }

    [Fact]
    public void RepeatedControllerActivityDoesNotStrandAPendingSwitch()
    {
        // A pending switch does not survive a return to the current mode.
        InputModeTracker tracker = Tracker(InputMode.Controller);

        tracker.ReportPointerActivity(T0);
        tracker.ReportControllerActivity(T0.AddMilliseconds(100));

        for (int ms = 200; ms <= 2000; ms += 100)
        {
            tracker.ReportControllerActivity(T0.AddMilliseconds(ms));
        }

        Assert.Equal(InputMode.Controller, tracker.Mode);
    }
}
