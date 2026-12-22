namespace Ripcord.Protocol.Halyard.Takion;

/// <summary>
/// Reassembles control messages from reliable DATA chunks. A large ControlMessage is split across
/// consecutive DATA chunks on one channel, and only the final chunk has the ending bit set (spec §8;
/// fragmentation confirmed on the wire). Buffers fragments per channel and yields the message when the ending
/// chunk arrives. Must be fed accepted, in-order chunks: ordering is the reliable-delivery layer's job.
/// </summary>
public sealed class TakionMessageReassembler
{
    private readonly Dictionary<ushort, List<byte>> _partial = [];

    /// <summary>
    /// Feeds one in-order DATA chunk. Returns the complete message when <paramref name="chunk"/> ends one,
    /// otherwise null (the fragment is buffered).
    /// </summary>
    public byte[]? Accept(in TakionDataChunk.Parsed chunk)
    {
        // A fragment is the first of a message iff nothing is buffered for its channel.
        bool first = !_partial.ContainsKey(chunk.Channel);
        if (first && !chunk.HasFirstPayload)
        {
            return null; // too short to be a first fragment: dropped, not delivered empty
        }

        ReadOnlyMemory<byte> frag = first ? chunk.FirstPayload : chunk.ContinuationPayload;

        // A single-chunk message.
        if (chunk.EndOfMessage && first)
        {
            return frag.ToArray();
        }

        if (!_partial.TryGetValue(chunk.Channel, out var buffer))
        {
            buffer = [];
            _partial[chunk.Channel] = buffer;
        }

        buffer.AddRange(frag.Span);

        if (!chunk.EndOfMessage)
        {
            return null; // more fragments to come
        }

        _partial.Remove(chunk.Channel);
        return buffer.ToArray();
    }

    /// <summary>Discards any buffered fragments.</summary>
    public void Reset() => _partial.Clear();
}
