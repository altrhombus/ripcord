using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Ripcord.Core.Sessions;
using Ripcord.Diagnostics;
using Ripcord.Media.Audio;
using Ripcord.Media.Interop;

namespace Ripcord.Media;

/// <summary>Decode-pipeline diagnostics snapshot for the on-screen readout (see <see cref="D3D12VideoDecodePipeline.GetStats"/>).</summary>
public readonly record struct PipelineStats(
    long DecodedFrames,
    long PresentedFrames,
    int QueueDepth,
    double PipelineLatencyMs,
    int DecodeMode,
    /// <summary>UTC ticks when a frame was last presented, or 0 if none ever has.</summary>
    long LastFrameUtcTicks = 0,
    /// <summary>Resolution being decoded. The console chooses it and it need not match the request.</summary>
    int DecodedWidth = 0,
    int DecodedHeight = 0,
    /// <summary>YCbCr matrix in use and whether the stream signalled it.</summary>
    string ColorMatrix = "",
    /// <summary>Which decoder MFT was selected.</summary>
    string Decoder = "",
    /// <summary>Raw decode-loop counters.</summary>
    string DecoderDiagnostic = "",
    /// <summary>The stream signals an HDR transfer function (PQ or HLG). Says nothing about what we output.</summary>
    bool IsHdrTransfer = false,
    /// <summary>The display accepts HDR10. Says nothing about what the stream carries.</summary>
    bool IsDisplayHdr = false,
    /// <summary>Both of the above, and the swap chain accepted the colour space: HDR is on screen. False while
    /// <see cref="IsHdrTransfer"/> is true means the picture is tone-mapped to SDR.</summary>
    bool IsHdrOutput = false,
    /// <summary>10-bit decode (P010). Independent of HDR.</summary>
    bool IsTenBit = false,
    /// <summary>Pixel format in words, e.g. "10-bit P010".</summary>
    string VideoFormat = "",
    /// <summary>What the display is given: "HDR10", "SDR", or which of the two reasons we are tone-mapping.</summary>
    string HdrOutput = "",
    /// <summary>While Ripcord tone-maps HDR to SDR: the source peak its curve is using, in nits. Zero otherwise.</summary>
    double ToneMapPeakNits = 0,
    /// <summary>While Ripcord tone-maps HDR to SDR: the latest frame's measured peak, in nits. Zero otherwise.</summary>
    double FramePeakNits = 0,
    /// <summary>Audio frames decoded and submitted, cumulative. About 100/s at 480 samples per frame and 48 kHz.</summary>
    long AudioFramesDecoded = 0,
    /// <summary>Audio frames dropped by a decode or submit error.</summary>
    long AudioFramesSkipped = 0,
    /// <summary>Stream format and the device format it is being converted to, or why audio is silent.</summary>
    string AudioFormat = "");

/// <summary>
/// D3D12-backed decode pipeline over the native <see cref="VideoRenderer"/> (a composition swap chain).
/// Submissions never block: frames are queued and a background worker decodes and presents. All native
/// renderer access is serialized under one lock; resizes and display changes are published for the worker
/// to apply.
/// </summary>
public sealed class D3D12VideoDecodePipeline : IVideoDecodePipeline
{
    private readonly VideoRenderer _renderer = new();
    private readonly object _lock = new();

    private BlockingCollection<RenderJob>? _jobs;
    private Thread? _worker;
    private bool _initialized;
    private bool _decodeModeLogged;

    // Diagnostics for the on-screen readout. Written only on the decode worker, read lock-free by the UI.
    private long _decodedFrames;
    private long _presentedFrames;
    private long _lastPresentLatencyTicks; // demux→present latency of the most recently presented frame
    private long _workerLastDecodedTicks;  // worker-only: demux timestamp of the newest decoded frame in a burst
    private long _lastFrameUtcTicks;       // wall-clock of the last present, for the liveness/stall check

    private UpscaleMode _upscaleMode;

