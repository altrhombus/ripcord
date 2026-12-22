namespace Ripcord.Presentation.Sessions;

/// <summary>
/// How one instrument reading stands against its own threshold. Not
/// <see cref="Ripcord.Core.Sessions.StreamHealthLevel"/>, which is a verdict about the whole stream.
/// </summary>
public enum MetricSeverity
{
    /// <summary>Inside its threshold. Draws neutral.</summary>
    Normal,

    /// <summary>Past the warn threshold.</summary>
    Warning,

    /// <summary>Past the bad threshold, where one exists.</summary>
    Critical,
}

/// <summary>
/// Where one sparkline's axis sits: what value is at the top, and where its threshold rule is drawn. The
/// stroke takes its colour from <see cref="MetricSeverity"/>, never a fixed colour per metric. Scales are
/// fixed, never auto-scaled.
/// </summary>
/// <param name="FullScale">The value at the top of the plot. Never derived from the samples.</param>
/// <param name="WarnFraction">
/// Where to draw the threshold rule, 0 at the bottom and 1 at the top; null when the metric has no threshold
/// to draw. 1 is the common case: loss and latency are scaled so that full scale is the warn threshold.
/// </param>
public sealed record MetricPlot(double FullScale, double? WarnFraction);
