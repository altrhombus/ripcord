namespace Ripcord.Presentation.Sessions;

/// <summary>
/// Decides when a connect stage is shown, so a fast connect does not flash every stage. A stage's text appears
/// once it has been current for <see cref="Dwell"/>. A terminal stage and a stage that moves to a later
/// <see cref="ConnectPhase"/> are shown at once. Clock-driven: it owns no timer.
/// </summary>
public sealed class ConnectGate
{
    /// <summary>
    /// How long a stage must be the current one before its text is shown. Longer than the phases of a warm LAN
    /// connect.
    /// </summary>
    public static readonly TimeSpan Dwell = TimeSpan.FromMilliseconds(600);

    private ConnectStage? _pending;
    private DateTimeOffset _pendingSince;

    /// <summary>The stage currently on screen. Null until one has earned it.</summary>
    public ConnectStage? Shown { get; private set; }

    /// <summary>
    /// Offer a stage. Returns the stage that should be on screen now, or <see langword="null"/> if none is
    /// shown yet and the caller should leave what it has.
    /// </summary>
    /// <param name="stage">The stage <see cref="ConnectFlow"/> just reported.</param>
    /// <param name="now">Report time, from the caller's injected clock.</param>
    public ConnectStage? Offer(ConnectStage stage, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(stage);

        // A terminal stage is never delayed.
        if (stage.Terminal)
        {
            _pending = null;
            Shown = stage;
            return Shown;
        }

        // Nor is a move to a later phase, such as Preparing to Waking: it announces a long wait.
        if (Shown is { } shown && stage.Phase > shown.Phase)
        {
            _pending = null;
            Shown = stage;
            return Shown;
        }

        // A re-reported stage keeps its original start time.
        if (_pending is null || !SameLine(_pending, stage))
        {
            _pending = stage;
            _pendingSince = now;
        }
        else
        {
            _pending = stage;
        }

        if (now - _pendingSince >= Dwell)
        {
            Shown = _pending;
            _pending = null;
        }

        return Shown;
    }

    /// <summary>
    /// Let time pass without a new stage. Call it periodically: a phase that hangs reports once, and only this
    /// promotes it to the screen.
    /// </summary>
    /// <param name="now">Current time, from the caller's injected clock.</param>
    /// <returns>The stage that should be on screen now.</returns>
    public ConnectStage? Tick(DateTimeOffset now)
    {
        if (_pending is { } pending && now - _pendingSince >= Dwell)
        {
            Shown = pending;
            _pending = null;
        }

        return Shown;
    }

    /// <summary>Forget everything. Call it before a new connect.</summary>
    public void Reset()
    {
        _pending = null;
        Shown = null;
        _pendingSince = default;
    }

    /// <summary>Whether two stages read the same. By value: the flow builds a new record for every report.</summary>
    private static bool SameLine(ConnectStage a, ConnectStage b)
        => a.Headline == b.Headline && a.Detail == b.Detail && a.Phase == b.Phase;
}
