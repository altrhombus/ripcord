namespace Ripcord.Presentation.Sessions;

using Ripcord.Core.Sessions;

/// <summary>
/// Hysteresis over <see cref="StreamHealthAssessor"/>'s verdict: decides whether the health notice shows over
/// the game. Critical raises faster than Warning, and clearing must stay slower than either rise or a
/// flapping stream blinks the notice. Clock-driven: it owns no timer.
/// </summary>
public sealed class HealthAlertGate
{
    /// <summary>How long a <see cref="StreamHealthLevel.Warning"/> must persist before the notice is raised.</summary>
    public static readonly TimeSpan RaiseAfterWarning = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a <see cref="StreamHealthLevel.Critical"/> must persist. Additive to the assessor's own stall
    /// grace.
    /// </summary>
    public static readonly TimeSpan RaiseAfterCritical = TimeSpan.FromSeconds(2);

    /// <summary>How long the stream must stay well before the notice clears. Longer than either rise window.</summary>
    public static readonly TimeSpan ClearAfter = TimeSpan.FromSeconds(6);

    /// <summary>When the current run of "unwell" or "well" began. Null until the first sample.</summary>
    private DateTimeOffset? _runStartedAt;

    /// <summary>Whether the run in progress is an unwell one. Meaningless while <see cref="_runStartedAt"/> is null.</summary>
    private bool _runIsUnwell;

    /// <summary>Whether the notice is currently showing.</summary>
    public bool IsRaised { get; private set; }

    /// <summary>Feed one verdict. Returns <see cref="IsRaised"/> after the update.</summary>
    /// <param name="level">The assessor's current verdict.</param>
    /// <param name="now">Sample time, from the caller's injected clock.</param>
    public bool Update(StreamHealthLevel level, DateTimeOffset now)
    {
        // Info never raises the notice.
        bool unwell = level is StreamHealthLevel.Warning or StreamHealthLevel.Critical;

        if (_runStartedAt is null || _runIsUnwell != unwell)
        {
            _runStartedAt = now;
            _runIsUnwell = unwell;
        }

        TimeSpan held = now - _runStartedAt.Value;

        if (unwell)
        {
            // A run that escalates from Warning to Critical keeps its start time.
            TimeSpan required = level == StreamHealthLevel.Critical ? RaiseAfterCritical : RaiseAfterWarning;
            if (held >= required)
            {
                IsRaised = true;
            }
        }
        else if (IsRaised && held >= ClearAfter)
        {
            IsRaised = false;
        }

        return IsRaised;
    }

    /// <summary>Forget everything. Call it for a new session.</summary>
    public void Reset()
    {
        _runStartedAt = null;
        _runIsUnwell = false;
        IsRaised = false;
    }
}
