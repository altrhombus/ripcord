using Ripcord.Core.Sessions;

namespace Ripcord.Core.Power;

/// <summary>
/// Reports the host's power source, battery level, and thermal pressure. This is the signal that
/// <see cref="IBandwidthController.ReportThermalPowerState"/> accepts.
/// </summary>
public interface IPowerThermalMonitor : IDisposable
{
    /// <summary>The current power/thermal state. Cheap to read; implementations cache and poll.</summary>
    PowerState Current { get; }

    /// <summary>Raised when the state changes materially (source switch, threshold crossing, throttle onset).</summary>
    event Action<PowerState>? Changed;
}

/// <summary>
/// A monitor that always reports external power and no throttling, for hosts without a real implementation
/// and for tests.
/// </summary>
public sealed class UnknownPowerThermalMonitor : IPowerThermalMonitor
{
    public PowerState Current { get; } = new(PowerSource.ExternalPower, null, ThermalThrottling: false);

    /// <summary>Never raised: this monitor's state is constant.</summary>
    public event Action<PowerState>? Changed
    {
        add { }
        remove { }
    }

    public void Dispose()
    {
    }
}
