using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading;
using Ripcord.Core.Net.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V2;

/// <summary>
/// The session crypto for the v2 control plane (PS5), checked against known-answer vectors (v2 spec,
/// docs/protocol/ps5-v2-control-plane.md, §8). It implements both <see cref="IHalyardSessionCrypto"/> and
/// <see cref="IHalyardV2ControlCrypto"/>. v2 is a set of deltas on v1:
///
/// <list type="bullet">
///   <item><description><b>Control plane</b>: the AES-128-GCM envelope of
///   <see cref="IHalyardV2ControlCrypto"/> replaces v1's per-field CFB. The v1 field methods on
///   <see cref="IHalyardSessionCrypto"/> throw here.</description></item>
///   <item><description><b>launchSpec</b>: still AES-128-OFB under the v1 control KDF (M = KDF(RP-Nonce,
///   RP-Key)), counter 0, so <see cref="CryptStreaminfo"/> is v1's field crypto.</description></item>
///   <item><description><b>Stream key agreement</b>: the v1 schedule with the per-session secret <c>X</c> in the
///   <c>handshakeKey</c> role (<see cref="HalyardStreamKeySchedule"/>). <c>X</c> arrives as the
///   <c>handshakeKey</c> argument; this class does not derive it.</description></item>
///   <item><description><b>Per-packet</b>: the GMAC key rotation
///   (<see cref="HalyardPacketCrypto.WindowOf"/>) and AES-CTR's little-endian block counter are v1's
///   unchanged. The v2 wire shifts the A/V header offsets (tag@18, keystream_offset@22); for A/V this class
///   takes the offsets from the caller's <see cref="HalyardPacketLayout"/>.</description></item>
/// </list>
///
/// <para><b>What <c>X</c> is: <c>[X]</c>.</b> The session passes the 16 client-random bytes it also writes into
/// the launchSpec as <c>handshakeKey</c>, as v1 does. Whether a console signs with that value on this path is
/// unconfirmed: on a hardware run that reached SESSION_REPLY, the console's stream-pubkey signature was not
/// <c>HMAC(launchSpecHandshakeKey, pubkey)</c> (v2 spec §5, §7).</para>
///
/// <para>The c2s send-authentication methods (<c>SealControlMessage</c>/<c>SealLossReport</c>/
/// <c>SealInputPacket</c>) are each a v1 layout under the v1 client->console key, with the v2 per-format header
/// offsets, confirmed byte-exact against captures (v2 spec §8).</para>
/// </summary>
public sealed class HalyardV2SessionCrypto : IHalyardSessionCrypto, IHalyardV2ControlCrypto, IDisposable
{
    private const string NotYet = "HalyardV2SessionCrypto is a seam-and-stub; this path is not implemented yet.";

    // Held for the launchSpec KDF (M) and the IV context keys.
    private readonly HalyardControlSecrets _secrets;
    private readonly HalyardControlKdf _kdf;

    // The launchSpec cipher is v1's: AES-128-OFB under M = KDF(RP-Nonce, RP-Key), IV keyed by the context key
    // the material's selectors pick.
    private HalyardControlFieldCrypto? _field;

    // Control plane. The purposes are the info-string's second byte: 0x09 client->console, 0x08 the other way
    // (v2 spec §4). The GCM tag is the full 16 bytes.
    private const byte PurposeClientToConsole = 0x09;
    private const byte PurposeConsoleToClient = 0x08;
    private const int GcmTagLength = 16;

    private ECDiffieHellman? _controlEcdh;
    private HalyardStreamKeySchedule.DirectionKeys? _skClientToConsole; // sk_9: AesKey = sk[0:16], BaseIv = sk[16:32]
    private HalyardStreamKeySchedule.DirectionKeys? _skConsoleToClient; // sk_8

    // Stream plane: its own ephemeral ECDH, and the per-direction packet crypto.
    private ECDiffieHellman? _streamEcdh;
    private HalyardPacketCrypto? _send;    // client -> console (input)
    private HalyardPacketCrypto? _receive; // console -> client (A/V)

