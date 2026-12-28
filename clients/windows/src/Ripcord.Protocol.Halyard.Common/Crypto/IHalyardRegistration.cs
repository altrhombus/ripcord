namespace Ripcord.Protocol.Halyard.Common.Crypto;

/// <summary>First-time registration seam (obtaining a registration key).</summary>
public interface IHalyardRegistration
{
    /// <summary>
    /// Prepares the route before the caller has finished negotiating. A no-op for the PIN route; the account
    /// route opens its control association here, since the console races to open it once our ACCEPT lands.
    /// </summary>
    Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task<HalyardRegistrationResult> RegisterAsync(HalyardRegistrationRequest request, CancellationToken cancellationToken);
}
