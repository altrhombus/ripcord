namespace Ripcord.Protocol.Halyard.Common.Crypto;

/// <summary>
/// The session crypto seam. The v1 session crypto has two independent systems (spec §2, §5):
/// <list type="bullet">
///   <item><description><b>Control plane</b>: a symmetric key derived from the RP-Nonce + companion,
///   encrypting a handful of <c>/sess/ctrl</c> HTTP header fields and the streaminfo config.</description></item>
///   <item><description><b>Stream plane</b>: an ephemeral ECDH exchange (authenticated by the streaminfo
///   <c>handshakeKey</c>) feeding per-direction, per-packet AES-CTR encryption + GMAC.</description></item>
/// </list>
///
/// One stateful instance per session: it holds the control key after <see cref="EstablishControl"/>, the
/// ephemeral private key between <see cref="GenerateEphemeralPublicKey"/> and
/// <see cref="TryEstablishStream"/>, and the per-direction packet keys after that.
/// <see cref="PassthroughHalyardSessionCrypto"/> is the identity implementation, for captures and tests.
/// Values tagged <b>[X]</b> are assumptions, not confirmed findings; never treat an <b>[X]</b> value as settled.
/// </summary>
public interface IHalyardSessionCrypto
{
    // ---- control plane (spec §2) ----

    /// <summary>Derive and store the control-session key from the handshake material.</summary>
    void EstablishControl(in HalyardControlKeyMaterial material);

    bool IsControlEstablished { get; }

    /// <summary>Encrypt one <c>/sess/ctrl</c> field (AES-128-CFB) at its field counter; returns raw ciphertext.</summary>
    byte[] EncryptControlField(ulong counter, ReadOnlySpan<byte> plaintext);

    /// <summary>Decrypt one <c>/sess/ctrl</c> field (AES-128-CFB) at its field counter.</summary>
    byte[] DecryptControlField(ulong counter, ReadOnlySpan<byte> ciphertext);

    /// <summary>Encrypt/decrypt the streaminfo/launchSpec config (AES-128-OFB, symmetric).</summary>
    byte[] CryptStreaminfo(ulong counter, ReadOnlySpan<byte> data);

    // ---- stream key agreement (spec §5.1-5.4) ----

    /// <summary>
    /// Generates the session's ephemeral ECDH public key, keeping the private key for
    /// <see cref="TryEstablishStream"/>. The curve follows <paramref name="protocolVersion"/>: versions
    /// 0x0d–0x11 use P-521 (a 133-byte point), others P-256 (65 bytes).
    /// </summary>
    byte[] GenerateEphemeralPublicKey(int protocolVersion);

    /// <summary>The <c>ecdhSignature</c> for a public key: HMAC-SHA256(handshakeKey, publicKey).</summary>
    byte[] ComputeEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey);

    /// <summary>Verify a peer's <c>ecdhSignature</c> over its public key (constant time).</summary>
    bool VerifyEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature);

    /// <summary>
    /// Completes the stream key agreement: ECDH with the peer's public key, then the per-direction packet
    /// keys from the shared secret and <paramref name="handshakeKey"/>. Returns false if the inputs are
    /// unusable.
    /// </summary>
    bool TryEstablishStream(ReadOnlySpan<byte> peerPublicKey, ReadOnlySpan<byte> handshakeKey);

    bool IsStreamEstablished { get; }

    // ---- per-packet stream crypto (spec §5.5) ----

    /// <summary>
    /// Verifies the 4-byte GMAC over an incoming packet at its keystream offset, then AES-CTR decrypts the
    /// payload in place. Returns false, leaving the packet untouched, if authentication fails.
    /// <paramref name="layout"/> locates the fields.
    /// </summary>
    bool TryOpenPacket(Span<byte> packet, in HalyardPacketLayout layout);

    /// <summary>
    /// AES-CTR encrypts an outgoing packet's payload in place, then writes the 4-byte GMAC tag
    /// (encrypt-then-MAC).
    /// </summary>
    void SealPacket(Span<byte> packet, in HalyardPacketLayout layout);

    /// <summary>
    /// Authenticates an outgoing control DATA packet in place: writes an advancing keystream offset into the
    /// header and the 4-byte GMAC tag over the whole packet. MAC-only: the payload is not encrypted. A no-op
    /// before the stream is established. The console drops unauthenticated control once keys are up
    /// (wire-confirmed).
    /// </summary>
    void SealControlMessage(Span<byte> packet);

    /// <summary>
    /// Authenticates an outgoing loss report (base type 5) in place: writes the advancing keystream offset
    /// (v1: offset 0xb; v2: 19) and the 4-byte GMAC tag (v1: offset 7; v2: 15) over the whole packet. Like
    /// control, the GMAC zeroes both the tag and the keystream-offset field, and nothing is encrypted. Shares
    /// the outgoing keystream-offset counter with <see cref="SealControlMessage"/>. A no-op before the stream
    /// keys are established.
    /// </summary>
    void SealLossReport(Span<byte> packet);

    /// <summary>
    /// Seals an outgoing controller-input packet (base type 6 = state, 1 = history) in place: writes an
    /// advancing keystream offset from the shared outgoing counter (v1: offset 4; v2: 12), AES-CTR encrypts
    /// the payload (from <paramref name="payloadOffset"/>; v1: 0xc, v2: 20), then writes the 4-byte GMAC tag
    /// (v1: offset 8; v2: 16) over the whole packet. Like A/V, and unlike control and loss reports, the GMAC
    /// zeroes only the tag, not the keystream-offset field. A no-op before the stream keys are established.
    /// </summary>
    void SealInputPacket(Span<byte> packet, int payloadOffset);
}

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
