using Ripcord.Protocol.Halyard.Native;

namespace Ripcord.ProtocolLab;

/// <summary>
/// Says which engine part a command runs, and refuses to start one when the Rust engine does not load. The
/// lab has one engine; <c>--engine native</c> is still accepted, and <c>--engine managed</c> is an error.
/// </summary>
internal static class LabEngine
{
    /// <summary>The commands that run the engine, and the seam or engine part each one runs.</summary>
    private static readonly Dictionary<string, string> EngineCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["discover"] = "seam 1: the engine builds each SRCH and reads each reply",
        ["register"] = "seam 2: the engine's PIN registration, as the app's NativeConsoleRegistrar",
        ["connect"] = "seam 3: the engine's LAN session, as the app's NativeStreamingSession",
        ["accountpair"] = "seam 4: the engine's account-route association and registration, as the app's",
        ["accountconnect"] = "seam 4: the engine's account-route session, as the app's",
        ["replay"] = "the engine's stream demuxer, passthrough",
    };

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
                    Console.Error.WriteLine("--engine needs a value, and native is the only one");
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

        if (name?.ToLowerInvariant() is null or "native" or "rust")
        {
            return [.. rest];
        }

        Console.Error.WriteLine(name.Equals("managed", StringComparison.OrdinalIgnoreCase)
            ? "the managed engine has been removed; the lab runs the Rust engine"
            : $"unknown engine: {name}");
        return null;
    }

    /// <summary>
    /// Before <paramref name="command"/> runs: for one that runs the engine, says which engine it is. False
    /// means the engine does not load; the reason has been printed.
    /// </summary>
    public static bool Check(string command)
    {
        if (!EngineCommands.TryGetValue(command, out string? part))
        {
            return true;
        }

        if (!NativeEngine.IsAvailable(out string? reason))
        {
            Console.Error.WriteLine($"the Rust engine can't run: {reason}");
            return false;
        }

        Console.WriteLine($"engine: {NativeEngine.Describe()} ({part})");
        return true;
    }
}
