namespace Ripcord.Presentation.Sessions;

using Ripcord.Core.Sessions;

/// <summary>
/// Brings up the decode/present pipeline for a session that is about to start: the device seam behind
/// <see cref="ConnectFlow"/>. Unlike the layer's other seams, failure is an exception, not a result value.
/// </summary>
public interface IVideoPipelinePreparer
{
    /// <summary>
    /// Create the graphics device and decoder for <paramref name="config"/>. Throws if the pipeline cannot be
    /// brought up; the exception message is shown to the user, so it must be readable.
    /// </summary>
    Task<PreparedVideo> PrepareAsync(SessionConfig config, CancellationToken cancellationToken);
}

/// <summary>What a prepared pipeline can show, read from the device once it exists.</summary>
/// <param name="CanPresentHdr">
/// The window's display takes HDR10 from this device: Windows has HDR on for it, and the GPU rendering the video is
/// the one that scans it out. Read at connect, so a window moved later can change the answer; the renderer
/// handles that on its own.
/// </param>
/// <param name="CanToneMapHdr">
/// An HDR stream can be shown on this display even if it is SDR, tone-mapped by Ripcord. True wherever the video
/// device came up; a stream that then turns out unrenderable falls back to SDR on its own.
/// </param>
public sealed record PreparedVideo(bool CanPresentHdr, bool CanToneMapHdr = false);
