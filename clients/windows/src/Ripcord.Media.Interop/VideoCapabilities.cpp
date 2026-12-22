#include "pch.h"
#include "VideoCapabilities.h"
#include "CodecSubtypes.h"  // one place for the codec -> MF subtype mapping
#include "PresentingDisplay.h"  // one place for "which display is this window on"
#include "Ripcord.Media.Interop.VideoCapabilities.g.cpp"

#include <d3d12.h>
#include <d3d12video.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace winrt::Ripcord::Media::Interop::implementation
{
    namespace
    {
        /// A representative streaming resolution to probe with: capability is resolution-dependent.
        constexpr uint32_t kProbeWidth = 1920;
        constexpr uint32_t kProbeHeight = 1080;

        /// Create a D3D12 device on `adapter` (or the default when null) without keeping it alive.
        ComPtr<ID3D12Device> TryCreateDevice(IDXGIAdapter1* adapter)
        {
            ComPtr<ID3D12Device> device;
            if (FAILED(D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device))))
            {
                return nullptr;
            }

            return device;
        }

        bool DeviceSupportsH264Decode(ID3D12Device* device, uint32_t width, uint32_t height)
        {
            ComPtr<ID3D12VideoDevice> videoDevice;
            if (!device || FAILED(device->QueryInterface(IID_PPV_ARGS(&videoDevice))))
            {
                return false;
            }

            // Can this adapter decode this profile at this size, in NV12?
            D3D12_VIDEO_DECODE_CONFIGURATION config{};
            config.DecodeProfile = D3D12_VIDEO_DECODE_PROFILE_H264;
            config.BitstreamEncryption = D3D12_BITSTREAM_ENCRYPTION_TYPE_NONE;
            config.InterlaceType = D3D12_VIDEO_FRAME_CODED_INTERLACE_TYPE_NONE;

            D3D12_FEATURE_DATA_VIDEO_DECODE_SUPPORT support{};
            support.NodeIndex = 0;
            support.Configuration = config;
            support.Width = width;
            support.Height = height;
            support.DecodeFormat = DXGI_FORMAT_NV12;
            support.FrameRate = { 60, 1 };
            support.BitRate = 15'000'000;

            if (FAILED(videoDevice->CheckFeatureSupport(
                    D3D12_FEATURE_VIDEO_DECODE_SUPPORT, &support, sizeof(support))))
            {
                return false;
            }

            return (support.SupportFlags & D3D12_VIDEO_DECODE_SUPPORT_FLAG_SUPPORTED) != 0;
        }

        /// True for the Microsoft Basic Render Driver (WARP), which enumerates like a real adapter but cannot
        /// hardware-decode.
        bool IsSoftwareAdapter(const DXGI_ADAPTER_DESC1& desc)
        {
            return (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0;
        }
    }

    uint64_t VideoCapabilities::PackLuid(const LUID& luid)
    {
        return (static_cast<uint64_t>(static_cast<uint32_t>(luid.HighPart)) << 32)
             | static_cast<uint64_t>(luid.LowPart);
    }

    bool VideoCapabilities::AdapterDrivesADisplay(IDXGIAdapter1* adapter)
    {
        if (!adapter)
        {
            return false;
        }

        ComPtr<IDXGIOutput> output;
        return SUCCEEDED(adapter->EnumOutputs(0, &output)) && output != nullptr;
    }

    bool VideoCapabilities::AdapterSupportsH264Decode(IDXGIAdapter1* adapter, uint32_t width, uint32_t height)
    {
        ComPtr<ID3D12Device> device = TryCreateDevice(adapter);
        return device && DeviceSupportsH264Decode(device.Get(), width, height);
    }

    /// Whether a synchronous decoder MFT is registered for this codec. Counts registrations without
    /// activating one. SYNCMFT only, matching what the decode loop can drive (CreateDecoderForCodec in
    /// VideoRenderer.cpp).
    bool VideoCapabilities::IsCodecDecodeAvailable(VideoCodecKind codec)
    {
        // MFTEnumEx needs the MF platform up. MFStartup/MFShutdown are reference counted, so this neither
        // disturbs a renderer that already started the platform nor leaks it.
        const bool started = SUCCEEDED(MFStartup(MF_VERSION, MFSTARTUP_LITE));

        const RipcordCodecSupport::SubtypePair pair = RipcordCodecSupport::SubtypesFor(codec);
        const GUID subtypes[2]{ pair.Primary, pair.ElementaryStream };
        bool found = false;

        for (const GUID& subtype : subtypes)
        {
            MFT_REGISTER_TYPE_INFO inputInfo{ MFMediaType_Video, subtype };
            IMFActivate** activates = nullptr;
            UINT32 count = 0;

            HRESULT hr = MFTEnumEx(
                MFT_CATEGORY_VIDEO_DECODER,
                MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER,
                &inputInfo,
                nullptr,
                &activates,
                &count);

            if (activates)
            {
                for (UINT32 i = 0; i < count; ++i)
                {
                    activates[i]->Release();
                }

                CoTaskMemFree(activates);
            }

            if (SUCCEEDED(hr) && count > 0)
            {
                found = true;
                break;
            }
        }

        if (started)
        {
            MFShutdown();
        }

        return found;
    }

    // "Ready to show HDR right now", not "the panel supports HDR": DXGI reports
    // DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 only while Windows' "Use HDR" is on for the display.
    bool VideoCapabilities::IsHdrDisplayAvailable(uint64_t windowHandle)
    {
        ComPtr<IDXGIFactory1> factory;
        if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
        {
            return false;
        }

        return RipcordDisplay::DescribeDisplayForWindow(
            factory.Get(), reinterpret_cast<HWND>(static_cast<uintptr_t>(windowHandle))).Hdr;
    }

    bool VideoCapabilities::IsD3D12VideoDecodeSupported()
    {
        ComPtr<ID3D12Device> device = TryCreateDevice(nullptr);
        return device && DeviceSupportsH264Decode(device.Get(), kProbeWidth, kProbeHeight);
    }

    Windows::Foundation::Collections::IVectorView<Ripcord::Media::Interop::VideoAdapterInfo>
        VideoCapabilities::EnumerateAdapters()
    {
        std::vector<Ripcord::Media::Interop::VideoAdapterInfo> results;

        ComPtr<IDXGIFactory1> factory;
        if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
        {
            ComPtr<IDXGIAdapter1> adapter;
            for (UINT i = 0; SUCCEEDED(factory->EnumAdapters1(i, &adapter)); i++)
            {
                DXGI_ADAPTER_DESC1 desc{};
                if (FAILED(adapter->GetDesc1(&desc)))
                {
                    adapter.Reset();
                    continue;
                }

                Ripcord::Media::Interop::VideoAdapterInfo info{};
                info.Description = winrt::hstring{ desc.Description };
                info.Luid = PackLuid(desc.AdapterLuid);
                info.DedicatedVideoMemory = desc.DedicatedVideoMemory;
                info.DrivesADisplay = AdapterDrivesADisplay(adapter.Get());
                info.SupportsHardwareDecode = !IsSoftwareAdapter(desc)
                    && AdapterSupportsH264Decode(adapter.Get(), kProbeWidth, kProbeHeight);

                results.push_back(info);
                adapter.Reset();
            }
        }

        return winrt::single_threaded_vector<Ripcord::Media::Interop::VideoAdapterInfo>(std::move(results))
            .GetView();
    }

    ComPtr<IDXGIAdapter1> VideoCapabilities::ChooseAdapter(
        IDXGIFactory6* factory,
        Ripcord::Media::Interop::GpuSelection selection,
        uint64_t specificLuid,
        uint32_t width,
        uint32_t height,
        HWND window)
    {
        if (!factory)
        {
            return nullptr;
        }

        // Auto starts with the GPU that scans out the window's display. The passes below ask only "drives a
        // display", which is not "drives this display". Presenting from another adapter costs a cross-adapter
        // copy per frame, which can't carry HDR (VideoRenderer::ProbeDisplayHdr).
        if (selection == Ripcord::Media::Interop::GpuSelection::Auto && window)
        {
            const RipcordDisplay::PresentingDisplay display = RipcordDisplay::DescribeDisplayForWindow(factory, window);
            ComPtr<IDXGIAdapter1> adapter;
            for (UINT i = 0; display.Found && SUCCEEDED(factory->EnumAdapters1(i, &adapter)); i++)
            {
                DXGI_ADAPTER_DESC1 desc{};
                if (SUCCEEDED(adapter->GetDesc1(&desc))
                    && RipcordDisplay::SameAdapter(desc.AdapterLuid, display.Adapter)
                    && !IsSoftwareAdapter(desc)
                    && AdapterSupportsH264Decode(adapter.Get(), width, height))
                {
                    return adapter;
                }

                adapter.Reset();
            }
        }

        // Pinned by LUID: honour it exactly, and fall back to the default only if it is gone.
        if (selection == Ripcord::Media::Interop::GpuSelection::Specific)
        {
            ComPtr<IDXGIAdapter1> adapter;
            for (UINT i = 0; SUCCEEDED(factory->EnumAdapters1(i, &adapter)); i++)
            {
                DXGI_ADAPTER_DESC1 desc{};
                if (SUCCEEDED(adapter->GetDesc1(&desc)) && PackLuid(desc.AdapterLuid) == specificLuid)
                {
                    return adapter;
                }

                adapter.Reset();
            }

            return nullptr;
        }

        const DXGI_GPU_PREFERENCE preference =
            selection == Ripcord::Media::Interop::GpuSelection::PreferPerformance
                ? DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE
                : DXGI_GPU_PREFERENCE_MINIMUM_POWER;

        // Two passes for Auto: first require that the adapter also drives a display, then relax that so a
        // headless only-GPU still works.
        const bool requireDisplayFirst = selection == Ripcord::Media::Interop::GpuSelection::Auto;

        for (int pass = 0; pass < (requireDisplayFirst ? 2 : 1); pass++)
        {
            const bool requireDisplay = requireDisplayFirst && pass == 0;

            ComPtr<IDXGIAdapter1> adapter;
            for (UINT i = 0;
                 SUCCEEDED(factory->EnumAdapterByGpuPreference(i, preference, IID_PPV_ARGS(&adapter)));
                 i++)
            {
                DXGI_ADAPTER_DESC1 desc{};
                if (FAILED(adapter->GetDesc1(&desc)) || IsSoftwareAdapter(desc))
                {
                    adapter.Reset();
                    continue;
                }

                if (requireDisplay && !AdapterDrivesADisplay(adapter.Get()))
                {
                    adapter.Reset();
                    continue;
                }

                if (AdapterSupportsH264Decode(adapter.Get(), width, height))
                {
                    return adapter;
                }

                adapter.Reset();
            }
        }

        // Nothing matched: null means "let D3D12 choose", which is still better than refusing to start.
        return nullptr;
    }
}
