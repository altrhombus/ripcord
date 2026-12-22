namespace Ripcord.Core.Sessions;

/// <summary>
/// One report-window observation of the link. <paramref name="ObservedUnits"/> is required, not defaulted: a
/// loss ratio is not actionable without the count it was computed from.
/// </summary>
/// <param name="RoundTripTimeMs">Measured RTT in milliseconds, fractional: a wired link is well under 1 ms.</param>
public sealed record NetworkSample(
    double RoundTripTimeMs,
    double PacketLossRatio,
    int JitterMs,
    long ObservedUnits);

public enum PowerSource
{
    Battery,
    ExternalPower,
}

/// <param name="ThermalThrottling">
/// True only when the host reports genuine thermal throttling. Windows exposes no reliable public API for this,
/// so a real implementation may never set it; see <c>WindowsPowerThermalMonitor</c>.
/// </param>
/// <param name="EnergySaverActive">
/// True when the OS energy saver / battery saver is on. Explicit user intent: treat it as at least as strong a
/// reason to reduce quality as thermal state.
/// </param>
/// <param name="BatteryCritical">True when the host reports a critical battery level.</param>
public sealed record PowerState(
    PowerSource Source,
    int? BatteryPercent,
    bool ThermalThrottling,
    bool EnergySaverActive = false,
    bool BatteryCritical = false);

public sealed record BitrateDecision(int BitrateKbps, int Width, int Height, int Fps);

/// <summary>
/// In Core, not per-protocol, so the same adaptive-bitrate and thermal-aware logic serves both console
/// families' sessions. Also the shared signal source for <see cref="Ripcord.Core.Sessions.IStreamingSession"/>'s
/// upscale-mode selection, so quality and upscale mode are chosen jointly.
/// </summary>
public interface IBandwidthController
{
    /// <summary>Plain-language reason for the most recent quality decision, for tracing and display.</summary>
    string LastDecisionReason { get; }

    void ReportNetworkSample(NetworkSample sample);

    void ReportThermalPowerState(PowerState state);

    BitrateDecision RecommendBitrate();
}
