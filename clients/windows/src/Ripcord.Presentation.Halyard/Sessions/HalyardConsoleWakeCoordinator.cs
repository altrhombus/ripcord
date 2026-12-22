using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Core.Security;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// Waking a PlayStation console, behind the portable seam. A PS4 wakes on 987 with protocol 00020020 (WAKEUP
/// from 987, SRCH from an ephemeral port), a PS5 on 9302 with 00030010 (both from 9303); the discovery profile
/// carries those. The only caller of <c>PairedConsole.ToPairingRecord</c>.
/// </summary>
public sealed class HalyardConsoleWakeCoordinator : IConsoleWakeCoordinator
{
    private readonly ICredentialProtector _protector;
    private readonly TimeSpan _probeTimeout;
    private readonly HalyardLanEndpoints _endpoints;

    /// <param name="endpoints">Where the probes and the wake go: the LAN unless a test points them at a scripted console.</param>
    public HalyardConsoleWakeCoordinator(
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

        HalyardPairingRecord? record = console.ToPairingRecord(_protector);
        if (record is null || !record.TryGetWakeCredential(out _))
        {
            // No usable pairing record means no wake credential. Connect will fail with its own, clearer message.
            return ConsoleWakeOutcome.Unknown;
        }

        var profile = _endpoints.ForPlatformName(console.Platform);
        var search = new HalyardSearchClient(profile, searchAddress: _endpoints.SearchAddress);
        var wake = new HalyardWakeClient(profile);

        var coordinator = new HalyardWakeCoordinator(
            // Probe from the family's wake-search source port so the exchange matches the vendor's.
            probeAwake: async ct =>
                (await search.ProbeAsync(address, _probeTimeout, ct, profile.WakeSearchSourcePort)
                    .ConfigureAwait(false))?.IsAwake,
            sendWake: ct => wake.WakeAsync(address, record, ct));

        WakeOutcome outcome = await coordinator
            .EnsureAwakeAsync(progress, cancellationToken)
            .ConfigureAwait(false);

        return outcome switch
        {
            WakeOutcome.AlreadyAwake => ConsoleWakeOutcome.AlreadyAwake,
            WakeOutcome.Woke => ConsoleWakeOutcome.Woken,
            WakeOutcome.TimedOut => ConsoleWakeOutcome.TimedOut,

            // NotFound means the console did not answer discovery, which is not proof it is asleep: the caller
            // should still try.
            _ => ConsoleWakeOutcome.Unknown,
        };
    }
}
