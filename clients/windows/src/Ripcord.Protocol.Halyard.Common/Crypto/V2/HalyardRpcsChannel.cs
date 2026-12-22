using System.Buffers.Binary;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V2;

/// <summary>
/// The v2 RPCS during-stream control channel framing (v2 spec §9, confirmed byte-exact against captures).
/// After <c>/sess/ctrl</c> the control TCP connection (LAN :9295; the :9303 RUDP association on the rendezvous
/// route) stays open and carries length-prefixed, GCM-sealed messages:
///
/// <code>wire = "RPCS" ‖ be32(inner_len + 16) ‖ ciphertext ‖ tag16</code>
///
/// <para>Each message is AES-128-GCM under the control keys of <see cref="IHalyardV2ControlCrypto"/> (the
/// client seals with <c>sk_0x09</c>, the console with <c>sk_0x08</c>), with the 8-byte header as the AAD. The
/// per-direction connection counter continues from the ctrl message, which was counter 0, so the first RPCS
/// message in each direction is counter 1. The length field counts everything after the header: the
/// ciphertext plus the 16-byte tag.</para>
///
/// <para>This is the transport only. Which RPCS messages to send when is partly <c>[X]</c> and is the
/// caller's.</para>
/// </summary>
public sealed class HalyardRpcsChannel
{
    /// <summary>The 4-byte channel magic that opens every RPCS frame.</summary>
    public static ReadOnlySpan<byte> Magic => "RPCS"u8;

    /// <summary>The fixed header: <c>"RPCS"</c> (4) + <c>be32(inner_len + 16)</c> (4).</summary>
    public const int HeaderLength = 8;

    /// <summary>The GCM tag length appended to every frame.</summary>
    public const int TagLength = 16;

    private readonly IHalyardV2ControlCrypto _crypto;
    private ulong _sendCounter;
    private ulong _recvCounter;

    /// <summary>
    /// Wraps an established control crypto. The counters default to 1, continuing from the ctrl message's 0 on
    /// the same connection.
    /// </summary>
    public HalyardRpcsChannel(IHalyardV2ControlCrypto crypto, ulong startSendCounter = 1, ulong startRecvCounter = 1)
    {
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        _sendCounter = startSendCounter;
        _recvCounter = startRecvCounter;
    }

    /// <summary>The next client→console counter that <see cref="Seal"/> will use.</summary>
    public ulong SendCounter => _sendCounter;

    /// <summary>The next console→client counter that <see cref="Open"/> will expect.</summary>
    public ulong RecvCounter => _recvCounter;

    /// <summary>
    /// Frames and seals one outgoing RPCS message, advancing the send counter. Returns the complete wire frame
    /// (header + ciphertext + tag).
    /// </summary>
    public byte[] Seal(ReadOnlySpan<byte> inner)
    {
        byte[] header = BuildHeader(inner.Length + TagLength);
        byte[] ciphertextAndTag = _crypto.SealClientToConsole(inner, header, _sendCounter);
        _sendCounter++;

        byte[] frame = new byte[HeaderLength + ciphertextAndTag.Length];
        header.CopyTo(frame, 0);
        ciphertextAndTag.CopyTo(frame, HeaderLength);
        return frame;
    }

    /// <summary>
    /// Verifies and decrypts one complete incoming RPCS frame. Returns the inner plaintext, or
    /// <see langword="null"/> if the frame is malformed or does not authenticate. The receive counter advances
    /// only on success.
    /// </summary>
    public byte[]? Open(ReadOnlySpan<byte> frame)
    {
        if (!TryGetInnerLength(frame, out int innerPlusTag) || frame.Length != HeaderLength + innerPlusTag)
            return null;

        ReadOnlySpan<byte> header = frame[..HeaderLength];
        byte[]? plaintext = _crypto.OpenConsoleToClient(frame[HeaderLength..], header, _recvCounter);
        if (plaintext is null)
            return null;

        _recvCounter++;
        return plaintext;
    }

    /// <summary>
    /// Frames and seals one outgoing RPCS message: builds the inner plaintext with <see cref="SendCounter"/>
    /// as its <c>seq</c>, then <see cref="Seal"/>s it. <paramref name="cmd"/> and <paramref name="payload"/>
    /// come from <see cref="HalyardRpcsCommands"/>; <paramref name="flags"/> is 0 in every observed message.
    /// </summary>
    public byte[] SealMessage(ushort cmd, ReadOnlySpan<byte> payload, ushort flags = 0)
    {
        // The inner seq must equal the counter Seal() is about to use and advance.
        var message = new HalyardRpcsMessage(_sendCounter, cmd, flags, payload.ToArray());
        return Seal(message.Encode());
    }

    /// <summary>
    /// Opens one incoming RPCS frame and decodes its inner message. Returns <see langword="null"/> if the frame
    /// is malformed, does not authenticate, or carries a <c>seq</c> that disagrees with the receive counter it
    /// was sealed under.
    /// </summary>
    public HalyardRpcsMessage? OpenMessage(ReadOnlySpan<byte> frame)
    {
        ulong expectedSeq = _recvCounter;
        byte[]? inner = Open(frame);
        if (inner is null)
            return null;
        if (!HalyardRpcsMessage.TryDecode(inner, out HalyardRpcsMessage message) || message.Seq != expectedSeq)
            return null;
        return message;
    }

    /// <summary>
    /// Reads an RPCS header and reports the full frame length (<see cref="HeaderLength"/> + the declared body).
    /// Returns <see langword="false"/> if the span is too short or does not begin with the <see cref="Magic"/>.
    /// </summary>
    public static bool TryGetFrameLength(ReadOnlySpan<byte> header, out int frameLength)
    {
        frameLength = 0;
        if (!TryGetInnerLength(header, out int innerPlusTag))
            return false;
        frameLength = HeaderLength + innerPlusTag;
        return true;
    }

    // The header's be32 counts the ciphertext + tag, so anything under the 16-byte tag is malformed.
    private static bool TryGetInnerLength(ReadOnlySpan<byte> frameOrHeader, out int innerPlusTag)
    {
        innerPlusTag = 0;
        if (frameOrHeader.Length < HeaderLength || !frameOrHeader[..4].SequenceEqual(Magic))
            return false;
        uint declared = BinaryPrimitives.ReadUInt32BigEndian(frameOrHeader.Slice(4, 4));
        if (declared < TagLength || declared > int.MaxValue - HeaderLength)
            return false;
        innerPlusTag = (int)declared;
        return true;
    }

    private static byte[] BuildHeader(int innerPlusTag)
    {
        byte[] header = new byte[HeaderLength];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)innerPlusTag);
        return header;
    }
}
