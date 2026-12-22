#pragma once
#include "Ripcord.Media.Interop.VideoRenderer.g.h"

#include <d3d12.h>
#include <d3d12sdklayers.h> // ID3D12Debug (not pulled in by d3d12.h)
#include <dxgi1_6.h>
#include <mfidl.h>
#include <mftransform.h>
#include <wrl/client.h>
#include <vector>

namespace winrt::Ripcord::Media::Interop::implementation
{
    struct VideoRenderer : VideoRendererT<VideoRenderer>
    {
        VideoRenderer() = default;
        ~VideoRenderer();

        void Initialize(
            uint32_t width,
            uint32_t height,
            Ripcord::Media::Interop::GpuSelection gpuSelection,
            uint64_t specificLuid,
            uint64_t windowHandle);
        void RefreshPresentingDisplay(uint64_t windowHandle);
        winrt::hstring ActiveAdapterDescription();
        bool IsDeviceLost();
        int32_t DeviceRemovedReason();
        uint64_t SwapChainPointer();
        void RenderClear(float red, float green, float blue);
        void PresentBgra(winrt::array_view<uint8_t const> bgra, uint32_t width, uint32_t height);
        void SubmitH264(winrt::array_view<uint8_t const> annexB);
        void DecodeH264(winrt::array_view<uint8_t const> annexB, uint32_t byteCount);
        void PresentLatestFrame();
        void Resize(uint32_t width, uint32_t height);
        void Shutdown();

        // Spatial upscale filter for the final present: 0 = bilinear, 1 = bicubic (sharper).
        void SetUpscaleMode(int32_t mode);

        // Counter the SwapChainPanel's DPI composition scale so a physical-pixel back buffer maps 1:1.
        void SetCompositionScale(float scaleX, float scaleY);

        // Which decode path is currently active: 0 = software, 1 = hardware (DXVA) with CPU readback,
        // 2 = hardware (DXVA) zero-copy (GPU-resident). Reflects the settled state after a few frames.
        int32_t DecodeMode();

        // Resolution the decoder is actually producing (0 before the first decoded frame).
        uint32_t DecodedWidth();
        uint32_t DecodedHeight();
        hstring ColorMatrixDescription();
        hstring VideoFormatDescription();
        hstring HdrOutputDescription();

        // IsHdrOutput is the only one that means HDR is on screen; the others describe the stream and the
        // display separately. See the IDL.
        bool IsHdrTransfer() const noexcept { return m_hdrTransfer; }
        bool IsDisplayHdr() const noexcept { return m_displayHdrCapable; }
        bool CannotRenderTenBit() const noexcept { return m_tenBitUnrenderable; }
        bool IsHdrOutput() const noexcept { return m_presentingHdr; }
        bool IsTenBit() const noexcept { return m_tenBitOutput; }
        double ToneMapPeakNits() const noexcept { return m_toneMapInShader ? m_toneMapSourcePeakNits.load() : 0.0; }
        double FramePeakNits() const noexcept { return m_toneMapInShader ? m_peakMeasuredNits.load() : 0.0; }
        void SetCodec(VideoCodecKind codec);
        hstring DecoderDescription();
        hstring DecoderDiagnostic();

        // If zero-copy fell back, a human-readable "<stage> (hr=0x........)" describing the first failing call;
        // empty/"none" if zero-copy never failed.
        winrt::hstring ZeroCopyDiagnostic();

        // True once at least one frame has been decoded and retained; the first submits produce none.
        bool HasDecodedFrame();

    private:
        // Three buffers: one shown, one queued, one to draw into. Two stalls the CPU on the compositor.
        static constexpr uint32_t FrameCount = 3;

        void CreateRenderTargets();
        void CreatePipeline();

