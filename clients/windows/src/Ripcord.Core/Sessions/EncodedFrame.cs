namespace Ripcord.Core.Sessions;

/// <summary>
/// Still-encoded bitstream frame. Decode happens outside protocol backends (in Ripcord.Media), so they stay
/// headless-testable.
/// </summary>
public sealed record EncodedVideoFrame(ReadOnlyMemory<byte> Payload, long TimestampTicks, bool IsKeyFrame);

public sealed record EncodedAudioFrame(ReadOnlyMemory<byte> Payload, long TimestampTicks);