    public UpscaleMode UpscaleMode
    {
        get => _upscaleMode;
        set
        {
            _upscaleMode = value;
            // FsrFallback is the renderer's bicubic "sharp" filter; every other mode is bilinear.
            _renderer.SetUpscaleMode(value == UpscaleMode.FsrFallback ? 1 : 0);
        }
    }

    /// <summary>
    /// The active video decode path: 0 = software, 1 = hardware (DXVA) with CPU readback, 2 = hardware (DXVA)
    /// zero-copy (GPU-resident). Settles after the first few frames. Lock-free, safe to poll from the UI.
    /// </summary>
    public int DecodeMode => _initialized ? _renderer.DecodeMode : 0;

    /// <summary>
    /// Whether a picture has decoded, so a present draws one. The decoder's first submits produce none, and
    /// until one does the surface shows only what <see cref="RenderClear"/> last drew.
    /// </summary>
    public bool HasDecodedFrame => _initialized && _renderer.HasDecodedFrame;

    /// <summary>
    /// A lock-free snapshot of the pipeline's counters: cumulative frame counts, the encoded-frame backlog,
    /// and the demux-to-present latency of the most recent frame.
    /// </summary>
    public PipelineStats GetStats() => new(
        DecodedFrames: Interlocked.Read(ref _decodedFrames),
        PresentedFrames: Interlocked.Read(ref _presentedFrames),
        QueueDepth: _jobs?.Count ?? 0,
        PipelineLatencyMs: Volatile.Read(ref _lastPresentLatencyTicks) / (double)TimeSpan.TicksPerMillisecond,
        DecodeMode: DecodeMode,
        LastFrameUtcTicks: Volatile.Read(ref _lastFrameUtcTicks),
        DecodedWidth: _initialized ? (int)_renderer.DecodedWidth : 0,
        DecodedHeight: _initialized ? (int)_renderer.DecodedHeight : 0,
        ColorMatrix: _initialized ? _renderer.ColorMatrixDescription : string.Empty,
        Decoder: _initialized ? _renderer.DecoderDescription : string.Empty,
        DecoderDiagnostic: _initialized ? _renderer.DecoderDiagnostic : string.Empty,
        IsHdrTransfer: _initialized && _renderer.IsHdrTransfer,
        IsDisplayHdr: _initialized && _renderer.IsDisplayHdr,
        IsHdrOutput: _initialized && _renderer.IsHdrOutput,
        IsTenBit: _initialized && _renderer.IsTenBit,
        VideoFormat: _initialized ? _renderer.VideoFormatDescription : string.Empty,
        HdrOutput: _initialized ? _renderer.HdrOutputDescription : string.Empty,
        ToneMapPeakNits: _initialized ? _renderer.ToneMapPeakNits : 0,
        FramePeakNits: _initialized ? _renderer.FramePeakNits : 0,
        AudioFramesDecoded: Interlocked.Read(ref _audioFramesDecoded),
        AudioFramesSkipped: Interlocked.Read(ref _audioFramesSkipped),
        AudioFormat: AudioFormatDescription);

    /// <summary>Audio format, or why there is none. Read without the audio lock, so it may be one sample stale.</summary>
    private string AudioFormatDescription
        => _audioFailed || _audioFormat.Length > 0 ? _audioFormat : "waiting for audio";

    private static string Describe(int channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        _ => $"{channels}ch",
    };

    /// <summary>Raw IDXGISwapChain* for ISwapChainPanelNative association; 0 until started.</summary>
    public ulong SwapChainPointer
    {
        get
        {
            lock (_lock)
            {
                return _initialized ? _renderer.SwapChainPointer : 0;
            }
        }
    }

    /// <summary>
    /// Which GPU to create the device on. Set before <see cref="StartAsync"/>; a later change has no effect
    /// until the pipeline is recreated.
    /// </summary>
    public GpuSelection GpuSelection { get; set; } = GpuSelection.Auto;