        // Whether the display the window is on can accept HDR10. Probed at device creation and again by
        // RefreshPresentingDisplay when the window changes monitor. A user toggling "Use HDR" without moving
        // the window is not noticed mid-session.
        void ProbeDisplayHdr(IDXGIFactory1* factory);
        void EnsureFrameTexture(uint32_t width, uint32_t height);
        void UploadFrameTexture(const uint8_t* bgra, uint32_t width, uint32_t height);
        void PresentBgraInternal(const uint8_t* bgra, uint32_t width, uint32_t height);

        // Full pipeline drain. For resize, teardown and resource recreation only, never per frame.
        void WaitForGpu();

        // Per-frame bracket. BeginFrame throttles on the swap chain's frame-latency waitable object, waits for
        // this slot's prior GPU work to retire, and resets that slot's allocator. EndFrame submits, presents,
        // and records the slot's completion fence value.
        uint32_t BeginFrame();
        void EndFrame(uint32_t frameIndex);

        // Decode (Media Foundation decoder MFT, DXVA-accelerated when possible).
        void EnsureDecoder();
        bool TryEnableHardwareDecode();         // stand up a D3D11 device manager so the MFT decodes on the GPU
        bool CreateDecoderForCodec(VideoCodecKind codec);  // pick a synchronous decoder MFT for the codec
        bool ConfigureDecoderOutput();          // (re)negotiate NV12 output + size/stride after a stream change
        void AdoptOutputGeometry(IMFMediaType* type);  // size/aperture/matrix/stride from an output media type
        bool TryGeometryFromSample(IMFSample* produced); // measure the decoded surface when the type says nothing
        void DrainDecoderToLatest();            // pull out decoded frames, retain the newest NV12 (no present)

        // GPU NV12->RGB present path (the CPU-readback path): two planar textures (Y = R8, UV = R8G8)
        // sampled and colour-converted in the pixel shader, so no CPU conversion per frame.
        void CreateNv12Pipeline();
        void CreateUpscalePipeline();           // final-present pipeline with a selectable spatial filter
        void CreatePeakPipeline();              // the picture-peak measurement for the tone-map's source peak
        void ReadMeasuredPeak(uint32_t frameIndex);
        void RecordPeakMeasurement(uint32_t frameIndex);
        void EnsureNv12Textures(uint32_t width, uint32_t height);
        // Writes into the upload buffers belonging to `frameIndex` (one pair per in-flight frame, so an
        // earlier frame's copy is never overwritten). `codedHeight` locates the UV plane, which follows the
        // full coded Y plane; `width`/`height` are the visible extent to copy, offset by m_displayOffsetX/Y.
        void UploadNv12Textures(
            uint32_t frameIndex,
            const uint8_t* nv12,
            uint32_t stride,
            uint32_t codedHeight,
            uint32_t width,
            uint32_t height);
        void PresentNv12Latest();               // draw the retained (CPU-uploaded) NV12 frame via the GPU shader

        // Zero-copy path: the D3D11 decode device converts the decoder's output into a BGRA texture shared with
        // the D3D12 render device, synchronised by a shared fence, so the render path samples it with no CPU
        // readback. Best-effort: any failure keeps the pipeline on the CPU readback path for the session.
        bool TryCreateSharedFence();                        // one-time cross-API fence setup
        bool TryStoreZeroCopyFrame(IMFSample* produced);    // extract decoder texture, copy to shared, signal
        bool EnsureSharedDecodeTexture(ID3D11Texture2D* decoded); // (re)create the shared NV12 texture + SRVs
        void PresentSharedLatest();                         // draw the shared NV12 texture (waits on the fence)
        void RecordZeroCopyFailure(int stage, HRESULT hr);  // capture the first zero-copy failure for diagnostics

        Microsoft::WRL::ComPtr<ID3D12Device> m_device;
        Microsoft::WRL::ComPtr<ID3D12CommandQueue> m_commandQueue;
        Microsoft::WRL::ComPtr<IDXGISwapChain3> m_swapChain;
        Microsoft::WRL::ComPtr<ID3D12DescriptorHeap> m_rtvHeap;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_renderTargets[FrameCount];
        // One allocator per in-flight frame: an allocator cannot be reset while the GPU may still be executing
        // commands recorded from it.
        Microsoft::WRL::ComPtr<ID3D12CommandAllocator> m_commandAllocators[FrameCount];
        Microsoft::WRL::ComPtr<ID3D12GraphicsCommandList> m_commandList;
        Microsoft::WRL::ComPtr<ID3D12Fence> m_fence;

