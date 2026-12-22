using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Streaming;

/// <summary>
/// The v1 A/V data-packet header, per docs/protocol/ps5-remoteplay-v1-spec.md §6.1 (all multi-byte integers
/// big-endian). The byte layout is <c>[C]</c>: the keystream offset (offset 14) drives the per-packet crypto,
/// and the 4-byte GMAC tag sits at offset 10. Most field meanings are <c>[X]</c> in the spec; the offsets are
/// not.
///
/// <code>
/// off 0      u8   low nibble = type (2=video, 3=audio); bit 4 = extended-header flag (so 0x12 is video)
/// off 1..2   u16  packet_index          (per-packet sequence, +1 per packet)
/// off 3..4   u16  frame_index
/// off 5..8   u32  bits[31:21] unit_index | bits[20:10] total_units-1 | bits[9:0] parity_units
/// off 9      u8   codec
/// off 10..13 u32  4-byte GMAC tag (zeroed for the GMAC computation)
/// off 14..17 u32  keystream offset (running byte counter; drives the crypto nonce - NOT a timestamp)
/// off 18..   ...  media payload; +3 bytes for video (size_extension u16 + stream_variant, spec §6.1),
///                 +3 more if the extended-header flag is set
/// </code>
/// </summary>
public readonly struct HalyardStreamHeader
{
    /// <summary>Bytes 0..17 are common to every A/V packet before the type-specific payload prefix.</summary>
    public const int BaseLength = 18;

    public const byte TypeVideo = 0x02;
    public const byte TypeAudio = 0x03;

    // There is no FEC type. A byte 0 of 0x12 is video (low nibble 2) with the extended-header bit set. Parity
    // units are video packets whose unit index is at or above SourceUnits: use IsParityUnit.

    public const int TagOffset = 10;
    public const int KeystreamOffsetAt = 14;

    public HalyardStreamHeader(
        byte type, bool hasExtendedHeader, ushort packetIndex, ushort frameIndex,
        int unitIndex, int totalUnits, int parityUnits, byte codec, uint keystreamOffset)
    {
        Type = type;
        HasExtendedHeader = hasExtendedHeader;
        PacketIndex = packetIndex;
        FrameIndex = frameIndex;
        UnitIndex = unitIndex;
        TotalUnits = totalUnits;
        ParityUnits = parityUnits;
        Codec = codec;
        KeystreamOffset = keystreamOffset;
    }

    public byte Type { get; }
    public bool HasExtendedHeader { get; }
    public ushort PacketIndex { get; }
    public ushort FrameIndex { get; }
    public int UnitIndex { get; }
    public int TotalUnits { get; }
    public int ParityUnits { get; }
    public byte Codec { get; }
    public uint KeystreamOffset { get; }

    public bool IsVideo => Type == TypeVideo;
    public bool IsAudio => Type == TypeAudio;

    /// <summary>Number of source units in the frame (total minus FEC units).</summary>
    public int SourceUnits => TotalUnits - ParityUnits;

    /// <summary>
    /// True when this unit is one of the frame's Reed-Solomon parity units: a function of the unit index, not
    /// the packet type. Parity units carry no 2-byte size extension; they are exactly the coded unit length.
    /// </summary>
    public bool IsParityUnit => UnitIndex >= SourceUnits;

    /// <summary>
    /// Where the encrypted payload begins: the 18-byte base, then a type-specific prefix, then the optional
    /// extended header. Video adds 3 (size_extension u16 + stream_variant). Audio adds 2 (a 1-byte unknown
    /// field plus a 1-byte haptics indicator); omitting the haptics byte misaligns the audio CTR keystream by
    /// one and Opus decodes garbage.
    /// </summary>
    public int PayloadOffset => BaseLength + (IsVideo ? 3 : 2) + (HasExtendedHeader ? 3 : 0);

    public static bool TryParse(ReadOnlySpan<byte> packet, out HalyardStreamHeader header)
    {
        header = default;
        if (packet.Length < BaseLength)
        {
            return false;
        }

        byte byte0 = packet[0];
        byte type = (byte)(byte0 & 0x0f);
        bool hasExtendedHeader = (byte0 & 0x10) != 0;
        ushort packetIndex = BinaryPrimitives.ReadUInt16BigEndian(packet[1..]);
        ushort frameIndex = BinaryPrimitives.ReadUInt16BigEndian(packet[3..]);
        // The packed field at bytes 5..8 differs by type. Video packs three 11/11/10-bit fields; audio packs
        // byte-wide fields (unit_index in the top byte, total_units-1 in the next).
        uint packed = BinaryPrimitives.ReadUInt32BigEndian(packet[5..]);
        int unitIndex, totalUnits, parityUnits;
        if (type == TypeVideo)
        {
            unitIndex = (int)(packed >> 21);
            totalUnits = (int)((packed >> 10) & 0x7ff) + 1;
            parityUnits = (int)(packed & 0x3ff);
        }
        else
        {
            unitIndex = (int)((packed >> 24) & 0xff);
            totalUnits = (int)((packed >> 16) & 0xff) + 1;
            // The low 16 bits are a firmware-specific source/parity/unit-size packing, kept raw for
            // diagnostics. The demuxer derives the unit size from the payload length and total_units.
            parityUnits = (int)(packed & 0xffff);
        }
        byte codec = packet[9];
        uint keystreamOffset = BinaryPrimitives.ReadUInt32BigEndian(packet[KeystreamOffsetAt..]);

        header = new HalyardStreamHeader(
            type, hasExtendedHeader, packetIndex, frameIndex,
            unitIndex, totalUnits, parityUnits, codec, keystreamOffset);
        return true;
    }
}
