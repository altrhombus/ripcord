using Ripcord.Core.Input;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Gamepad navigation timing, driven by a clock the test owns: focus moves once per press, repeats while
/// held, a held button fires once, and a resting stick moves nothing.
/// </summary>
public class NavIntentReaderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 8, 6, 12, 0, 0, TimeSpan.Zero);

    private static ControllerStateFrame Frame(
        ControllerButtons buttons = ControllerButtons.None,
        float stickX = 0,
        float stickY = 0)
        => new() { Buttons = buttons, LeftStickX = stickX, LeftStickY = stickY };

    // ---- directions ----------------------------------------------------------------------------

    [Fact]
    public void ACentredStickAsksForNothing()
        => Assert.Equal(NavIntent.None, new NavIntentReader().Read(Frame(), T0));

    [Theory]
    [InlineData(ControllerButtons.DPadUp, NavDirection.Up)]
    [InlineData(ControllerButtons.DPadDown, NavDirection.Down)]
    [InlineData(ControllerButtons.DPadLeft, NavDirection.Left)]
    [InlineData(ControllerButtons.DPadRight, NavDirection.Right)]
    public void TheDPadMovesImmediately(ControllerButtons button, NavDirection expected)
        => Assert.Equal(expected, new NavIntentReader().Read(Frame(button), T0).Direction);

    [Fact]
    public void AStickInsideTheDeadzoneIsIgnored()
    {
        // A stick resting slightly off-centre must not move focus.
        var reader = new NavIntentReader { StickDeadzone = 0.5 };

        Assert.Equal(NavDirection.None, reader.Read(Frame(stickY: 0.49f), T0).Direction);
        Assert.Equal(NavDirection.Up, reader.Read(Frame(stickY: 0.51f), T0).Direction);
    }

    [Fact]
    public void TheDeadzoneIsSettableWhileRunning()
    {
        // A user setting: a change applies at once, not on restart.
        var reader = new NavIntentReader { StickDeadzone = 0.8 };
        Assert.Equal(NavDirection.None, reader.Read(Frame(stickY: 0.6f), T0).Direction);

        reader.StickDeadzone = 0.5;
        Assert.Equal(NavDirection.Up, reader.Read(Frame(stickY: 0.6f), T0).Direction);
    }

    // ---- auto-repeat ---------------------------------------------------------------------------

    [Fact]
    public void AHeldDirectionIsSilentUntilTheDelayElapses()
    {
        // The initial pause stops one intended step becoming two: a pad is polled far faster than a person
        // can tap.
        var reader = new NavIntentReader(
            repeatDelay: TimeSpan.FromMilliseconds(400), repeatInterval: TimeSpan.FromMilliseconds(120));

        Assert.Equal(NavDirection.Down, reader.Read(Frame(ControllerButtons.DPadDown), T0).Direction);

        foreach (int ms in new[] { 16, 100, 250, 399 })
        {
            Assert.Equal(
                NavDirection.None,
                reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(ms)).Direction);
        }

        Assert.Equal(
            NavDirection.Down,
            reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(400)).Direction);
    }

    [Fact]
    public void AfterTheDelayItRepeatsAtTheInterval()
    {
        var reader = new NavIntentReader(
            repeatDelay: TimeSpan.FromMilliseconds(400), repeatInterval: TimeSpan.FromMilliseconds(120));

        reader.Read(Frame(ControllerButtons.DPadDown), T0);
        reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(400));

        // Between ticks: nothing, though the pad reports the direction on every frame.
        Assert.Equal(
            NavDirection.None,
            reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(500)).Direction);

        Assert.Equal(
            NavDirection.Down,
            reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(520)).Direction);
    }

    [Fact]
    public void ChangingDirectionMovesAtOnceAndRestartsTheDelay()
    {
        // A new direction moves at once and does not inherit the old direction's repeat cadence.
        var reader = new NavIntentReader(
            repeatDelay: TimeSpan.FromMilliseconds(400), repeatInterval: TimeSpan.FromMilliseconds(120));

        reader.Read(Frame(ControllerButtons.DPadDown), T0);
        reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(400));

        Assert.Equal(
            NavDirection.Right,
            reader.Read(Frame(ControllerButtons.DPadRight), T0.AddMilliseconds(410)).Direction);

        Assert.Equal(
            NavDirection.None,
            reader.Read(Frame(ControllerButtons.DPadRight), T0.AddMilliseconds(700)).Direction);
    }

    [Fact]
    public void ReleasingAndPressingAgainMovesImmediately()
    {
        var reader = new NavIntentReader();

        reader.Read(Frame(ControllerButtons.DPadDown), T0);
        reader.Read(Frame(), T0.AddMilliseconds(50));

        Assert.Equal(
            NavDirection.Down,
            reader.Read(Frame(ControllerButtons.DPadDown), T0.AddMilliseconds(100)).Direction);
    }

    // ---- button edges --------------------------------------------------------------------------

    [Fact]
    public void AcceptFiresOnceNotForAsLongAsItIsHeld()
    {
        // Frames are absolute state, so a held button is in every one. Only the rising edge acts.
        var reader = new NavIntentReader();

        Assert.True(reader.Read(Frame(ControllerButtons.South), T0).Accept);
        Assert.False(reader.Read(Frame(ControllerButtons.South), T0.AddMilliseconds(16)).Accept);
        Assert.False(reader.Read(Frame(ControllerButtons.South), T0.AddSeconds(5)).Accept);

        reader.Read(Frame(), T0.AddSeconds(6));
        Assert.True(reader.Read(Frame(ControllerButtons.South), T0.AddSeconds(7)).Accept);
    }

    [Fact]
    public void AcceptAndBackAreIndependent()
    {
        var reader = new NavIntentReader();
        NavIntent intent = reader.Read(Frame(ControllerButtons.South | ControllerButtons.East), T0);

        Assert.True(intent.Accept);
        Assert.True(intent.Back);
    }

    [Theory]
    [InlineData(ControllerButtons.North)]
    [InlineData(ControllerButtons.Start)]
    public void YAndMenuBothOpenTheContextMenu(ControllerButtons button)
    {
        // Menu opens the context menu, as Y does.
        var reader = new NavIntentReader();

        Assert.True(reader.Read(Frame(button), T0).Context);
        Assert.False(reader.Read(Frame(button), T0.AddMilliseconds(500)).Context);
    }

    // ---- reset ---------------------------------------------------------------------------------

    [Fact]
    public void Reset_SwallowsTheInFlightPress()
    {
        // After the pad is handed to a stream or a modal and taken back, buttons still held do not read as a
        // fresh press.
        var reader = new NavIntentReader();
        ControllerStateFrame held = Frame(ControllerButtons.South);

        reader.Reset(held);

        Assert.False(reader.Read(held, T0).Accept);
        Assert.True(reader.Read(Frame(), T0.AddMilliseconds(16)).IsEmpty);
        Assert.True(reader.Read(held, T0.AddMilliseconds(32)).Accept);
    }

    [Fact]
    public void Reset_ForgetsAHeldDirection()
    {
        // A direction still held on return moves at once, not after a repeat interval started earlier.
        var reader = new NavIntentReader();
        ControllerStateFrame down = Frame(ControllerButtons.DPadDown);

        reader.Read(down, T0);
        reader.Reset(down);

        Assert.Equal(NavDirection.Down, reader.Read(down, T0.AddMilliseconds(16)).Direction);
    }

    [Fact]
    public void Reset_ToZeroWouldHaveBeenWrong_WhichIsWhyItTakesAFrame()
    {
        // Reset takes the current frame: clearing to "nothing held" would make buttons still down look like
        // a new press.
        var reader = new NavIntentReader();
        reader.Reset(Frame(ControllerButtons.South));

        Assert.False(reader.Read(Frame(ControllerButtons.South), T0).Accept);
    }
}