        // Fence value marking the end of each slot's submitted work; 0 = slot has nothing outstanding.
        uint64_t m_frameFenceValues[FrameCount] = {};

        // Signalled by DXGI when the presentation engine can accept another frame. BeginFrame waits on it.
        HANDLE m_frameLatencyWaitable = nullptr;

        // Creation flags, kept so ResizeBuffers preserves them: dropping the waitable-object flag on resize
        // invalidates the waitable handle.
        UINT m_swapChainFlags = 0;

        /// Note a possible device-lost HRESULT. Returns true if the device is now considered lost, in which
        /// case the render paths become no-ops rather than throwing on every frame.
        bool NoteDeviceLoss(HRESULT hr);

        winrt::hstring m_adapterDescription;
        bool m_deviceLost = false;
        bool m_shutDown = false;   // Shutdown has run; it runs once (see there)
        HRESULT m_deviceRemovedReason = S_OK;

        // BGRA graphics pipeline: fullscreen-triangle draw sampling a BGRA frame texture.
        Microsoft::WRL::ComPtr<ID3D12RootSignature> m_rootSignature;
        Microsoft::WRL::ComPtr<ID3D12PipelineState> m_pipelineState;
        Microsoft::WRL::ComPtr<ID3D12DescriptorHeap> m_srvHeap;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_frameTexture;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_frameUpload;
        D3D12_RESOURCE_STATES m_frameTextureState = D3D12_RESOURCE_STATE_COMMON;
        uint32_t m_frameTextureWidth = 0;
        uint32_t m_frameTextureHeight = 0;
        uint32_t m_frameUploadRowPitch = 0;

        // Decode state.
        Microsoft::WRL::ComPtr<IMFTransform> m_decoder;
        bool m_mfStarted = false;
        bool m_decoderProvidesSamples = false;
        uint32_t m_outputBufferSize = 0;
        uint32_t m_outputAlignment = 0;
        uint32_t m_decodeWidth = 0;             // coded size: rounded up to whole 16px macroblocks (1080 -> 1088)
        uint32_t m_decodeHeight = 0;
        uint32_t m_decodeStride = 0;            // NV12 row stride (MF_MT_DEFAULT_STRIDE; >= width, may be padded)

        // Codec and the resolved decoder. m_inputSubtype is the subtype GUID the MFT accepted (Annex B or
        // elementary stream).
        VideoCodecKind m_codec = VideoCodecKind::H264;
        GUID m_inputSubtype = GUID_NULL;
        // Swapped whole, never edited in place: the decode worker replaces it while the UI thread reads it.
        // Read and written only through std::atomic_load / std::atomic_store (this project builds as C++17,
        // which has no std::atomic<std::shared_ptr>). A move to C++20 must switch this to
        // std::atomic<std::shared_ptr>, because C++20 deprecates these free functions.
        std::shared_ptr<const std::wstring> m_decoderName;

        // Decode-loop observability: how many samples ProcessOutput actually yielded, its last result, and how
        // far geometry recovery got (see DecoderDiagnostic).
        std::atomic<uint64_t> m_producedSamples{ 0 };
        std::atomic<HRESULT> m_lastOutputHr{ S_OK };
        std::atomic<int32_t> m_geomStage{ 0 };

        // The decoder's output subtype as the worker last set it (its FOURCC, the GUID's first field), for
        // DecoderDiagnostic. 0 before one is set. The UI thread reads this instead of asking the decoder,
        // which the worker may be resetting.
        std::atomic<uint32_t> m_outputSubtypeFourcc{ 0 };

