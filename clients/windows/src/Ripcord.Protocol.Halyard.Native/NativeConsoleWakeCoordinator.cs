using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Core.Security;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// The LAN wake on the Rust engine: probe, and if the console rests, send the engine's WAKEUP and poll until
/// it is up. The orchestration is the managed <see cref="HalyardWakeCoordinator"/>'s, unchanged, so the
/// budget, the poll interval and the outcomes are the same as the managed <c>HalyardConsoleWakeCoordinator</c>'s;
/// what the engine supplies is every byte on the wire. The pairing record still comes from the dotnet client's
/// credential store.
/// </summary>
public sealed class NativeConsoleWakeCoordinator : IConsoleWakeCoordinator
{
    private readonly ICredentialProtector _protector;
    private readonly TimeSpan _probeTimeout;
    private readonly HalyardLanEndpoints _endpoints;

    /// <param name="endpoints">Where the probes and the wake go: the LAN unless a test points them at a scripted console.</param>
    public NativeConsoleWakeCoordinator(
        ICredentialProtector? protector = null, TimeSpan? probeTimeout = null, HalyardLanEndpoints? endpoints = null)
    {
        _protector = protector ?? CredentialProtection.ForCurrentPlatform();
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(1);
        _endpoints = endpoints ?? HalyardLanEndpoints.Lan;
    }

    public async Task<ConsoleWakeOutcome> EnsureAwakeAsync(
        PairedConsole console,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);
        if (!IPAddress.TryParse(console.Host, out IPAddress? address))
        {
            return ConsoleWakeOutcome.Unknown;
        }

        HalyardDiscoveryProfile profile = _endpoints.ForPlatformName(console.Platform);
        HalyardPairingRecord? record = console.ToPairingRecord(_protector);
        if (record is null || NativeDiscoveryCodec.Instance.BuildWake(profile, record) is null)
        {
            // No wake credential: connect will say why far more clearly than a wake could.
            return ConsoleWakeOutcome.Unknown;
        }

        var search = new HalyardSearchClient(profile, NativeDiscoveryCodec.Instance, _endpoints.SearchAddress);
        var wake = new HalyardWakeClient(profile, NativeDiscoveryCodec.Instance);
        var coordinator = new HalyardWakeCoordinator(
            probeAwake: async ct =>
                (await search.ProbeAsync(address, _probeTimeout, ct, profile.WakeSearchSourcePort)
                    .ConfigureAwait(false))?.IsAwake,
            sendWake: ct => wake.WakeAsync(address, record, ct));

        WakeOutcome outcome = await coordinator.EnsureAwakeAsync(progress, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            WakeOutcome.AlreadyAwake => ConsoleWakeOutcome.AlreadyAwake,
            WakeOutcome.Woke => ConsoleWakeOutcome.Woken,
            WakeOutcome.TimedOut => ConsoleWakeOutcome.TimedOut,
            // Not found is not proof of rest: the caller should still try to connect.
            _ => ConsoleWakeOutcome.Unknown,
        };
    }
}
