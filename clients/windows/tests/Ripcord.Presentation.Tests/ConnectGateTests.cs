using Ripcord.Presentation.Sessions;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>The connect dwell rule: a warm connect stays silent, and a stage that waits names itself.</summary>
public class ConnectGateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 9, 21, 20, 0, 0, TimeSpan.Zero);

    private static ConnectStage Stage(string headline, ConnectPhase phase = ConnectPhase.Preparing, bool terminal = false)
        => new(headline, "detail", terminal, phase);

    /// <summary>A warm LAN connect: three phases inside the dwell window, none shown.</summary>
    [Fact]
    public void AWarmConnectShowsNothingAtAll()
    {
        var gate = new ConnectGate();

        Assert.Null(gate.Offer(Stage("Preparing video…"), T0));
        Assert.Null(gate.Offer(Stage("Checking credentials…"), T0.AddMilliseconds(120)));
        Assert.Null(gate.Offer(Stage("Connecting to your console…", ConnectPhase.Connecting), T0.AddMilliseconds(300)));

        Assert.Null(gate.Shown);
    }

    /// <summary>A stage that hangs names itself. The flow reports once, so the clock promotes it.</summary>
    [Fact]
    public void AStageThatHangsNamesItself()
    {
        var gate = new ConnectGate();

        Assert.Null(gate.Offer(Stage("Preparing video…"), T0));

        ConnectStage? shown = gate.Tick(T0.AddSeconds(4));

        Assert.NotNull(shown);
        Assert.Equal("Preparing video…", shown!.Headline);
    }

    [Fact]
    public void ATerminalStageIsNeverWithheld()
    {
        var gate = new ConnectGate();

        ConnectStage? shown = gate.Offer(Stage("Video setup failed", terminal: true), T0);

        Assert.NotNull(shown);
        Assert.Equal("Video setup failed", shown!.Headline);
    }

    /// <summary>A wake is announced by a phase change and is not withheld for the dwell.</summary>
    [Fact]
    public void AnEscalationBypassesTheDwell()
    {
        var gate = new ConnectGate();

        gate.Offer(Stage("Preparing video…"), T0);
        gate.Tick(T0.AddSeconds(1));
        Assert.Equal("Preparing video…", gate.Shown!.Headline);

        ConnectStage? shown = gate.Offer(Stage("Waking your PS5…", ConnectPhase.Waking), T0.AddSeconds(1).AddMilliseconds(10));

        Assert.Equal("Waking your PS5…", shown!.Headline);
    }

    /// <summary>Re-reporting the same line inside a phase must not restart its wait.</summary>
    [Fact]
    public void RepeatingTheSameLineDoesNotRestartTheWait()
    {
        var gate = new ConnectGate();

        gate.Offer(Stage("Waking your PS5…", ConnectPhase.Waking), T0);
        gate.Offer(Stage("Waking your PS5…", ConnectPhase.Waking), T0.AddMilliseconds(300));

        ConnectStage? shown = gate.Offer(Stage("Waking your PS5…", ConnectPhase.Waking), T0.AddMilliseconds(610));

        Assert.NotNull(shown);
        Assert.Equal("Waking your PS5…", shown!.Headline);
    }

    /// <summary>A new line inside the same phase starts its own wait.</summary>
    [Fact]
    public void ANewLineInTheSamePhaseStartsItsOwnWait()
    {
        var gate = new ConnectGate();

        gate.Offer(Stage("Preparing video…"), T0);
        gate.Offer(Stage("Checking credentials…"), T0.AddMilliseconds(500));

        Assert.Null(gate.Tick(T0.AddMilliseconds(900)));
        Assert.NotNull(gate.Tick(T0.AddMilliseconds(1200)));
        Assert.Equal("Checking credentials…", gate.Shown!.Headline);
    }

    /// <summary>A line on screen stays until another earns it. A stage still dwelling must not blank it.</summary>
    [Fact]
    public void AShownLineSurvivesAnUnearnedOne()
    {
        var gate = new ConnectGate();

        gate.Offer(Stage("Preparing video…"), T0);
        gate.Tick(T0.AddSeconds(2));

        ConnectStage? shown = gate.Offer(Stage("Checking credentials…"), T0.AddSeconds(2).AddMilliseconds(10));

        Assert.NotNull(shown);
        Assert.Equal("Preparing video…", shown!.Headline);
    }

    [Fact]
    public void ResetClearsTheLastAttempt()
    {
        var gate = new ConnectGate();

        gate.Offer(Stage("Couldn't connect", terminal: true), T0);
        Assert.NotNull(gate.Shown);

        gate.Reset();

        Assert.Null(gate.Shown);
        Assert.Null(gate.Tick(T0.AddSeconds(30)));
    }

    /// <summary>The dwell clears the warm path and stays short enough that nobody starts wondering.</summary>
    [Fact]
    public void TheDwellSitsBetweenAWarmConnectAndHumanPatience()
    {
        Assert.True(ConnectGate.Dwell >= TimeSpan.FromMilliseconds(400));
        Assert.True(ConnectGate.Dwell <= TimeSpan.FromSeconds(1));
    }
}