        // Codec actually detected in the bitstream, versus what was requested.
        bool m_codecDetected = false;
        std::atomic<bool> m_codecMismatch{ false };   // read by the UI thread (diagnostics)
        uint8_t m_firstNal0 = 0;
        uint8_t m_firstNal1 = 0;
        bool m_sawFirstPayload = false;
        uint8_t m_payloadHead[4] = {};
        int32_t m_detectAttempts = 0;

        // True when the decoder is producing P010 (10-bit). The zero-copy path handles it; the CPU readback
        // path's shader is 8-bit NV12 only and refuses it.
        std::atomic<bool> m_tenBitOutput{ false };   // read by the UI thread (diagnostics)
        bool m_toneMappedByDriver = false;

        // An HDR10 stream on an SDR display, tone-mapped by the present shader (HdrToneMap) instead of the driver:
        // the shared texture then holds PQ BT.2020 at 10 bits, and the swap chain stays SDR.
        std::atomic<bool> m_toneMapInShader{ false };   // read by the diagnostics string on the UI thread
        std::atomic<bool> m_tenBitUnrenderable{ false };   // read by the UI thread (diagnostics)

        // Which YCbCr matrix is in use: 0 = BT.601, 1 = BT.709. Read from MF_MT_YUV_MATRIX when the stream
        // signals one (m_yuvMatrixSignalled); otherwise defaulted by resolution, BT.709 from 720 rows up.
        int32_t m_yuvMatrix = 0;
        bool m_yuvMatrixSignalled = false;

        // Transfer function and primaries the stream signals, read from the decoder output type. Bit depth is
        // not a transfer function: a 10-bit stream can be plain BT.709. MFVideoTransFunc_Unknown /
        // MFVideoPrimaries_Unknown mean nothing was signalled; callers then fall back to their own defaults.
        uint32_t m_transferFunction = 0;   // MFVideoTransferFunction
        uint32_t m_videoPrimaries = 0;     // MFVideoPrimaries
        bool m_transferFunctionSignalled = false;
        bool m_videoPrimariesSignalled = false;

        // True when the stream's transfer function is an HDR one (PQ or HLG), not merely 10-bit. An HDR swap
        // chain is gated on this, not on m_tenBitOutput.
        std::atomic<bool> m_hdrTransfer{ false };   // read by the UI thread (diagnostics)

        // What the display can accept, as opposed to what the stream carries. Presenting HDR needs both.
        // m_displayMaxNits is DXGI's MaxLuminance, for diagnostics only: some GPU drivers tie it to the
        // brightness slider and report impossible values, so nothing may key off it.
        std::atomic<bool> m_displayHdrCapable{ false };   // read by the UI thread (diagnostics)
        float m_displayMaxNits = 0.0f;

        // The window the video is shown in, as an HWND, and whether its display's HDR state changed since the
        // video processor last applied a colour space. The flag sends the next frame through
        // EnsureSharedDecodeTexture's rebuild, which is where the output colour space is chosen.
        HWND m_window = nullptr;
        bool m_displayChanged = false;

        // The window's display is scanned out by a GPU other than this device's, so HDR is not presented to it.
        std::atomic<bool> m_displayOnOtherAdapter{ false };   // read by the UI thread (diagnostics)

        // The last back-buffer format switch's result: S_OK, or why it failed (shown in HdrOutputDescription).
        HRESULT m_reformatFailure = S_OK;

        // HdrOutputDescription without the back-buffer suffix.
        std::wstring HdrOutputSummary() const;

        // HDR static metadata carried by the stream (SMPTE ST 2086 mastering display + CTA-861.3 MaxCLL /
        // MaxFALL). Its presence distinguishes HDR-graded content from SDR content wrapped in a PQ container,
        // which the console also sends.
        bool m_hdrMetadataPresent = false;

