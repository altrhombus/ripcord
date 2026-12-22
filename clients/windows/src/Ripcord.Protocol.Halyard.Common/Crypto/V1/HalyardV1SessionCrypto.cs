using System.Security.Cryptography;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The v1 session crypto: composes the control KDF/field cipher (<see cref="HalyardControlKdf"/>,
/// <see cref="HalyardControlFieldCrypto"/>) and the stream key schedule + per-packet crypto
/// (<see cref="HalyardStreamKeySchedule"/>, <see cref="HalyardPacketCrypto"/>) behind the session seam. The
/// interop constants arrive via <see cref="HalyardControlSecrets"/>.
/// </summary>
public sealed class HalyardV1SessionCrypto : IHalyardSessionCrypto, IDisposable
{
    private readonly HalyardControlSecrets _secrets;
    private readonly HalyardControlKdf _kdf;

    private HalyardControlFieldCrypto? _control;
    private ECDiffieHellman? _ephemeral;
    private HalyardPacketCrypto? _send;    // client -> server (outgoing / input)
    private HalyardPacketCrypto? _receive; // server -> client (incoming / A/V)

    public HalyardV1SessionCrypto(HalyardControlSecrets secrets)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _kdf = new HalyardControlKdf(secrets);
    }

    public bool IsControlEstablished => _control is not null;
    public bool IsStreamEstablished => _send is not null && _receive is not null;

    // ---- control plane ----

    public void EstablishControl(in HalyardControlKeyMaterial material)
    {
        _control = HalyardControlFieldCrypto.FromKdf(
            _kdf, _secrets.ContextKeys,
            material.Nonce.Span, material.Companion.Span,
            material.CodecSelector, material.VersionSelector);
    }

    public byte[] EncryptControlField(ulong counter, ReadOnlySpan<byte> plaintext)
        => Control.EncryptField(counter, plaintext);

    public byte[] DecryptControlField(ulong counter, ReadOnlySpan<byte> ciphertext)
        => Control.DecryptField(counter, ciphertext);

    public byte[] CryptStreaminfo(ulong counter, ReadOnlySpan<byte> data)
        => Control.StreaminfoCrypt(counter, data);

    private HalyardControlFieldCrypto Control =>
        _control ?? throw new InvalidOperationException("Control crypto not established (call EstablishControl first).");

    // ---- stream key agreement ----

    public byte[] GenerateEphemeralPublicKey(int protocolVersion)
    {
        _ephemeral?.Dispose();
        var curve = HalyardStreamKeySchedule.CurveForVersion(protocolVersion);
        var (keyPair, publicKey) = HalyardStreamKeySchedule.GenerateKeyPair(curve);
        _ephemeral = keyPair;
        return publicKey;
    }

    public byte[] ComputeEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey)
        => HalyardStreamKeySchedule.ComputeEcdhSignature(handshakeKey, publicKey);

    public bool VerifyEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature)
        => HalyardStreamKeySchedule.VerifyEcdhSignature(handshakeKey, publicKey, signature);

    public bool TryEstablishStream(ReadOnlySpan<byte> peerPublicKey, ReadOnlySpan<byte> handshakeKey)
    {
        if (_ephemeral is null)
            throw new InvalidOperationException("Call GenerateEphemeralPublicKey before establishing the stream.");

        byte[] sharedSecret;
        try
        {
            sharedSecret = HalyardStreamKeySchedule.DeriveSharedSecret(_ephemeral, peerPublicKey);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return false;
        }

        var sendKeys = HalyardStreamKeySchedule.DeriveDirection(sharedSecret, handshakeKey, HalyardStreamKeySchedule.DirectionClientToServer);
        var recvKeys = HalyardStreamKeySchedule.DeriveDirection(sharedSecret, handshakeKey, HalyardStreamKeySchedule.DirectionServerToClient);
        _send = new HalyardPacketCrypto(sendKeys);
        _receive = new HalyardPacketCrypto(recvKeys);
        return true;
    }

    // ---- per-packet stream crypto ----

    public bool TryOpenPacket(Span<byte> packet, in HalyardPacketLayout layout)
    {
        var receive = _receive;
        if (receive is null)
            return false; // stream not yet established: drop
        if (!receive.VerifyPacket(layout.KeystreamOffset, packet, layout.TagOffset))
            return false;

        receive.CryptPayloadInPlace(layout.KeystreamOffset, packet[layout.PayloadOffset..]);
        return true;
    }

    public void SealPacket(Span<byte> packet, in HalyardPacketLayout layout)
    {
        var send = _send ?? throw new InvalidOperationException("Stream crypto not established.");

        // Encrypt the payload, then MAC the whole encrypted packet.
        var encrypted = send.CryptPayload(layout.KeystreamOffset, packet[layout.PayloadOffset..]);
        encrypted.CopyTo(packet[layout.PayloadOffset..]);

        var tag = send.ComputeTag(layout.KeystreamOffset, packet, layout.TagOffset);
        tag.CopyTo(packet.Slice(layout.TagOffset, HalyardPacketCrypto.TagLength));
    }

    // Control DATA header (base-type 0x00): GMAC tag at [5..8], keystream offset at [9..12].
    private const int ControlTagOffset = 5;
    private const int ControlKeystreamOffsetAt = 9;
    private ulong _sendKeystreamOffset; // one advancing keystream offset for every outgoing sealed packet
    private readonly Lock _sendKeystreamOffsetGate = new();

    public void SealControlMessage(Span<byte> packet)
    {
        var send = _send;
        if (send is null || packet.Length < TakionControlHeaderLength)
        {
            return; // before key agreement (or malformed): leave unauthenticated
        }

        // DATA and SACKs seal on different threads, so the advance is serialised to keep nonces distinct.
        ulong keystreamOffset;
        int aligned = packet.Length + (HalyardPacketCrypto.BlockSize - packet.Length % HalyardPacketCrypto.BlockSize) % HalyardPacketCrypto.BlockSize;
        lock (_sendKeystreamOffsetGate)
        {
            keystreamOffset = _sendKeystreamOffset;
            _sendKeystreamOffset += (ulong)aligned;
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(ControlKeystreamOffsetAt, 4), (uint)keystreamOffset);
        // Control GMAC zeroes both the tag and the keystream_offset field in the AAD; A/V zeroes only the tag.
        //  * The field offsets are [V]: control tag@5 / keystream_offset@9, loss report tag@7 /
        //    keystream_offset@11.
        //  * The AAD rule, that control zeroes the keystream_offset field as well as the tag, is [V].
        byte[] tag = send.ComputeTag(keystreamOffset, packet, ControlTagOffset, zeroKeystreamOffset: true);
        tag.CopyTo(packet.Slice(ControlTagOffset, HalyardPacketCrypto.TagLength));
    }

    // Loss report (base-type 0x05): 4-byte GMAC tag at [7..10], keystream offset at [0xb..0xe]. The AAD rule
    // is [V] and matches control: tag and keystream_offset both zeroed, covering offsets [7..15).
    private const int LossReportTagOffset = 7;
    private const int LossReportKeystreamOffsetAt = 0xb;
    private const int LossReportLength = 15;

    public void SealLossReport(Span<byte> packet)
    {
        var send = _send;
        if (send is null || packet.Length < LossReportLength)
        {
            return; // before key agreement
        }

        // The shared outgoing keystream-offset counter, so no nonce repeats.
        ulong keystreamOffset;
        int aligned = packet.Length + (HalyardPacketCrypto.BlockSize - packet.Length % HalyardPacketCrypto.BlockSize) % HalyardPacketCrypto.BlockSize;
        lock (_sendKeystreamOffsetGate)
        {
            keystreamOffset = _sendKeystreamOffset;
            _sendKeystreamOffset += (ulong)aligned;
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(LossReportKeystreamOffsetAt, 4), (uint)keystreamOffset);
        byte[] tag = send.ComputeTag(keystreamOffset, packet, LossReportTagOffset, zeroKeystreamOffset: true);
        tag.CopyTo(packet.Slice(LossReportTagOffset, HalyardPacketCrypto.TagLength));
    }

    // Input packet (base-type 6 = state, 1 = history): 4-byte keystream offset at [4..8], 4-byte GMAC tag at
    // [8..12], payload from [0xc]. Unlike control and loss reports, the GMAC zeroes only the tag (like A/V),
    // and the payload is AES-CTR encrypted.
    private const int InputKeystreamOffsetAt = 4;
    private const int InputTagOffset = 8;

    public void SealInputPacket(Span<byte> packet, int payloadOffset)
    {
        var send = _send;
        if (send is null || packet.Length < payloadOffset)
        {
            return; // before key agreement
        }

        // The shared outgoing keystream-offset counter, so no nonce repeats.
        ulong keystreamOffset;
        int aligned = packet.Length + (HalyardPacketCrypto.BlockSize - packet.Length % HalyardPacketCrypto.BlockSize) % HalyardPacketCrypto.BlockSize;
        lock (_sendKeystreamOffsetGate)
        {
            keystreamOffset = _sendKeystreamOffset;
            _sendKeystreamOffset += (ulong)aligned;
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(InputKeystreamOffsetAt, 4), (uint)keystreamOffset);

        // Encrypt the payload in place, then MAC the whole encrypted packet with only the tag zeroed.
        send.CryptPayloadInPlace(keystreamOffset, packet[payloadOffset..]);
        byte[] tag = send.ComputeTag(keystreamOffset, packet, InputTagOffset, zeroKeystreamOffset: false);
        tag.CopyTo(packet.Slice(InputTagOffset, HalyardPacketCrypto.TagLength));
    }

    private const int TakionControlHeaderLength = 13;

    public void Dispose()
    {
        _ephemeral?.Dispose();
        _ephemeral = null;

        _send?.Dispose();
        _receive?.Dispose();
    }
}
