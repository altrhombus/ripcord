using Ripcord.Protocol.Halyard.Native;

namespace Ripcord.ProtocolLab;

/// <summary>
/// <c>--engine managed|native</c>: which protocol engine a command runs on, the lab's counterpart of the app's
/// <c>RIPCORD_ENGINE</c> (docs/engine-plan.md, Phase 4). Managed is the default. Native runs the same seam
/// implementations the app runs under <c>RIPCORD_ENGINE=rust</c>, so running a command once each way compares
/// what the app would do on each.
///
/// <para>
/// Unlike the app, the lab never falls back. Asked for native, a command that has no native implementation
/// yet, or a machine where the engine does not load, is an error, so a comparison can't quietly compare
/// managed with itself.
/// </para>
/// </summary>
internal static class LabEngine
{
    /// <summary>The commands with a native implementation, and the seam or engine part each one runs.</summary>
    private static readonly Dictionary<string, string> NativeCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["discover"] = "seam 1: the engine builds each SRCH and reads each reply",
        ["register"] = "seam 2: the engine's PIN registration, as the app's NativeConsoleRegistrar",
        ["connect"] = "seam 3: the engine's LAN session, as the app's NativeStreamingSession",
        ["account-pair"] = "seam 4: the engine's account-route association and registration, as the app's",
        ["accountpair"] = "seam 4: the engine's account-route association and registration, as the app's",
        ["account-connect"] = "seam 4: the engine's account-route session, as the app's",
        ["accountconnect"] = "seam 4: the engine's account-route session, as the app's",
        ["replay"] = "the engine's stream demuxer, passthrough",
    };

    public static bool Native { get; private set; }

    /// <summary>Removes <c>--engine &lt;name&gt;</c> (or <c>--engine=&lt;name&gt;</c>) from <paramref name="args"/>; null on a bad value.</summary>
    public static string[]? Install(string[] args)
    {
        var rest = new List<string>(args.Length);
        string? name = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--engine")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("--engine needs a value: managed or native");
                    return null;
                }

                name = args[++i];
            }
            else if (args[i].StartsWith("--engine=", StringComparison.Ordinal))
            {
                name = args[i]["--engine=".Length..];
            }
            else
            {
                rest.Add(args[i]);
            }
        }

        switch (name?.ToLowerInvariant())
        {
            case null or "managed":
                Native = false;
                return [.. rest];
            case "native" or "rust":
                Native = true;
                return [.. rest];
            default:
                Console.Error.WriteLine($"unknown engine: {name} (managed or native)");
                return null;
        }
    }

    /// <summary>
    /// Before <paramref name="command"/> runs: says which engine it runs on, for a command that has both, and
    /// refuses native where there is none. False means stop; the reason has been printed.
    /// </summary>
    public static bool Check(string command)
    {
        bool hasNative = NativeCommands.TryGetValue(command, out string? part);
        if (!Native)
        {
            if (hasNative)
            {
                Console.WriteLine("engine: managed");
            }

            return true;
        }

        if (!hasNative)
        {
            Console.Error.WriteLine(
                $"{command} has no native implementation yet; --engine native runs {string.Join(", ", NativeCommands.Keys)}");
            return false;
        }

        if (!NativeEngine.IsAvailable(out string? reason))
        {
            Console.Error.WriteLine($"--engine native: {reason}");
            return false;
        }

        Console.WriteLine($"engine: {NativeEngine.Describe()} ({part})");
        return true;
    }

    /// <summary>The usage lines for the switch.</summary>
    public static string Usage
        => $"  --engine managed|native         run on the managed engine (the default) or the Rust one: {string.Join(", ", NativeCommands.Keys)}";
}