        // The same question asked of the bitstream, because a Media Foundation decoder may not forward SEI
        // metadata: bitstream-yes / type-no means the decoder dropped it. Scanning stops once both are found
        // or the attempt budget runs out.
        bool m_seiMasteringDisplay = false;
        bool m_seiContentLightLevel = false;
        int32_t m_hdrSeiScanAttempts = 0;
        uint32_t m_maxCll = 0;                  // nits, max content light level
        uint32_t m_maxFall = 0;                 // nits, max frame-average light level
        uint32_t m_maxMasteringLuminance = 0;   // nits
        uint32_t m_minMasteringLuminance = 0;   // 0.0001 nit units, per the MF attribute

        // The back-buffer format, chosen at device creation and changed by RefreshPresentingDisplay when the
        // window moves between an HDR and an SDR display. The swap chain, the three pipeline RTVs, the
        // zero-copy intermediate and ResizeBuffers must all agree with it.
        //
        // R10G10B10A2 whenever the display is HDR-capable, even for SDR content, so the swap chain is not
        // rebuilt mid-stream when the transfer function turns out to be PQ.
        DXGI_FORMAT m_swapChainFormat = DXGI_FORMAT_B8G8R8A8_UNORM;

        // Both halves true: the stream carries HDR and the display accepts it. Drives the swap chain colour
        // space and whether the video processor tone-maps.
        std::atomic<bool> m_presentingHdr{ false };   // read by the UI thread (diagnostics)

        // Visible region within the coded frame (MF_MT_MINIMUM_DISPLAY_APERTURE). Everything downstream of the
        // decoder works in these dimensions, not the coded size.
        uint32_t m_displayWidth = 0;
        uint32_t m_displayHeight = 0;
        uint32_t m_displayOffsetX = 0;
        uint32_t m_displayOffsetY = 0;

        // Coded height of the retained readback frame, needed to locate its UV plane, which follows the full
        // coded Y plane.
        uint32_t m_latestCodedHeight = 0;
        int64_t m_sampleTime = 0;

        // DXVA hardware-decode backend for the MFT (D3D11-only; MF has no D3D12 backend). A decode device
        // only, never used for rendering. Absent means software decode.
        Microsoft::WRL::ComPtr<ID3D11Device> m_decodeD3d11Device;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> m_decodeD3d11Context;
        Microsoft::WRL::ComPtr<IMFDXGIDeviceManager> m_dxgiDeviceManager;
        UINT m_dxgiResetToken = 0;
        std::atomic<bool> m_hardwareDecode{ false };   // read by the UI thread (diagnostics)

        // Zero-copy (GPU-resident) decode state. m_zeroCopyDecode flips on once a frame is delivered this way;
        // m_zeroCopyDisabled sticks on after any failure, keeping the CPU readback path.
        bool m_zeroCopyDecode = false;
        bool m_zeroCopyDisabled = false;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_sharedDecodeTex;    // D3D12-side BGRA (VP output), shared
        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_sharedDecodeTex11; // same resource opened on the decode device

        // The D3D11 VideoProcessor converts the decoder's NV12 output to BGRA in the shared texture. BGRA
        // shares between D3D12 and D3D11 where planar NV12 does not.
        Microsoft::WRL::ComPtr<ID3D11VideoDevice> m_videoDevice;
        Microsoft::WRL::ComPtr<ID3D11VideoContext> m_videoContext;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorEnumerator> m_vpEnumerator;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessor> m_videoProcessor;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> m_vpOutputView;

        // Forward direction, D3D11 -> D3D12: "the VideoProcessor conversion for this frame is complete."
        Microsoft::WRL::ComPtr<ID3D12Fence> m_sharedFence;
        Microsoft::WRL::ComPtr<ID3D11Fence> m_sharedFence11;
        UINT64 m_sharedFenceValue = 0;   // monotonic value signalled by the D3D11 copy
        UINT64 m_latestFenceValue = 0;   // value the render path must wait for

