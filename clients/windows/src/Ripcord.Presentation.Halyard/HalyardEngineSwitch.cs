namespace Ripcord.Presentation.Halyard;

/// <summary>
/// Which protocol engine the seams run on: the Rust engine by default (since 2026-12-16), and the managed one for
/// <c>RIPCORD_ENGINE=managed</c>, or when the Rust engine can't load. The managed engine is the fallback for one
/// release and then leaves the app (docs/engine-plan.md, Phase 4).
///
/// <para>
/// A developer setting, never a user-facing control. Read once, by <see cref="HalyardAppServices.Create"/>, and
/// nothing else decides it: the seams are built from the answer and the graph never changes engine afterwards.
/// </para>
///
/// <para>
/// All four seams move. Seam 1 is <c>IConsoleScanner</c>, <c>IConsoleReachabilityProbe</c> and
/// <c>IConsoleWakeCoordinator</c>, the SRCH probe and the LAN wake; seam 2 is <c>IConsoleRegistrar</c>, PIN
/// pairing; seam 3 is the LAN route's <c>IStreamingSession</c>; seam 4 is the account route, its pairing's
/// association and its sessions, with the cloud half (signaling, the seed's delivery) still in .NET. mDNS and
/// the cloud wake stay managed whatever this says.
/// </para>
/// </summary>
public static class HalyardEngineSwitch
{
    public const string Variable = "RIPCORD_ENGINE";

    /// <summary>
    /// True unless <paramref name="setting"/> asks for the managed engine or the Rust engine isn't here. Unset,
    /// empty, <c>rust</c> and <c>native</c> (the plan's first name for it) all mean Rust; a value it doesn't know
    /// means the default too, and the trace says so.
    /// </summary>
    /// <param name="nativeProblem">Why the Rust engine cannot run, or null when it can. Asked only when wanted.</param>
    /// <param name="trace">Told which engine was chosen and, when the Rust engine was asked for and is missing, why not.</param>
    public static bool UseRust(string? setting, Func<string?> nativeProblem, Action<string>? trace)
    {
        ArgumentNullException.ThrowIfNull(nativeProblem);

        string value = setting?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value == "managed")
        {
            trace?.Invoke("engine: managed for discovery, wake, pairing and sessions, as asked");
            return false;
        }

        if (value is not ("" or "rust" or "native"))
        {
            trace?.Invoke($"engine: {Variable}={setting} is not a known engine; using the default, the Rust engine");
        }

        // Missing is a fall-back, not a failed start: the managed engine is complete for one more release, and an
        // app that will not open because a library didn't load helps nobody. The trace says why.
        if (nativeProblem() is { } problem)
        {
            trace?.Invoke($"engine: the Rust engine can't run ({problem}); using the managed engine");
            System.Diagnostics.Debug.WriteLine($"Ripcord: the Rust engine can't run: {problem}");
            return false;
        }

        trace?.Invoke("engine: the Rust engine for discovery, wake, pairing and sessions, LAN and account (seams 1 to 4)");
        return true;
    }
}
