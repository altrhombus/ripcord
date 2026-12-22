using Avstream;
using Google.Protobuf;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Takion;

/// <summary>Inputs to the SESSION_REQUEST (spec §4.2, §5). The caller has already built and encrypted the launchSpec.</summary>
/// <param name="ClientVersion">The version sent in the request when the console's PROTOCOL_VERSION_ACK names
/// none; otherwise the version the console acked is sent.</param>
/// <param name="SessionKey">The session key string carried in the request.</param>
/// <param name="LaunchSpecJson">The streaminfo/launchSpec field value (out1-encrypted + base64 by the caller).</param>
/// <param name="HandshakeKey">The 16 random bytes that authenticate the ECDH exchange and key the stream KDF.
/// The caller also places them in the launchSpec as handshakeKey, on v1 and on the v2 control plane alike.</param>
/// <param name="SessionId">v2 only: the SESSION_REQUEST field-7 sessionId sentinel (<c>"InvalidSessionId"</c>);
/// null for v1, which omits the field.</param>
/// <param name="OfferedVersions">The versions to offer before the request; null offers
/// <see cref="TakionSessionNegotiator.V1OfferedVersions"/>.</param>
public readonly record struct TakionSessionRequest(
    uint ClientVersion,
    string SessionKey,
    string LaunchSpecJson,
    byte[] HandshakeKey,
    string? SessionId = null,
    IReadOnlyList<uint>? OfferedVersions = null);

/// <summary>Outcome of the session negotiation.</summary>
public readonly record struct TakionSessionResult(bool Success, string? FailureReason, ControlMessage? Reply)
{
    public static TakionSessionResult Ok(ControlMessage reply) => new(true, null, reply);
    public static TakionSessionResult Fail(string reason) => new(false, reason, null);
}

/// <summary>
/// Runs the v1 stream key agreement over an established Takion connection (spec §4.1, §5.1-5.4): send
/// SESSION_REQUEST with our ephemeral ECDH public key, its <c>ecdhSignature</c> and the launchSpec (which
/// carries the handshakeKey), receive SESSION_REPLY, verify the server's <c>ecdhSignature</c>, and derive
/// the per-direction stream keys through the crypto seam.
/// </summary>
public sealed class TakionSessionNegotiator
{
    private readonly TakionReliableChannel _channel;
    private readonly IHalyardSessionCrypto _crypto;

