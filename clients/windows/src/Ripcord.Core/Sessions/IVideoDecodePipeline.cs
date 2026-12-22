namespace Ripcord.Core.Sessions;

/// <summary>Upscale path selection; chosen jointly with bitrate under a shared power/thermal signal.</summary>
public enum UpscaleMode
{
    None,
    AutoSrOs,
    DirectMlApp,
    FsrFallback,
}

/// <summary>
/// Consumes still-encoded frames from a session and decodes/renders them. The concrete implementation (Media
/// Foundation + D3D12, bound to a SwapChainPanel) lives in Ripcord.Media and the app; this seam stays headless.
/// </summary>
public interface IVideoDecodePipeline : IAsyncDisposable
{
    Task StartAsync(SessionConfig config, CancellationToken cancellationToken);

    void SubmitEncodedVideo(EncodedVideoFrame frame);

    void SubmitEncodedAudio(EncodedAudioFrame frame);

    UpscaleMode UpscaleMode { get; set; }

    /// <summary>
    /// Raised when the pipeline has fallen too far behind to catch up and wants to resynchronise on a fresh key
    /// frame. The owner routes this to <see cref="IStreamingSession.RequestKeyFrame"/>.
    /// </summary>
    event Action? KeyFrameRequested;
}
