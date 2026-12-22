using Ripcord.Protocol.Halyard.Common.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The wake decision logic, driven by fake I/O so no socket is opened. Intervals are tiny so the timed path
/// resolves in milliseconds.
/// </summary>
public class WakeCoordinatorTests
{
    // Named, because one test asserts the arithmetic between them.
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan WakeBudget = TimeSpan.FromMilliseconds(50);

    // The probe repeats its last scripted value once the queue drains, so the sequence holds however many
    // times the coordinator polls.
    private static HalyardWakeCoordinator Build(IReadOnlyList<bool?> script, Action onWake, Action? onProbe = null)
    {
        int i = 0;
        return new(
            probeAwake: _ =>
            {
                onProbe?.Invoke();
                bool? value = script[Math.Min(i, script.Count - 1)];
                i++;
                return Task.FromResult(value);
            },
            sendWake: _ => { onWake(); return Task.CompletedTask; },
            pollInterval: PollInterval,
            wakeBudget: WakeBudget,
            timeProvider: new NoWaitClock());
    }

    /// <summary>
    /// A clock that reports time as having passed without spending any: timers complete as soon as they are
    /// created and the clock jumps forward by the delay asked for. A loop written against a deadline stops after
    /// the right number of polls, so each test is decided by its script and not by the host's speed.
    /// </summary>
    private sealed class NoWaitClock : TimeProvider
    {
        // Mutated only from CreateTimer, which EnsureAwakeAsync reaches one poll at a time.
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // The delay is charged to the clock when requested, so the budget is consumed by the number of polls.
            if (dueTime > TimeSpan.Zero)
            {
                _now += dueTime;
            }

            return new ImmediateTimer(callback, state);
        }

        // Queued, not invoked inline: Task.Delay is still wiring its continuation up when CreateTimer returns.
        private sealed class ImmediateTimer : ITimer
        {
            public ImmediateTimer(TimerCallback callback, object? state)
                => ThreadPool.QueueUserWorkItem(_ => callback(state));

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task AlreadyAwake_SendsNoWake()
    {
        int wakes = 0;
        var c = Build(new bool?[] { true }, () => wakes++);

        WakeOutcome outcome = await c.EnsureAwakeAsync(progress: null, CancellationToken.None);

        Assert.Equal(WakeOutcome.AlreadyAwake, outcome);
        Assert.Equal(0, wakes);
    }

    [Fact]
    public async Task NoReply_IsNotFoundAndSendsNoWake()
    {
        // A console we cannot see must not be woken blind: the address may be wrong, and connect will say so.
        int wakes = 0;
        var c = Build(new bool?[] { null }, () => wakes++);

        WakeOutcome outcome = await c.EnsureAwakeAsync(progress: null, CancellationToken.None);

        Assert.Equal(WakeOutcome.NotFound, outcome);
        Assert.Equal(0, wakes);
    }

    [Fact]
    public async Task Standby_WakesThenReportsAwake()
    {
        // First probe: standby. Then the wake lands and a later poll sees it awake.
        int wakes = 0;
        var c = Build(new bool?[] { false, false, true }, () => wakes++);

        WakeOutcome outcome = await c.EnsureAwakeAsync(progress: null, CancellationToken.None);

        Assert.Equal(WakeOutcome.Woke, outcome);
        Assert.Equal(1, wakes); // one WAKEUP, not one per poll
    }

    [Fact]
    public async Task Standby_ThatNeverWakes_TimesOut()
    {
        int wakes = 0;
        int probes = 0;
        var c = Build(new bool?[] { false },
                      () => wakes++,
                      () => probes++);

        WakeOutcome outcome = await c.EnsureAwakeAsync(progress: null, CancellationToken.None);

        Assert.Equal(WakeOutcome.TimedOut, outcome);
        Assert.Equal(1, wakes);

        // The poll count is exact: one opening probe, then budget/interval of them. This fails if the injected
        // clock is removed.
        Assert.Equal(1 + (int)(WakeBudget / PollInterval), probes);
    }

    [Fact]
    public async Task Standby_ReportsProgressWhileWaking()
    {
        var reports = new List<string>();
        var progress = new Progress<string>(reports.Add);
        var c = Build(new bool?[] { false, true }, () => { });

        // Progress<T> posts callbacks to the captured context; without a sync context they still run, but on
        // the thread pool, so give them a beat to arrive before asserting.
        await c.EnsureAwakeAsync(progress, CancellationToken.None);
        await Task.Delay(50);

        Assert.Contains(reports, r => r.Contains("Waking", StringComparison.OrdinalIgnoreCase));
    }
}
