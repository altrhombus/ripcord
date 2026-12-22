namespace Ripcord.Protocol.Halyard.Common.Discovery;

/// <summary>What happened when we tried to make sure a console was awake before connecting.</summary>
public enum WakeOutcome
{
    /// <summary>The console already answered discovery as awake; nothing was sent.</summary>
    AlreadyAwake,

    /// <summary>The console was in standby, we sent a WAKEUP, and it came up.</summary>
    Woke,

    /// <summary>The console was in standby and did not come up within the budget.</summary>
    TimedOut,

    /// <summary>
    /// The console did not answer discovery at all. Not a failure: the caller should still attempt the
    /// connection.
    /// </summary>
    NotFound,
}

/// <summary>
/// Ensures a console is awake before a session connects: probes discovery, and if the console reports
/// standby, sends a LAN <c>WAKEUP</c> and polls until it reports awake. The probe and the wake sender are
/// injected.
/// </summary>
public sealed class HalyardWakeCoordinator(
    Func<CancellationToken, Task<bool?>> probeAwake,
    Func<CancellationToken, Task> sendWake,
    TimeSpan? pollInterval = null,
    TimeSpan? wakeBudget = null,
    TimeProvider? timeProvider = null)
{
    private readonly Func<CancellationToken, Task<bool?>> _probeAwake = probeAwake;
    private readonly Func<CancellationToken, Task> _sendWake = sendWake;

    // The clock the wake budget is measured against; injectable for tests.
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private readonly TimeSpan _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
    private readonly TimeSpan _wakeBudget = wakeBudget ?? TimeSpan.FromSeconds(30);

    /// <summary>
    /// <paramref name="probeAwake"/> returns true (awake), false (standby), or null (no reply). Progress
    /// strings, when a sink is supplied, are user-facing status lines.
    /// </summary>
    public async Task<WakeOutcome> EnsureAwakeAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        bool? awake = await _probeAwake(cancellationToken).ConfigureAwait(false);
        if (awake is null)
        {
            // No wake is sent to a console that does not answer discovery.
            return WakeOutcome.NotFound;
        }

        if (awake.Value)
        {
            return WakeOutcome.AlreadyAwake;
        }

        progress?.Report("Waking your console…");
        await _sendWake(cancellationToken).ConfigureAwait(false);

        // Poll until it reports awake or the budget runs out. One WAKEUP is enough; it is not re-sent.
        var deadline = _time.GetUtcNow() + _wakeBudget;
        while (_time.GetUtcNow() < deadline)
        {
            await Task.Delay(_pollInterval, _time, cancellationToken).ConfigureAwait(false);

            bool? state = await _probeAwake(cancellationToken).ConfigureAwait(false);
            if (state is true)
            {
                return WakeOutcome.Woke;
            }

            // No progress is reported per poll.
        }

        return WakeOutcome.TimedOut;
    }
}
