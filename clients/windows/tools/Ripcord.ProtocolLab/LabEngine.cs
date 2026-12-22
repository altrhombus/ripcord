using Ripcord.Protocol.Halyard.Native;

namespace Ripcord.ProtocolLab;

/// <summary>
/// <c>--engine native|managed</c>: which protocol engine a command runs on. Native, the Rust engine, is the
/// default wherever a command has it: those are the seam implementations the app runs. Managed is the retiring
/// .NET engine (docs/engine-plan.md, "Retiring the managed engine"), kept here for comparison runs until it is
/// deleted, and only when asked for.
///
/// <para>
/// The lab never falls back. A machine where the engine does not load is an error, and so is asking for native
/// on a command that has none, so a comparison can't quietly compare managed with itself.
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

    // True when --engine named one. Unset, a command with a native implementation runs it and the rest run as
    // they are; only an explicit native is refused where there is none.
    private static bool _asked;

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

        _asked = name is not null;
        switch (name?.ToLowerInvariant())
        {
            case "managed":
                Native = false;
                return [.. rest];
            case null or "native" or "rust":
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

        if (!hasNative && !_asked)
        {
            // Not an engine command (the cloud tier, sign-in): nothing to choose.
            Native = false;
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
        => $"  --engine native|managed         run on the Rust engine (the default) or the retiring managed one: {string.Join(", ", NativeCommands.Keys)}";
}
