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

/// <summary>
/// The registration body cipher (spec §2.0, confidence <b>[V]</b>). The client puts a fresh random context
/// at the head of the request body, and a single transport key <c>K</c> protects both directions:
/// <c>K = registrationTable[context[selectorOffset] &amp; 0x1f]</c> with the passcode folded (big-endian) into
/// its last 4 bytes. Both the request field and the response then use the §2.1 field cipher (AES-128-CFB,
/// context key <c>B_eq_1</c>, counter 0) with one shared <c>material</c>.
///
/// <para>Implemented by <see cref="V1.HalyardRegistrationCipher"/> over a
/// <see cref="V1.HalyardRegistrationSecrets"/>; with no interop constants resolved the cipher is
/// <see cref="UnavailableRegistrationCipher"/>.</para>
/// </summary>
public interface IHalyardRegistrationCipher
{
    /// <summary>Whether the real transform is available (false on <see cref="UnavailableRegistrationCipher"/>).</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Builds a registration request body for <paramref name="passcode"/> and the field plaintext
    /// (<c>Client-Type</c>/<c>Np-AccountId</c>): generates a random context and material, derives the key,
    /// scatters the wrapped material and encrypts the field. Returns the body to POST plus the state
    /// <see cref="DecryptResponse"/> needs.
    /// </summary>
    HalyardRegistrationExchange BuildRequest(string passcode, ReadOnlySpan<byte> fieldPlaintext);

    /// <summary>
    /// Builds an account ("web"/no-PIN) registration request. Like <see cref="BuildRequest"/> but the transport
    /// key is <c>seed XOR registrationTable[selector]</c>, where the 16-byte <paramref name="seed"/> is the
    /// console-delivered value recovered from <c>customData1</c> (see
    /// <see cref="Crypto.V1.HalyardAccountSeedDelivery"/>).
    /// </summary>
    HalyardRegistrationExchange BuildAccountRequest(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> fieldPlaintext);

    /// <summary>Decrypts the console's response body into the raw pairing-record bytes for a given exchange.</summary>
    byte[] DecryptResponse(HalyardRegistrationExchange exchange, ReadOnlySpan<byte> responseBody);
}

/// <summary>
/// The in-flight state of one registration exchange: the request body to send, plus the (context, material,
/// passcode) the response decrypt needs.
/// </summary>
public sealed class HalyardRegistrationExchange
{
    public required byte[] RequestBody { get; init; }
    internal byte[] Context { get; init; } = [];
    internal byte[] Material { get; init; } = [];
    internal string Passcode { get; init; } = "";

    /// <summary>The account ("web"/no-PIN) route's 16-byte registration seed; empty for the PIN route. When
    /// present, the transport key is <c>seed XOR registrationTable[selector]</c>. See
    /// <see cref="Crypto.V1.HalyardAccountSeedDelivery"/>.</summary>
    internal byte[] Seed { get; init; } = [];
}

/// <summary>The registration cipher used when no interop constants resolve (for example a build made with
/// <c>-p:BundleInteropConstants=false</c>): reports unavailable and throws from every operation.</summary>
public sealed class UnavailableRegistrationCipher : IHalyardRegistrationCipher
{
    public bool IsAvailable => false;

    public HalyardRegistrationExchange BuildRequest(string passcode, ReadOnlySpan<byte> fieldPlaintext)
        => throw new NotSupportedException("Registration cipher is not available (the captures-folder tables are not injected).");

    public HalyardRegistrationExchange BuildAccountRequest(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> fieldPlaintext)
        => throw new NotSupportedException("Registration cipher is not available (the captures-folder tables are not injected).");

    public byte[] DecryptResponse(HalyardRegistrationExchange exchange, ReadOnlySpan<byte> responseBody)
        => throw new NotSupportedException("Registration cipher is not available (the captures-folder tables are not injected).");
}
