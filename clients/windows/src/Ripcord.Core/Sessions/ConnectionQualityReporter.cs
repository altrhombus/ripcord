namespace Ripcord.Core.Sessions;

/// <summary>What to send the console in a connection-quality report.</summary>
/// <param name="TargetBitrateKbps">The bitrate we would like it to encode at.</param>
/// <param name="RoundTripTimeMs">Our measured RTT, fractional milliseconds.</param>
/// <param name="LossPercent">Our measured A/V unit loss, 0..100.</param>
public readonly record struct ConnectionQualityReport(
    int TargetBitrateKbps,
    double RoundTripTimeMs,
    double LossPercent);

/// <summary>
/// Decides when to tell the console about our link, and what to say. A change in what we want goes out
/// promptly; unchanged state gets only a periodic refresh. Pure and clock-injected.
/// </summary>
public sealed class ConnectionQualityReporter(TimeSpan? refreshInterval = null, TimeSpan? minimumSpacing = null)
{
    /// <summary>Resend unchanged state at least this often.</summary>
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(2);

    /// <summary>Floor on the gap between any two reports, including change-driven ones.</summary>
    public static readonly TimeSpan DefaultMinimumSpacing = TimeSpan.FromMilliseconds(500);

    /// <summary>Relative change in target bitrate treated as significant.</summary>
    public const double SignificantBitrateChange = 0.05;

    private readonly TimeSpan _refresh = refreshInterval ?? DefaultRefreshInterval;
    private readonly TimeSpan _minSpacing = minimumSpacing ?? DefaultMinimumSpacing;

    private DateTimeOffset _lastSent;
    private int _lastTargetKbps;
    private bool _haveSent;

    /// <summary>How many reports this instance has emitted. For diagnostics.</summary>
    public int ReportsSent { get; private set; }

    /// <summary>Returns the report to send now, or null to stay quiet. Call on every statistics sample.</summary>
    public ConnectionQualityReport? Next(
        int targetBitrateKbps,
        double roundTripTimeMs,
        double lossPercent,
        DateTimeOffset now)
    {
        if (targetBitrateKbps <= 0)
        {
            return null; // nothing meaningful to ask for yet
        }

        // The first report goes out immediately.
        if (!_haveSent)
        {
            return Emit(targetBitrateKbps, roundTripTimeMs, lossPercent, now);
        }

        if (now - _lastSent < _minSpacing)
        {
            return null;
        }

        bool targetChanged = IsSignificantChange(_lastTargetKbps, targetBitrateKbps);
        bool refreshDue = now - _lastSent >= _refresh;

        return targetChanged || refreshDue
            ? Emit(targetBitrateKbps, roundTripTimeMs, lossPercent, now)
            : null;
    }

    /// <summary>Whether the target moved enough to be a decision and not noise.</summary>
    public static bool IsSignificantChange(int previousKbps, int currentKbps)
    {
        if (previousKbps <= 0)
        {
            return true;
        }

        double delta = Math.Abs(currentKbps - previousKbps) / (double)previousKbps;
        return delta >= SignificantBitrateChange;
    }

    private ConnectionQualityReport Emit(int targetKbps, double rttMs, double lossPercent, DateTimeOffset now)
    {
        _lastSent = now;
        _lastTargetKbps = targetKbps;
        _haveSent = true;
        ReportsSent++;

        // Clamp loss to a sane percentage.
        return new ConnectionQualityReport(
            targetKbps,
            Math.Max(0, rttMs),
            Math.Clamp(lossPercent, 0, 100));
    }
}
