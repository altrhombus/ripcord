using Ripcord.Media;
using Ripcord.Presentation.Sessions;

namespace Ripcord_App.Services;

/// <summary>
/// Presents the D3D12 decode pipeline through the portable stats seam, for the diagnostics readout.
/// <c>SessionPage</c> owns the pipeline and hands it over through <see cref="Attach"/>; null means there is no
/// pipeline yet, or no longer.
/// </summary>
public sealed class D3D12VideoPipelineStats : IVideoPipelineStats
{
    private D3D12VideoDecodePipeline? _pipeline;

    public bool IsReady => _pipeline is not null;

    public string AdapterDescription => _pipeline?.ActiveAdapterDescription ?? string.Empty;

    public void Attach(D3D12VideoDecodePipeline? pipeline) => _pipeline = pipeline;

    public VideoPipelineSnapshot Read()
    {
        // Copy to a local: teardown nulls the field from another path.
        if (_pipeline is not { } pipeline)
        {
            return default;
        }

        PipelineStats s = pipeline.GetStats();

        return new VideoPipelineSnapshot(
            DecodedFrames: s.DecodedFrames,
            PresentedFrames: s.PresentedFrames,
            QueueDepth: s.QueueDepth,
            PipelineLatencyMs: s.PipelineLatencyMs,
            DecodeMode: s.DecodeMode,
            DecodedWidth: s.DecodedWidth,
            DecodedHeight: s.DecodedHeight,
            ColorMatrix: s.ColorMatrix,
            Decoder: s.Decoder,
            DecoderDiagnostic: s.DecoderDiagnostic,
            IsHdrOutput: s.IsHdrOutput,
            IsTenBit: s.IsTenBit,
            VideoFormat: s.VideoFormat,
            HdrOutput: s.HdrOutput,
            ToneMapPeakNits: s.ToneMapPeakNits,
            FramePeakNits: s.FramePeakNits,
            AudioFramesDecoded: s.AudioFramesDecoded,
            AudioFramesSkipped: s.AudioFramesSkipped,
            AudioFormat: s.AudioFormat);
    }
}