        // Reverse direction, D3D12 -> D3D11: "the render path has finished reading the shared texture." It
        // stops the next VideoProcessorBlt from overwriting the texture mid-read.
        Microsoft::WRL::ComPtr<ID3D12Fence> m_readFence;
        Microsoft::WRL::ComPtr<ID3D11Fence> m_readFence11;
        UINT64 m_readFenceValue = 0;     // monotonic value signalled by the D3D12 render path
        bool m_decodePathLogged = false; // one-time debug log of the settled decode path
        int m_zeroCopyFailStage = 0;     // which zero-copy step first failed (0 = none)
        HRESULT m_zeroCopyFailHr = 0;    // its HRESULT
        uint32_t m_sharedTexWidth = 0;
        uint32_t m_sharedTexHeight = 0;

        // GPU NV12 present path resources + the most-recently-decoded frame (decode-all, present-latest).
        Microsoft::WRL::ComPtr<ID3D12RootSignature> m_nv12RootSignature;
        Microsoft::WRL::ComPtr<ID3D12PipelineState> m_nv12Pipeline;
        Microsoft::WRL::ComPtr<ID3D12DescriptorHeap> m_nv12SrvHeap; // [0]=Y (R8), [1]=UV (R8G8)

        // Final-present spatial upscale (samples the decode-res BGRA into the panel-res swap chain).
        Microsoft::WRL::ComPtr<ID3D12RootSignature> m_upscaleRootSignature;
        Microsoft::WRL::ComPtr<ID3D12PipelineState> m_upscalePipeline;

        // The picture-peak measurement (kPeakShaderSource): per-tile peaks into m_peakBuffer, copied to the slot's
        // readback buffer and read when that slot comes round again. Smoothed into the tone-map's source peak.
        Microsoft::WRL::ComPtr<ID3D12RootSignature> m_peakRootSignature;
        Microsoft::WRL::ComPtr<ID3D12PipelineState> m_peakPipeline;
        Microsoft::WRL::ComPtr<ID3D12DescriptorHeap> m_peakHeap;
        UINT m_peakDescriptorSize = 0;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_peakBuffer;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_peakReadback[FrameCount];
        bool m_peakReadbackPending[FrameCount] = {};
        double m_peakSmoothedNits = -1.0;
        std::chrono::steady_clock::time_point m_peakLastUpdate{};

        // Atomic because the diagnostics string reads it from the UI thread while the decode worker writes it.
        std::atomic<double> m_toneMapSourcePeakNits{ 1000.0 };
        std::atomic<double> m_peakMeasuredNits{ 0.0 };   // the latest raw measurement, for the diagnostics panel
        int32_t m_upscaleMode = 0; // 0 = bilinear, 1 = bicubic
        Microsoft::WRL::ComPtr<ID3D12Resource> m_texY;
        Microsoft::WRL::ComPtr<ID3D12Resource> m_texUV;
        // One upload buffer pair per in-flight frame (see UploadNv12Textures).
        Microsoft::WRL::ComPtr<ID3D12Resource> m_uploadY[FrameCount];
        Microsoft::WRL::ComPtr<ID3D12Resource> m_uploadUV[FrameCount];
        uint32_t m_nv12TexWidth = 0;
        uint32_t m_nv12TexHeight = 0;
        D3D12_RESOURCE_STATES m_nv12TexState = D3D12_RESOURCE_STATE_COMMON;
        uint32_t m_uploadYRowPitch = 0;
        uint32_t m_uploadUVRowPitch = 0;
        uint32_t m_srvDescriptorSize = 0;
        std::vector<uint8_t> m_latestNv12;      // retained newest decoded frame (Y plane then UV plane)
        uint32_t m_latestStride = 0;
        uint32_t m_latestWidth = 0;
        uint32_t m_latestHeight = 0;
        bool m_hasLatestFrame = false;

        uint32_t m_rtvDescriptorSize = 0;
        uint32_t m_width = 0;
        uint32_t m_height = 0;
        uint64_t m_fenceValue = 0;
        HANDLE m_fenceEvent = nullptr;
    };
}

namespace winrt::Ripcord::Media::Interop::factory_implementation
{
    struct VideoRenderer : VideoRendererT<VideoRenderer, implementation::VideoRenderer>
    {
    };
}
