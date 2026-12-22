#if DEBUG
using System;
using System.Threading;
using System.Threading.Tasks;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;

namespace Ripcord_App.Services;

/// <summary>
/// A pairing that always succeeds and talks to nothing, so the "Paired." celebration can be checked without a
/// console. Debug builds only, and only with <c>RIPCORD_REHEARSE_PAIRING=1</c>. Use a throwaway
/// <c>RIPCORD_DATA_DIR</c>: what it saves holds no working credential and will never connect.
/// </summary>
internal sealed class RehearsalRegistrar : IConsoleRegistrar
{
    /// <summary>The rehearsal when asked for, otherwise null, which leaves the real registrar in place.</summary>
    public static IConsoleRegistrar? IfRequested()
        => Environment.GetEnvironmentVariable("RIPCORD_REHEARSE_PAIRING") == "1" ? new RehearsalRegistrar() : null;

    public RegistrarAvailability CheckAvailability(ConsoleFamily family) => new(true, string.Empty);

    public async Task<ConsoleRegistrationResult> RegisterAsync(
        ConsoleRegistration registration, CancellationToken cancellationToken)
    {
        // Long enough to see the pairing step.
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        return new ConsoleRegistrationResult(true, null, new byte[] { 0 });
    }
}
#endif