    /// <summary>LUID of the adapter to pin when <see cref="GpuSelection"/> is <see cref="GpuSelection.Specific"/>.</summary>
    public ulong SpecificAdapterLuid { get; set; }

    /// <summary>
    /// The HWND the video is shown in, which decides whose HDR state the renderer reads. Set before
    /// <see cref="StartAsync"/>; 0 means the primary monitor. When the window moves to another monitor, call
    /// <see cref="DisplayChanged"/>.
    /// </summary>
    public ulong WindowHandle { get; set; }

    /// <summary>Description of the adapter actually in use, once started.</summary>
    public string ActiveAdapterDescription { get; private set; } = string.Empty;

    /// <summary>
    /// Raised once, on the decode worker, when the graphics device is lost (driver update, TDR, external GPU
    /// unplugged). Rendering stops; the owner must rebuild the pipeline and re-bind the swap chain.
    /// </summary>
    public event Action<int>? DeviceLost;

    /// <summary>
    /// True once started: an HDR10 stream can be shown on an SDR display, tone-mapped in the present shader.
    /// If the zero-copy path the shader needs is missing, <see cref="TenBitUnrenderable"/> is raised.
    /// </summary>
    public bool CanToneMapHdr
    {
        get
        {
            lock (_lock)
            {
                return _initialized;
            }
        }
    }

    /// <summary>
    /// The window's display takes HDR10 from this device (see <c>VideoRenderer.IsDisplayHdr</c>). False before
    /// <see cref="StartAsync"/>.
    /// </summary>
    public bool CanPresentHdr
    {
        get
        {
            lock (_lock)
            {
                return _initialized && _renderer.IsDisplayHdr;
            }
        }
    }

    /// <summary>
    /// Raised once when a 10-bit (HDR) stream cannot be drawn: no zero-copy path, or it failed mid-stream, and the
    /// readback path is 8-bit only. Raised on the decode worker, so a UI consumer must marshal. The picture
    /// stays blank until the session reconnects in SDR.
    /// </summary>
    public event Action? TenBitUnrenderable;

    private bool _tenBitUnrenderableSignalled;

    /// <summary>True once the graphics device has been lost. Nothing will render until recreated.</summary>
    public bool IsDeviceLost => _deviceLostSignalled;

    private bool _deviceLostSignalled;

    public Task StartAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _renderer.Initialize(
                (uint)Math.Max(1, config.Width),
                (uint)Math.Max(1, config.Height),
                GpuSelection,
                SpecificAdapterLuid,
                WindowHandle);

