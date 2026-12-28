using System.Runtime.CompilerServices;
using Ripcord.Engine.Native;

// The bindings pass pointers and blittable structs only, and the key-agreement callbacks return bool, which an
// [UnmanagedCallersOnly] method may do only with runtime marshalling off. The engine's bool is one byte, as
// .NET's is with it off.
[assembly: DisableRuntimeMarshalling]

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// Whether the Rust engine is here and is the one these bindings were generated for: docs/engine-plan.md's
/// rule 4, a layout check at load. Asked once, by the composition root, before anything native is built.
/// </summary>
public static unsafe class NativeEngine
{
    /// <summary>The ABI version the bindings were generated against (ripcord-ffi's RIPCORD_API_VERSION).</summary>
    public const uint ExpectedApiVersion = 10;

    private static readonly Lazy<string?> Problem = new(Check);

    /// <summary>True when the library loads and agrees with the bindings on the version and every struct.</summary>
    public static bool IsAvailable(out string? reason)
    {
        reason = Problem.Value;
        return reason is null;
    }

    /// <summary>A line for a trace: which engine this is.</summary>
    public static string Describe()
        => IsAvailable(out string? reason)
            ? $"the Rust engine, ABI {NativeMethods.ripcord_api_version()}"
                + (NativeMethods.ripcord_interop_constants_bundled() ? "" : ", built without the interop constants")
            : $"the Rust engine is unavailable: {reason}";

    /// <summary>Whether the library carries the interoperability constants. Without them nothing pairs or streams.</summary>
    public static bool HasInteropConstants => NativeMethods.ripcord_interop_constants_bundled();

    /// <summary>Every struct that crosses the boundary, with .NET's size for it.</summary>
    internal static (RipcordStructId Id, int Size)[] Layouts =>
    [
        (RipcordStructId.StreamHeader, sizeof(RipcordStreamHeader)),
        (RipcordStructId.DemuxSink, sizeof(RipcordDemuxSink)),
        (RipcordStructId.DemuxCounters, sizeof(RipcordDemuxCounters)),
        (RipcordStructId.EcdhBackend, sizeof(RipcordEcdhBackend)),
        (RipcordStructId.KatResult, sizeof(RipcordKatResult)),
        (RipcordStructId.ScriptedConsoleCounts, sizeof(RipcordScriptedConsoleCounts)),
        (RipcordStructId.ClientConfig, sizeof(RipcordClientConfig)),
        (RipcordStructId.ClientCallbacks, sizeof(RipcordClientCallbacks)),
        (RipcordStructId.ClientResult, sizeof(RipcordClientResult)),
        (RipcordStructId.ClientStats, sizeof(RipcordClientStats)),
        (RipcordStructId.InputState, sizeof(RipcordInputState)),
        (RipcordStructId.StreamInfo, sizeof(RipcordStreamInfo)),
        (RipcordStructId.Leg, sizeof(RipcordLeg)),
        (RipcordStructId.Peer, sizeof(RipcordPeer)),
        (RipcordStructId.Endpoint, sizeof(RipcordEndpoint)),
        (RipcordStructId.Random, sizeof(RipcordRandom)),
        (RipcordStructId.DiscoveredConsole, sizeof(RipcordDiscoveredConsole)),
        (RipcordStructId.PairingRecord, sizeof(RipcordPairingRecord)),
        (RipcordStructId.RegistResult, sizeof(RipcordRegistResult)),
    ];

    /// <summary>Each disagreement between the library and the bindings, in words; empty when they agree.</summary>
    internal static List<string> Mismatches()
    {
        var problems = new List<string>();
        uint api = NativeMethods.ripcord_api_version();
        if (api != ExpectedApiVersion)
        {
            problems.Add($"the library is ABI {api}, the bindings ABI {ExpectedApiVersion}");
        }

        foreach ((RipcordStructId id, int size) in Layouts)
        {
            int native = (int)NativeMethods.ripcord_struct_size((uint)id);
            if (native != size)
            {
                problems.Add($"{id}: the library says {native} bytes, .NET lays it out in {size}");
            }
        }

        return problems;
    }

    private static string? Check()
    {
        try
        {
            List<string> problems = Mismatches();
            return problems.Count == 0 ? null : string.Join("; ", problems);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Missing, a different engine, or the wrong architecture.
            return $"the library did not load ({ex.GetType().Name}: {ex.Message})";
        }
    }
}
