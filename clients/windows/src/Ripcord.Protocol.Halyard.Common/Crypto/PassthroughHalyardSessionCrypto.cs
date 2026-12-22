namespace Ripcord.Protocol.Halyard.Common.Crypto;

/// <summary>
/// Identity implementation of the crypto seam: no key agreement, no encryption, no real tag. For running
/// the connect pipeline against plaintext fixtures; a real console rejects it.
/// </summary>
public sealed class PassthroughHalyardSessionCrypto : IHalyardSessionCrypto
{
    public bool IsControlEstablished { get; private set; }
    public bool IsStreamEstablished { get; private set; }

    public void EstablishControl(in HalyardControlKeyMaterial material) => IsControlEstablished = true;

    public byte[] EncryptControlField(ulong counter, ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

    public byte[] DecryptControlField(ulong counter, ReadOnlySpan<byte> ciphertext) => ciphertext.ToArray();

    public byte[] CryptStreaminfo(ulong counter, ReadOnlySpan<byte> data) => data.ToArray();

    public byte[] GenerateEphemeralPublicKey(int protocolVersion)
    {
        int length = protocolVersion is >= 0x0d and <= 0x11 ? 133 : 65;
        var pub = new byte[length];
        pub[0] = 0x04;
        return pub;
    }

    public byte[] ComputeEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey) => new byte[32];

    public bool VerifyEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature) => true;

    public bool TryEstablishStream(ReadOnlySpan<byte> peerPublicKey, ReadOnlySpan<byte> handshakeKey)
    {
        IsStreamEstablished = true;
        return true;
    }

    // Opening succeeds and leaves the payload in place; sealing is a no-op.
    public bool TryOpenPacket(Span<byte> packet, in HalyardPacketLayout layout) => true;

    public void SealPacket(Span<byte> packet, in HalyardPacketLayout layout) { }

    public void SealControlMessage(Span<byte> packet) { }

    public void SealLossReport(Span<byte> packet) { }

    public void SealInputPacket(Span<byte> packet, int payloadOffset) { }
}

/// <summary>A registration that never contacts a console: every attempt returns a failed result with a reason.</summary>
public sealed class UnavailableHalyardRegistration : IHalyardRegistration
{
    public Task<HalyardRegistrationResult> RegisterAsync(HalyardRegistrationRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new HalyardRegistrationResult(
            Succeeded: false,
            FailureReason: "First-time registration is not yet implemented (spec §2.0).",
            Record: null));
}