            // Set before any decode call: the MFT fixes its input type on first use. Must agree with the
            // launchSpec's videoCodec.
            _renderer.SetCodec(
                config.CodecPreference == VideoCodec.Hevc ? VideoCodecKind.Hevc : VideoCodecKind.H264);
            ActiveAdapterDescription = _renderer.ActiveAdapterDescription;
            _initialized = true;
        }

        // Unbounded: the worker decodes every queued frame (dropping one breaks the reference chain) and
        // presents only the newest. SubmitEncodedVideo caps the backlog.
        _jobs = new BlockingCollection<RenderJob>();
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "RipcordDecode" };
        _worker.Start();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Backlog depth (about 0.5 s at 60 fps) at which the queue is shed and the pipeline resynchronises on a
    /// fresh IDR.
    /// </summary>
    private const int MaxQueuedFrames = 30;

    /// <summary>
    /// Raised when the backlog was shed and a fresh IDR is needed. The owner wires this to the session's
    /// keyframe-request path, which rate-limits it.
    /// </summary>
    public event Action? KeyFrameRequested;

    /// <summary>True while frames are discarded until the next IDR. Cleared by the first keyframe.</summary>
    private volatile bool _awaitingKeyFrame;

    public void SubmitEncodedVideo(EncodedVideoFrame frame)
    {
        BlockingCollection<RenderJob>? jobs = _jobs;
        if (jobs is null)
        {
            return;
        }

        // Backlog too deep: shed it and resynchronise on the next IDR.
        if (jobs.Count >= MaxQueuedFrames)
        {
            while (jobs.TryTake(out RenderJob shed))
            {
                shed.Release();
            }

            if (!_awaitingKeyFrame)
            {
                _awaitingKeyFrame = true;
                RipcordEventSource.Log.BacklogResync(jobs.Count);
                KeyFrameRequested?.Invoke();
            }
        }

        // While resynchronising, drop everything up to the IDR.
        if (_awaitingKeyFrame)
        {
            if (!frame.IsKeyFrame)
            {
                return;
            }

            _awaitingKeyFrame = false;
        }

        // Pooled copy, to avoid a large-object-heap allocation per frame. The worker returns the buffer.
        int length = frame.Payload.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        frame.Payload.Span.CopyTo(buffer);
        VideoDump.Append(frame.Payload.Span);

        if (!jobs.TryAdd(RenderJob.Decode(buffer, length, frame.TimestampTicks, frame.IsKeyFrame)))
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Audio path (Opus -> float PCM -> device-format -> WASAPI). Lazily initialised on the first audio frame
    // and driven from the demuxer's audio callback thread (single-threaded via _audioLock).
    private readonly object _audioLock = new();
    private OpusAudioDecoder? _audioDecoder;
    private AudioFormatConverter? _audioConverter;
    private AudioOutput? _audioOutput;
    private readonly float[] _audioScratch = new float[5760 * 2]; // max Opus frame (120 ms @ 48 kHz), stereo
    private float[] _audioConverted = [];                          // reused device-format buffer (see AudioFormatConverter)
    private bool _audioReady;
    private bool _audioFailed;

    // Audio counters for the diagnostics readout.
    private long _audioFramesDecoded;
    private long _audioFramesSkipped;
    private string _audioFormat = string.Empty;

    public void SubmitEncodedAudio(EncodedAudioFrame frame)
    {
        lock (_audioLock)
        {
            if (_audioFailed)
            {
                return;
            }

            if (!_audioReady)
            {
                try
                {
                    _audioOutput = new AudioOutput();
                    _audioOutput.Start();
                    _audioDecoder = new OpusAudioDecoder(channels: 2); // PS5 audio is Opus stereo
                    _audioConverter = new AudioFormatConverter(_audioOutput.SampleRate, _audioOutput.Channels);
                    _audioReady = true;

                    // Compare the formats, not the rendered strings: the source string carries an "opus " prefix
                    // the device string does not.
                    bool converting = _audioOutput.SampleRate != OpusAudioDecoder.SampleRate
                                      || _audioOutput.Channels != _audioDecoder!.Channels;

                    string source = $"opus {OpusAudioDecoder.SampleRate / 1000} kHz {Describe(_audioDecoder!.Channels)}";
                    _audioFormat = converting
                        ? $"{source} \u2192 {_audioOutput.SampleRate / 1000} kHz {Describe(_audioOutput.Channels)}"
                        : source;
                }
                catch (Exception ex)
                {
                    _audioFailed = true; // don't retry every frame
                    _audioFormat = $"unavailable \u2014 {ex.Message}";
                    RipcordEventSource.Log.AudioInitFailed(ex.Message);
                    Debug.WriteLine($"[Ripcord] audio init failed: {ex.Message}");
                    return;
                }
            }

            try
            {
                int samplesPerChannel = _audioDecoder!.Decode(frame.Payload.Span, _audioScratch);
                if (samplesPerChannel <= 0)
                {
                    // Count a frame that decodes to nothing.
                    Interlocked.Increment(ref _audioFramesSkipped);
                    return;
                }

                // Converts into the reusable buffer: no per-frame allocation on the audio path.
                int written = _audioConverter!.Convert(
                    _audioScratch.AsSpan(0, samplesPerChannel * 2), samplesPerChannel, ref _audioConverted);
                _audioOutput!.SubmitFloatPcm(_audioConverted, written);
                Interlocked.Increment(ref _audioFramesDecoded);
            }
            catch (Exception ex)
            {
                // One bad packet must not stop audio.
                Interlocked.Increment(ref _audioFramesSkipped);
                RipcordEventSource.Log.AudioFrameSkipped(ex.Message);
                Debug.WriteLine($"[Ripcord] audio frame skipped: {ex.Message}");
            }
        }
    }

    /// <summary>Test hook: queue a BGRA frame to be drawn scaled to fill the surface.</summary>
    public void PresentBgra(byte[] bgra, int width, int height)
        => _jobs?.TryAdd(RenderJob.Bgra((byte[])bgra.Clone(), width, height));

    /// <summary>Test hook: clear the surface to a colour (runs on the worker).</summary>
    public void RenderClear(float red, float green, float blue)
        => _jobs?.TryAdd(RenderJob.Clear(red, green, blue));

    // Pending panel geometry, published by the UI thread and applied by the decode worker. The UI thread must
    // not take _lock, which the worker holds across a whole decode and present.
    private int _pendingWidth;
    private int _pendingHeight;
    private long _pendingScaleBits;   // two floats packed, so scale is published atomically as one write
    private int _geometryDirty;

    public void Resize(int width, int height)
    {
        Volatile.Write(ref _pendingWidth, Math.Max(1, width));
        Volatile.Write(ref _pendingHeight, Math.Max(1, height));
        Volatile.Write(ref _geometryDirty, 1);
    }

    /// <summary>Apply the panel's DPI composition scale so a physical-pixel back buffer presents 1:1.</summary>
    public void SetCompositionScale(float scaleX, float scaleY)
    {
        long packed = ((long)(uint)BitConverter.SingleToInt32Bits(scaleX) << 32)
                      | (uint)BitConverter.SingleToInt32Bits(scaleY);
        Volatile.Write(ref _pendingScaleBits, packed);
        Volatile.Write(ref _geometryDirty, 1);
    }

    // Pending display change, published and applied like the geometry above.
    private int _displayDirty;

    /// <summary>
    /// The window moved to another monitor. The renderer re-reads that display's HDR state before the next
    /// frame, and switches between HDR10 and tone-mapped SDR if the answer changed.
    /// </summary>
    public void DisplayChanged() => Volatile.Write(ref _displayDirty, 1);

    /// <summary>Apply a pending display change on the worker thread. Called with <see cref="_lock"/> held.</summary>
    private void ApplyPendingDisplay()
    {
        if (Interlocked.Exchange(ref _displayDirty, 0) != 0)
        {
            _renderer.RefreshPresentingDisplay(WindowHandle);
        }
    }

    /// <summary>
    /// Apply any pending resize or scale on the worker thread. Called with <see cref="_lock"/> held, at a
    /// frame boundary.
    /// </summary>
    private void ApplyPendingGeometry()
    {
        if (Interlocked.Exchange(ref _geometryDirty, 0) == 0)
        {
            return;
        }

        int width = Volatile.Read(ref _pendingWidth);
        int height = Volatile.Read(ref _pendingHeight);
        if (width > 0 && height > 0)
        {
            _renderer.Resize((uint)width, (uint)height);
        }

        long packed = Volatile.Read(ref _pendingScaleBits);
        if (packed != 0)
        {
            float scaleX = BitConverter.Int32BitsToSingle((int)(packed >> 32));
            float scaleY = BitConverter.Int32BitsToSingle((int)(packed & 0xFFFFFFFF));
            if (scaleX > 0 && scaleY > 0)
            {
                _renderer.SetCompositionScale(scaleX, scaleY);
            }
        }
    }

    private void WorkerLoop()
    {
        BlockingCollection<RenderJob>? jobs = _jobs;
        if (jobs is null)
        {
            return;
        }

        try
        {
            foreach (RenderJob job in jobs.GetConsumingEnumerable())
            {
                lock (_lock)
                {
                    if (!_initialized)
                    {
                        job.Release();
                        return;
                    }

                    if (_deviceLostSignalled)
                    {
                        job.Release(); // nothing can render; drain without decoding so memory stays bounded
                        continue;
                    }

                    try
                    {
                        ApplyPendingGeometry();
                        ApplyPendingDisplay();

                        // Decode this frame and everything else already queued, then present only the newest.
                        bool decoded = RunJob(job);
                        while (_initialized && jobs.TryTake(out RenderJob more))
                        {
                            decoded |= RunJob(more);
                        }

                        // The native side records device loss instead of throwing.
                        if (_renderer.IsDeviceLost)
                        {
                            SignalDeviceLost();
                            continue;
                        }

                        if (!_tenBitUnrenderableSignalled && _renderer.CannotRenderTenBit)
                        {
                            _tenBitUnrenderableSignalled = true;
                            Debug.WriteLine("[Ripcord] 10-bit stream cannot be drawn on this path; asking for SDR.");
                            TenBitUnrenderable?.Invoke();
                        }

                        if (decoded && _initialized)
                        {
                            _renderer.PresentLatestFrame();

                            // The decoder's first submits produce no picture, and the present draws nothing
                            // until one exists.
                            if (_renderer.HasDecodedFrame)
                            {
                                Interlocked.Increment(ref _presentedFrames);
                            }

                            Volatile.Write(ref _lastFrameUtcTicks, DateTime.UtcNow.Ticks);
                            if (_workerLastDecodedTicks != 0)
                            {
                                Volatile.Write(ref _lastPresentLatencyTicks, DateTime.UtcNow.Ticks - _workerLastDecodedTicks);
                            }

                            // Report the settled decode path once, after a frame has actually decoded: the
                            // decoder's first submits produce none.
                            if (!_decodeModeLogged && _renderer.HasDecodedFrame)
                            {
                                _decodeModeLogged = true;
                                int mode = _renderer.DecodeMode;
                                string path = mode switch
                                {
                                    2 => "hardware DXVA, zero-copy (GPU-resident)",
                                    1 => $"hardware DXVA, CPU readback (zero-copy fell back at: {_renderer.ZeroCopyDiagnostic()})",
                                    _ => "software",
                                };

                                RipcordEventSource.Log.DecodePathSettled(
                                    path,
                                    ActiveAdapterDescription,
                                    (int)_renderer.DecodedWidth,
                                    (int)_renderer.DecodedHeight);
                                Debug.WriteLine($"[Ripcord] video decode path: {path}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Device loss is terminal for this pipeline: report it once.
                        if (_renderer.IsDeviceLost)
                        {
                            SignalDeviceLost();
                        }
                        else
                        {
                            // One bad frame must not stop playback.
                            RipcordEventSource.Log.FrameSkipped(ex.Message);
                            Debug.WriteLine($"[RipcordDecode] frame skipped: {ex.Message}");
                        }
                    }
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // pipeline disposed
        }
    }

    /// <summary>
    /// Report device loss exactly once. Called from the decode worker; the event fires on that thread, so a UI
    /// consumer must marshal.
    /// </summary>
    private void SignalDeviceLost()
    {
        if (_deviceLostSignalled)
        {
            return;
        }

        _deviceLostSignalled = true;
        int reason = _renderer.DeviceRemovedReason;
        RipcordEventSource.Log.DeviceLost(reason);
        Debug.WriteLine($"[Ripcord] graphics device lost (0x{reason:X8}); pipeline must be recreated.");
        DeviceLost?.Invoke(reason);
    }

    /// <summary>Run one job. Returns true for a decode job, which the caller presents after draining the burst;
    /// the BGRA and clear test hooks present themselves. Always releases the job's pooled payload, including on
    /// failure.</summary>
    private bool RunJob(RenderJob job)
    {
        try
        {
            job.Execute(_renderer);
            if (job.Kind != JobKind.Decode)
            {
                return false;
            }

            Interlocked.Increment(ref _decodedFrames);
            _workerLastDecodedTicks = job.TimestampTicks; // newest decoded in the burst = the one we present
            return true;
        }
        finally
        {
            job.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _jobs?.CompleteAdding();
        Thread? worker = _worker;
        if (worker is not null)
        {
            await Task.Run(worker.Join).ConfigureAwait(false);
            _worker = null;
        }

        lock (_lock)
        {
            if (_initialized)
            {
                _initialized = false;

                // A throwing shutdown (after a device loss, say) must not skip the releases below.
                try
                {
                    _renderer.Shutdown();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Ripcord] renderer shutdown failed: {ex.Message}");
                }
            }
        }

        lock (_audioLock)
        {
            _audioOutput?.Dispose();
            _audioOutput = null;
            _audioReady = false;
        }

        // Return any payloads still queued at shutdown so the pool isn't left holding them.
        if (_jobs is not null)
        {
            while (_jobs.TryTake(out RenderJob pending))
            {
                pending.Release();
            }
        }

        _jobs?.Dispose();
        _jobs = null;
    }

    private enum JobKind { Decode, Bgra, Clear }

    private readonly struct RenderJob
    {
        private readonly JobKind _kind;
        private readonly byte[]? _data;
        private readonly int _length;   // valid bytes in _data (it may be a pooled buffer that is larger)
        private readonly bool _pooled;  // _data came from ArrayPool and must be returned after use
        private readonly int _width;
        private readonly int _height;
        private readonly float _r;
        private readonly float _g;
        private readonly float _b;
        private readonly long _timestampTicks;
        private readonly bool _isKeyFrame;

        private RenderJob(
            JobKind kind, byte[]? data, int length, bool pooled, int width, int height,
            float r, float g, float b, long timestampTicks, bool isKeyFrame)
        {
            _kind = kind;
            _data = data;
            _length = length;
            _pooled = pooled;
            _width = width;
            _height = height;
            _r = r;
            _g = g;
            _b = b;
            _timestampTicks = timestampTicks;
            _isKeyFrame = isKeyFrame;
        }

        public static RenderJob Decode(byte[] annexB, int length, long timestampTicks, bool isKeyFrame)
            => new(JobKind.Decode, annexB, length, pooled: true, 0, 0, 0, 0, 0, timestampTicks, isKeyFrame);

        public static RenderJob Bgra(byte[] bgra, int w, int h)
            => new(JobKind.Bgra, bgra, bgra.Length, pooled: false, w, h, 0, 0, 0, 0, false);

        public static RenderJob Clear(float r, float g, float b)
            => new(JobKind.Clear, null, 0, pooled: false, 0, 0, r, g, b, 0, false);

        public JobKind Kind => _kind;
        public byte[]? Data => _data;

        /// <summary>Demux timestamp of this frame (DateTime ticks), for measuring demux-to-present latency.</summary>
        public long TimestampTicks => _timestampTicks;

        /// <summary>Whether this access unit is an IDR, a safe resynchronisation point after a drop.</summary>
        public bool IsKeyFrame => _isKeyFrame;

        /// <summary>Return a pooled payload buffer. Safe to call on any job; a no-op for non-pooled ones.</summary>
        public void Release()
        {
            if (_pooled && _data is not null)
            {
                ArrayPool<byte>.Shared.Return(_data);
            }
        }

        public void Execute(VideoRenderer renderer)
        {
            switch (_kind)
            {
                case JobKind.Decode:
                    // Pass the valid length: _data may be a larger pooled buffer.
                    renderer.DecodeH264(_data!, (uint)_length); // decode-only; pipeline presents latest after draining
                    break;
                case JobKind.Bgra:
                    renderer.PresentBgra(_data!, (uint)_width, (uint)_height);
                    break;
                case JobKind.Clear:
                    renderer.RenderClear(_r, _g, _b);
                    break;
            }
        }
    }
}
