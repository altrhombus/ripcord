using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Sessions;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// The check after a console ends the stream: asked on a short schedule, every answer reported, stopping once
/// the console says it is resting. Time is the test's: no real delays.
/// </summary>
public class ConsoleEndCheckTests
{
    private static readonly PairedConsole Console =
        new(Id: "c", Name: "PlayStation 5", Host: "10.0.0.5", Platform: "Ps5", CredentialBlob: "");

    private sealed class ScriptedProbe(params bool?[] answers) : IConsoleReachabilityProbe
    {
        private int _next;

        public int Asked { get; private set; }

        public Func<Exception>? Throws { get; init; }

        public Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken)
        {
            Asked++;
            if (Throws is { } fail)
            {
                throw fail();
            }

            bool? answer = answers[Math.Min(_next, answers.Length - 1)];
            _next++;
            return Task.FromResult(answer);
        }
    }

    private static Task NoWait(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    [Fact]
    public async Task AConsoleOnItsWayToRest_IsFollowedUntilItRests()
    {
        // Awake for a few seconds after "Server shutting down", then resting: the screen must end on rest.
        var probe = new ScriptedProbe(true, true, false, true);
        var seen = new List<bool?>();

        await ConsoleEndCheck.WatchAsync(probe, Console, seen.Add, CancellationToken.None, NoWait);

        Assert.Equal([true, true, false], seen);
        Assert.Equal(3, probe.Asked);
    }

    [Fact]
    public async Task AConsoleThatStaysAwake_IsAskedOnTheWholeScheduleThenLeftAlone()
    {
        var probe = new ScriptedProbe(true);
        var seen = new List<bool?>();

        await ConsoleEndCheck.WatchAsync(probe, Console, seen.Add, CancellationToken.None, NoWait);

        Assert.Equal(ConsoleEndCheck.Schedule.Count, probe.Asked);
        Assert.All(seen, a => Assert.True(a));
    }

    [Fact]
    public async Task TheScheduleIsKeptFromTheEndOfTheStream()
    {
        var waits = new List<TimeSpan>();
        Task Record(TimeSpan d, CancellationToken _)
        {
            waits.Add(d);
            return Task.CompletedTask;
        }

        await ConsoleEndCheck.WatchAsync(new ScriptedProbe(true), Console, _ => { }, CancellationToken.None, Record);

        TimeSpan total = TimeSpan.Zero;
        Assert.Equal(ConsoleEndCheck.Schedule, waits.Select(w => total += w).ToList());
    }

    [Fact]
    public async Task AProbeThatFails_CountsAsSilence()
    {
        var probe = new ScriptedProbe(true) { Throws = () => new InvalidOperationException("socket") };
        var seen = new List<bool?>();

        await ConsoleEndCheck.WatchAsync(probe, Console, seen.Add, CancellationToken.None, NoWait);

        Assert.NotEmpty(seen);
        Assert.All(seen, a => Assert.Null(a));
    }

    [Fact]
    public async Task Cancelled_ItReportsNothingAndDoesNotThrow()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var seen = new List<bool?>();

        await ConsoleEndCheck.WatchAsync(new ScriptedProbe(true), Console, seen.Add, cts.Token);

        Assert.Empty(seen);
    }

    [Theory]
    [InlineData("10.0.0.5", true, true)]
    [InlineData("10.0.0.5", false, false)]
    [InlineData("", true, false)]
    public void TheConsoleCanBeAsked_OnlyAtAnAddressOnThisNetwork(string host, bool onThisNetwork, bool expected)
    {
        var console = new PairedConsole("id", "PlayStation 5", host, "Ps5", string.Empty);

        Assert.Equal(expected, ConsoleEndCheck.CanAsk(console, _ => onThisNetwork));
    }

    [Fact]
    public void WithNoNetworkCheck_AnyAddressCanBeAsked()
        => Assert.True(ConsoleEndCheck.CanAsk(new PairedConsole("id", "PlayStation 5", "10.0.0.5", "Ps5", string.Empty), null));
}