    public HalyardV2SessionCrypto(HalyardControlSecrets secrets)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _kdf = new HalyardControlKdf(_secrets);
    }

    // ---- IHalyardSessionCrypto: control plane ----

    // The two v1 field methods throw NotSupportedException with this message.
    private const string NoFieldCrypto =
        "v2 has no per-field control crypto; use the IHalyardV2ControlCrypto GCM envelope.";

    /// <summary>
    /// Establishes the control KDF material (M) for the launchSpec OFB: the v1 derivation. This is not the GCM
    /// control plane, which is <see cref="EstablishControl(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>; a v2
    /// session needs both.
    /// </summary>
    public void EstablishControl(in HalyardControlKeyMaterial material)
        => _field = HalyardControlFieldCrypto.FromKdf(
            _kdf, _secrets.ContextKeys,
            material.Nonce.Span, material.Companion.Span,
            material.CodecSelector, material.VersionSelector);

    bool IHalyardSessionCrypto.IsControlEstablished => _field is not null;

    public byte[] EncryptControlField(ulong counter, ReadOnlySpan<byte> plaintext)
        => throw new NotSupportedException(NoFieldCrypto);

    public byte[] DecryptControlField(ulong counter, ReadOnlySpan<byte> ciphertext)
        => throw new NotSupportedException(NoFieldCrypto);

    /// <summary>
    /// Encrypts or decrypts the launchSpec config (AES-128-OFB), as v1 does. The session passes counter 0.
    /// </summary>
    public byte[] CryptStreaminfo(ulong counter, ReadOnlySpan<byte> data)
        => (_field ?? throw new InvalidOperationException("launchSpec crypto not established (call EstablishControl first)."))
            .StreaminfoCrypt(counter, data);

    // ---- IHalyardSessionCrypto: stream key agreement ----
    // As v1: the stream ECDH + per-direction KDF (HalyardStreamKeySchedule), with X in the handshakeKey role.

    public byte[] GenerateEphemeralPublicKey(int protocolVersion)
    {
        _streamEcdh?.Dispose();
        var curve = HalyardStreamKeySchedule.CurveForVersion(protocolVersion);
        var (keyPair, publicKey) = HalyardStreamKeySchedule.GenerateKeyPair(curve);
        _streamEcdh = keyPair;
        return publicKey;
    }

    /// <summary><c>ecdhSignature = HMAC-SHA256(handshakeKey, publicKey)</c>. The structure matched captured
    /// vectors, but the key a console signs with on this path is <c>[X]</c> (see the class summary).</summary>
    public byte[] ComputeEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey)
        => HalyardStreamKeySchedule.ComputeEcdhSignature(handshakeKey, publicKey);

    public bool VerifyEcdhSignature(ReadOnlySpan<byte> handshakeKey, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature)
        => HalyardStreamKeySchedule.VerifyEcdhSignature(handshakeKey, publicKey, signature);

    /// <summary>
    /// Completes the stream key agreement. <paramref name="handshakeKey"/> is the per-session secret <c>X</c>,
    /// supplied by the caller. Per-direction keys follow the v1 schedule
    /// <c>HMAC(Z_stream, 01|dir|00|X|0100)</c>, dir 2 = c2s, dir 3 = s2c. Returns false when the peer's public
    /// key is unusable.
    /// </summary>
    public bool TryEstablishStream(ReadOnlySpan<byte> peerPublicKey, ReadOnlySpan<byte> handshakeKey)
    {
        if (_streamEcdh is null)
            throw new InvalidOperationException("Call GenerateEphemeralPublicKey before establishing the stream.");

        byte[] sharedSecret;
        try
        {
            sharedSecret = HalyardStreamKeySchedule.DeriveSharedSecret(_streamEcdh, peerPublicKey);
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

    public bool IsStreamEstablished => _send is not null && _receive is not null;

    // ---- IHalyardSessionCrypto: per-packet stream crypto ----

    /// <summary>Verifies the 4-byte GMAC then AES-CTR-decrypts an incoming (s2c A/V) packet in place, at the
    /// offsets in the caller's <paramref name="layout"/>. The v2 A/V header puts the tag at 18 and the keystream
    /// offset at 22 (v2 spec §8); <see cref="Streaming.HalyardStreamDemuxer"/> passes
    /// <see cref="HalyardPacketLayout.Av"/>, whose tag offset is 10. Returns false before the stream is
    /// established.</summary>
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

    /// <summary>AES-CTR encrypt an outgoing packet's payload in place, then write the 4-byte GMAC (encrypt-then-MAC).</summary>
    public void SealPacket(Span<byte> packet, in HalyardPacketLayout layout)
    {
        var send = _send ?? throw new InvalidOperationException("Stream crypto not established.");
        var encrypted = send.CryptPayload(layout.KeystreamOffset, packet[layout.PayloadOffset..]);
        encrypted.CopyTo(packet[layout.PayloadOffset..]);

        var tag = send.ComputeTag(layout.KeystreamOffset, packet, layout.TagOffset);
        tag.CopyTo(packet.Slice(layout.TagOffset, HalyardPacketCrypto.TagLength));
    }

    // ---- IHalyardSessionCrypto: c2s send-authentication ----
    //
    // Each outgoing authenticated format is a v1 layout under the v1 client->console (dir-2) key held in _send,
    // with the per-format header offsets shifted. The GMAC key rotation is v1's. Confirmed byte-exact against
    // captures (v2 spec §8). The three formats:
    //   * control DATA (base type 0x00): GMAC tag@5, keystream_offset@9; AAD zeroes tag+keystream_offset;
    //     payload not encrypted. Same offsets and rule as v1 control.
    //   * loss report/RTT (base type 0x05): the v2/PS5 23-byte form (seq@1, 90 kHz ts@3), GMAC tag@15,
    //     keystream_offset@19; AAD zeroes tag+keystream_offset. v1/PS4 uses the 15-byte form at
    //     tag@7/keystream_offset@11.
    //   * input (base type 0x06 state / 0x01 history): keystream_offset@12, GMAC tag@16, payload@20 (the
    //     caller's payloadOffset); AAD zeroes the tag only and the payload is AES-CTR encrypted. v1 uses
    //     keystream_offset@4/tag@8/payload@12; the c2s CTR nonce is v1's.
    // All three share one advancing keystream offset so no (key, nonce) repeats across formats or threads.

    private const int ControlTagOffset = 5;
    private const int ControlKeystreamOffsetAt = 9;
    private const int ControlHeaderLength = 13; // tag[5..9) + keystream_offset[9..13)

    private const int LossReportTagOffset = 15;
    private const int LossReportKeystreamOffsetAt = 19;
    private const int LossReportLength = 23; // v2/PS5 23-byte loss-report form

    private const int InputKeystreamOffsetAt = 12;
    private const int InputTagOffset = 16;

    private ulong _sendKeystreamOffset;                       // one advancing offset for all outgoing sealed formats
    private readonly Lock _sendKeystreamOffsetGate = new();

    public void SealControlMessage(Span<byte> packet)
    {
        var send = _send;
        if (send is null || packet.Length < ControlHeaderLength)
            return; // before key agreement (or malformed): leave unauthenticated

        ulong keystreamOffset = ReserveKeystreamOffset(packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(ControlKeystreamOffsetAt, 4), (uint)keystreamOffset);
        byte[] tag = send.ComputeTag(keystreamOffset, packet, ControlTagOffset, zeroKeystreamOffset: true);
        tag.CopyTo(packet.Slice(ControlTagOffset, HalyardPacketCrypto.TagLength));
    }

    public void SealLossReport(Span<byte> packet)
    {
        var send = _send;
        if (send is null || packet.Length < LossReportLength)
            return; // before key agreement

        ulong keystreamOffset = ReserveKeystreamOffset(packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(LossReportKeystreamOffsetAt, 4), (uint)keystreamOffset);
        byte[] tag = send.ComputeTag(keystreamOffset, packet, LossReportTagOffset, zeroKeystreamOffset: true);
        tag.CopyTo(packet.Slice(LossReportTagOffset, HalyardPacketCrypto.TagLength));
    }

    public void SealInputPacket(Span<byte> packet, int payloadOffset)
    {
        var send = _send;
        if (send is null || payloadOffset < InputTagOffset + HalyardPacketCrypto.TagLength || packet.Length < payloadOffset)
            return; // before key agreement, or too short

        ulong keystreamOffset = ReserveKeystreamOffset(packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(InputKeystreamOffsetAt, 4), (uint)keystreamOffset);
        // Encrypt the payload in place, then MAC the whole encrypted packet with only the tag zeroed.
        send.CryptPayloadInPlace(keystreamOffset, packet[payloadOffset..]);
        byte[] tag = send.ComputeTag(keystreamOffset, packet, InputTagOffset, zeroKeystreamOffset: false);
        tag.CopyTo(packet.Slice(InputTagOffset, HalyardPacketCrypto.TagLength));
    }

    // Reserves a keystream offset, advancing the shared counter by the packet's 16-byte-aligned length.
    private ulong ReserveKeystreamOffset(int packetLength)
    {
        int aligned = packetLength + (HalyardPacketCrypto.BlockSize - packetLength % HalyardPacketCrypto.BlockSize) % HalyardPacketCrypto.BlockSize;
        lock (_sendKeystreamOffsetGate)
        {
            ulong keystreamOffset = _sendKeystreamOffset;
            _sendKeystreamOffset += (ulong)aligned;
            return keystreamOffset;
        }
    }

    // ---- IHalyardV2ControlCrypto: the GCM envelope ----

    public byte[] GenerateControlPublicKey()
    {
        _controlEcdh?.Dispose();
        var (keyPair, publicKey) = HalyardStreamKeySchedule.GenerateKeyPair(HalyardStreamCurve.NistP521);
        _controlEcdh = keyPair;
        return publicKey;
    }

    public byte[] ComputeRpHmac(ReadOnlySpan<byte> k16, ReadOnlySpan<byte> publicKey)
    {
        // RP-Hmac is over the first 133 bytes (the uncompressed P-521 point); the base64 RP-Pubkey decodes to 135.
        const int point = HalyardStreamKeySchedule.PublicKeyLengthP521;
        if (publicKey.Length < point)
            throw new ArgumentException($"Public key must be at least {point} bytes.", nameof(publicKey));
        return HMACSHA256.HashData(k16, publicKey[..point]);
    }

    public bool EstablishControl(ReadOnlySpan<byte> consolePublicKey, ReadOnlySpan<byte> k16)
    {
        if (_controlEcdh is null)
            throw new InvalidOperationException("Call GenerateControlPublicKey before establishing the control plane.");
        if (k16.Length != 16)
            return false;

        byte[] z;
        try
        {
            z = HalyardStreamKeySchedule.DeriveSharedSecret(_controlEcdh, consolePublicKey);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            return false;
        }

        // sk_p = HMAC-SHA256(Z, 01|p|00|K16|0100): the v1 DeriveDirection form with K16 in the handshakeKey role.
        _skClientToConsole = HalyardStreamKeySchedule.DeriveDirection(z, k16, PurposeClientToConsole);
        _skConsoleToClient = HalyardStreamKeySchedule.DeriveDirection(z, k16, PurposeConsoleToClient);
        return true;
    }

    bool IHalyardV2ControlCrypto.IsControlEstablished => _skClientToConsole is not null;

    public byte[] SealClientToConsole(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad, ulong counter)
    {
        var sk = _skClientToConsole ?? throw new InvalidOperationException("Control plane not established.");
        byte[] iv = DeriveControlIv(sk, counter);
        var (ciphertext, tag) = AesGcmCore.Encrypt(sk.AesKey, iv, aad, plaintext);

        byte[] result = new byte[ciphertext.Length + tag.Length];
        ciphertext.CopyTo(result, 0);
        tag.CopyTo(result, ciphertext.Length);
        return result;
    }

    public byte[]? OpenConsoleToClient(ReadOnlySpan<byte> ciphertextAndTag, ReadOnlySpan<byte> aad, ulong counter)
    {
        var sk = _skConsoleToClient ?? throw new InvalidOperationException("Control plane not established.");
        if (ciphertextAndTag.Length < GcmTagLength)
            return null;

        ReadOnlySpan<byte> ciphertext = ciphertextAndTag[..^GcmTagLength];
        ReadOnlySpan<byte> tag = ciphertextAndTag[^GcmTagLength..];
        byte[] iv = DeriveControlIv(sk, counter);
        return AesGcmCore.Decrypt(sk.AesKey, iv, aad, ciphertext, tag);
    }

    // IV = HMAC-SHA256(N16, sk_p[16:32] ‖ be64(counter))[0:16]. N16 is the fixed selectorOne context key from the
    // bundle (capture-confirmed), not the per-session RP-Nonce, which is used only for the launchSpec M. BaseIv
    // is sk_p[16:32]. The counter restarts per TCP connection (0 for init2 and the ctrl request, each on its
    // own connection), so those reuse key+IV; the caller passes it.
    private byte[] DeriveControlIv(in HalyardStreamKeySchedule.DirectionKeys sk, ulong counter)
    {
        Span<byte> data = stackalloc byte[HalyardStreamKeySchedule.BaseIvLength + sizeof(ulong)];
        sk.BaseIv.CopyTo(data);
        BinaryPrimitives.WriteUInt64BigEndian(data[HalyardStreamKeySchedule.BaseIvLength..], counter);

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_secrets.ContextKeys.SelectorOne.Span, data, mac);
        return mac[..16].ToArray();
    }

    public void Dispose()
    {
        _controlEcdh?.Dispose();
        _controlEcdh = null;
        _streamEcdh?.Dispose();
        _streamEcdh = null;
        _send?.Dispose();
        _send = null;
        _receive?.Dispose();
        _receive = null;
    }
}