    public TakionSessionNegotiator(TakionReliableChannel channel, IHalyardSessionCrypto crypto)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
    }

    /// <summary>
    /// The protocol versions the stream association offers, in the vendor client's order; 12 is absent [W].
    /// The console answers with the single one it picked.
    ///
    /// <para>
    /// The offer must be sent before SESSION_REQUEST. A console that has agreed no version answers at version
    /// 9 and returns a SESSION_REPLY with the ECDH fields absent. The senkusha association offers only 9.
    /// </para>
    /// </summary>
    public static readonly IReadOnlyList<uint> V1OfferedVersions = [9, 10, 11, 13, 14, 15, 16, 17];

    /// <summary>
    /// The v2 offer: the vendor client's own list on the v2 path, to which the console acked 20. Our curve
    /// table refuses 18 and 19, which no session has shown.
    /// </summary>
    public static readonly IReadOnlyList<uint> V2OfferedVersions = [9, 10, 11, 13, 14, 15, 16, 17, 18, 19, 20];

    public async Task<TakionSessionResult> NegotiateAsync(TakionSessionRequest request, CancellationToken cancellationToken)
    {
        // Agree a version before asking for a session (channel 0x15).
        var versionRequest = new ControlMessage
        {
            Type = ControlMessage.Types.MessageType.ProtocolVersionRequest,
            ProtocolVersionRequest = new ProtocolVersionRequestPayload
            {
                SupportedVersions = { request.OfferedVersions ?? V1OfferedVersions },
            },
        };
        await _channel.SendMessageAsync(
            TakionDataChunk.ChannelProtocolVersion, versionRequest, cancellationToken).ConfigureAwait(false);

        ControlMessage? versionAck = await ReceiveUntilAsync(
            ControlMessage.Types.MessageType.ProtocolVersionAck, cancellationToken).ConfigureAwait(false);
        if (versionAck is null)
        {
            return TakionSessionResult.Fail("no PROTOCOL_VERSION_ACK received");
        }

        // Use the version the console chose; the curve below depends on it.
        uint version = versionAck.ProtocolVersionAck?.ProtocolVersion is uint agreed and not 0
            ? agreed
            : request.ClientVersion;

        // Our ephemeral ECDH public key, on the curve for the negotiated version (§5.2), authenticated by the
        // handshakeKey.
        byte[] publicKey = _crypto.GenerateEphemeralPublicKey((int)version);
        byte[] signature = _crypto.ComputeEcdhSignature(request.HandshakeKey, publicKey);

        var message = new ControlMessage
        {
            Type = ControlMessage.Types.MessageType.SessionRequest,
            SessionRequestPayload = new SessionRequestPayload
            {
                ClientVersion = version,
                SessionKey = request.SessionKey,
                LaunchSpecJson = request.LaunchSpecJson,
                // encryptedKey is a required proto field; the console drops the SESSION_REQUEST without it.
                // The vendor sends it present and empty (`22 00`). We send four zero bytes, which the console
                // accepts on hardware; the key itself is in the launchSpec.
                EncryptedKey = ByteString.CopyFrom(new byte[4]),
                EcdhPublicKey = ByteString.CopyFrom(publicKey),
                EcdhSignature = ByteString.CopyFrom(signature),
            },
        };

        // v2 SESSION_REQUEST carries field 7, the sessionId sentinel "InvalidSessionId" (purpose [X]); v1
        // omits it.
        if (request.SessionId is not null)
        {
            message.SessionRequestPayload.SessionId = request.SessionId;
        }

        await _channel.SendMessageAsync(TakionDataChunk.ChannelSession, message, cancellationToken).ConfigureAwait(false);

        ControlMessage? reply = await ReceiveUntilAsync(ControlMessage.Types.MessageType.SessionReply, cancellationToken).ConfigureAwait(false);
        if (reply is null)
        {
            return TakionSessionResult.Fail("no SESSION_REPLY received");
        }

        SessionReplyPayload payload = reply.SessionReplyPayload;
        if (ReplyProblem(payload) is { } problem)
        {
            return TakionSessionResult.Fail(problem);
        }

        byte[] serverPublicKey = payload.EcdhPublicKey.ToByteArray();
        byte[] serverSignature = payload.EcdhSignature.ToByteArray();

        if (!_crypto.VerifyEcdhSignature(request.HandshakeKey, serverPublicKey, serverSignature))
        {
            return TakionSessionResult.Fail("server ecdhSignature verification failed (possible MITM)");
        }

        if (!_crypto.TryEstablishStream(serverPublicKey, request.HandshakeKey))
        {
            return TakionSessionResult.Fail("stream key establishment failed");
        }

        return TakionSessionResult.Ok(reply);
    }

    /// <summary>
    /// What is wrong with a SESSION_REPLY before its signature is checked, or null when nothing is. In order:
    /// the five required fields are present, <c>versionAccepted</c> is true, the ECDH material is present and
    /// non-empty (an unset proto2 bytes field reads as empty, not null), and the signature is 32 bytes.
    /// </summary>
    internal static string? ReplyProblem(SessionReplyPayload? payload)
    {
        if (payload is null)
        {
            return "SESSION_REPLY carried no payload";
        }

        if (!(payload.HasServerVersion && payload.HasToken && payload.HasEncryptedKeyAccepted
              && payload.HasVersionAccepted && payload.HasSessionKey))
        {
            return "SESSION_REPLY is missing a required field";
        }

        if (!payload.VersionAccepted)
        {
            return $"the console refused the protocol version (it speaks {payload.ServerVersion})";
        }

        if (!payload.HasEcdhPublicKey || payload.EcdhPublicKey.IsEmpty || !payload.HasEcdhSignature)
        {
            return "SESSION_REPLY missing ECDH material";
        }

        if (payload.EcdhSignature.Length != 32)
        {
            return $"SESSION_REPLY's ecdhSignature is {payload.EcdhSignature.Length} bytes, not 32";
        }

        return null;
    }

    private async Task<ControlMessage?> ReceiveUntilAsync(ControlMessage.Types.MessageType type, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ControlMessage message;
            try
            {
                message = await _channel.ReceiveMessageAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (message.Type == type)
            {
                return message;
            }
            // Other control messages are ignored while waiting.
        }

        return null;
    }
}
