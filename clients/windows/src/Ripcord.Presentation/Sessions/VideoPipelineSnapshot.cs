namespace Ripcord.Presentation.Sessions;

/// <summary>
/// Everything the diagnostics readout needs to know about the decode pipeline, as plain data. Mirrors
/// <c>Ripcord.Media.PipelineStats</c> field for field: referencing that type here would fail
/// <c>PresentationPortabilityTests</c>. The front end does the mapping.
/// </summary>
public readonly record struct VideoPipelineSnapshot(
    long DecodedFrames,
    long PresentedFrames,
    int QueueDepth,
    double PipelineLatencyMs,
    /// <summary>2 = zero-copy, 1 = readback, 0 = software.</summary>
    int DecodeMode,
    /// <summary>Resolution actually being decoded, which the console chooses and need not match the request.</summary>
    int DecodedWidth = 0,
    int DecodedHeight = 0,
    /// <summary>YCbCr matrix in use, and whether the stream signalled it.</summary>
    string ColorMatrix = "",
    /// <summary>Which decoder was selected, so "HEVC requested" and "HEVC decoding" stay distinguishable.</summary>
    string Decoder = "",
    /// <summary>Raw decode-loop counters. Only worth reading when frames are not appearing.</summary>
    string DecoderDiagnostic = "",
    /// <summary>
    /// The picture on screen is HDR: the display accepts HDR10, the stream carries it, and the swap chain took
    /// the colour space.
    /// </summary>
    bool IsHdrOutput = false,
    /// <summary>10-bit decode. Independent of HDR: a stream can be 10-bit and SDR.</summary>
    bool IsTenBit = false,
    /// <summary>Pixel format in words, e.g. "10-bit P010".</summary>
    string VideoFormat = "",
    /// <summary>What the display is being given: "HDR10", "SDR", or which reason we are tone-mapping.</summary>
    string HdrOutput = "",
    /// <summary>While Ripcord tone-maps HDR to SDR: the source peak its curve is using, in nits. Zero otherwise.</summary>
    double ToneMapPeakNits = 0,
    /// <summary>While Ripcord tone-maps HDR to SDR: the latest frame's measured peak, in nits. Zero otherwise.</summary>
    double FramePeakNits = 0,
    long AudioFramesDecoded = 0,
    long AudioFramesSkipped = 0,
    /// <summary>Stream format and the device format it is converted to, or why audio is silent.</summary>
    string AudioFormat = "");
