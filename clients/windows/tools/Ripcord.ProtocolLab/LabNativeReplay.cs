using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ripcord.Engine.Native;

// The demux sink's video callback takes a bool, which an [UnmanagedCallersOnly] method may do only with runtime
// marshalling off, as in the Native project and the harness. The lab declares no P/Invokes of its own.
[assembly: DisableRuntimeMarshalling]

namespace Ripcord.ProtocolLab;

/// <summary>What a replay reassembled.</summary>
internal readonly record struct ReplayCounts(int Video, int Audio, int Control);

/// <summary>
/// <c>replay --engine native</c>: the packets through the engine's passthrough demuxer
/// (<c>ripcord_stream_demux_new_passthrough</c>), hosted the way docs/engine-plan.md's Phase 4 hosts a session:
/// <c>[UnmanagedCallersOnly]</c> statics, with a <see cref="GCHandle"/> to the counts as the user pointer. One
/// thread, and the demuxer is freed before the handle.
/// </summary>
internal static unsafe class LabNativeReplay
{
    private sealed class Sink(bool printFrames)
    {
        public readonly bool PrintFrames = printFrames;
        public int Video, Audio, Control;
    }

    public static ReplayCounts Demux(IReadOnlyList<byte[]> packets, bool printFrames)
    {
        var counts = new Sink(printFrames);
        GCHandle handle = GCHandle.Alloc(counts);
        RipcordStreamDemux* demux = NativeMethods.ripcord_stream_demux_new_passthrough();
        if (demux == null)
        {
            handle.Free();
            throw new InvalidOperationException("the engine would not build a demuxer");
        }

        try
        {
            var sink = new RipcordDemuxSink
            {
                user = (void*)GCHandle.ToIntPtr(handle),
                video_frame = &OnVideo,
                audio_frame = &OnAudio,
                control_packet = &OnControl,
            };
            int refused = 0;
            foreach (byte[] packet in packets)
            {
                fixed (byte* p = packet)
                {
                    if (NativeMethods.ripcord_stream_demux_ingest(demux, p, (nuint)packet.Length, &sink) != RipcordStatus.Ok)
                    {
                        refused++;
                    }
                }
            }

            if (refused > 0)
            {
                Console.WriteLine($"  the engine refused {refused} packet(s)");
            }

            return new ReplayCounts(counts.Video, counts.Audio, counts.Control);
        }
        finally
        {
            NativeMethods.ripcord_stream_demux_free(demux);
            handle.Free();
        }
    }

    private static Sink From(void* user) => (Sink)GCHandle.FromIntPtr((nint)user).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnVideo(void* user, byte* data, nuint length, bool isKeyframe)
    {
        Sink sink = From(user);
        sink.Video++;
        if (sink.PrintFrames) Console.WriteLine($"  video frame: {length} bytes, key={isKeyframe}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAudio(void* user, byte* data, nuint length)
    {
        Sink sink = From(user);
        sink.Audio++;
        if (sink.PrintFrames) Console.WriteLine($"  audio frame: {length} bytes");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnControl(void* user, RipcordStreamHeader* header, byte* data, nuint length)
        => From(user).Control++;
}
