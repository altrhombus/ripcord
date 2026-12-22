using Ripcord.Core.Sessions;

namespace Ripcord.Presentation.Sessions;

/// <summary>
/// One tick's worth of facts from the session controller and the power monitor. Plain data, passed in as a
/// parameter.
/// </summary>
/// <param name="HasSession">False before the controller exists. Not to be inferred from zeroed statistics.</param>
public sealed record SessionTelemetry(
    bool HasSession,
    SessionStatistics Statistics,
    BitrateDecision? RecommendedQuality = null,
    string QualityReason = "",
    double MillisecondsSinceConnect = 0,
    double? MillisecondsSinceLastFrame = null,
    PowerState? Power = null)
{
    /// <summary>Nothing connected yet.</summary>
    public static SessionTelemetry None { get; } =
        new(HasSession: false, Statistics: new SessionStatistics(0, 0, 0, 0, 0));
}
