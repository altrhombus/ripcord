#pragma once

// Shared codec -> Media Foundation subtype mapping, used by VideoRenderer::CreateDecoderForCodec and
// VideoCapabilities::IsCodecDecodeAvailable so the two agree.
//
// The Annex B and "_ES" (elementary stream) subtypes are distinct GUIDs and an MFT registers for one or the
// other; callers try them in order.
//
// The namespace is not Ripcord::... because inside winrt::Ripcord::Media::Interop the name "Ripcord"
// resolves to winrt::Ripcord first.

namespace RipcordCodecSupport
{
    struct SubtypePair
    {
        GUID Primary;
        GUID ElementaryStream;
    };

    inline SubtypePair SubtypesFor(winrt::Ripcord::Media::Interop::VideoCodecKind codec)
    {
        if (codec == winrt::Ripcord::Media::Interop::VideoCodecKind::Hevc)
        {
            return { MFVideoFormat_HEVC, MFVideoFormat_HEVC_ES };
        }

        return { MFVideoFormat_H264, MFVideoFormat_H264_ES };
    }
}
