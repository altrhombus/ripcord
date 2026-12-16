namespace Ripcord.Presentation.Halyard;

/// <summary>
/// Which protocol engine the seams moved so far run on: <c>RIPCORD_ENGINE=rust</c> for the Rust engine, anything
/// else (or nothing) for the managed one, which stays the default until each seam has met hardware
/// (docs/engine-plan.md, Phase 4).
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
    /// True when <paramref name="setting"/> asks for the Rust engine and it is here. <c>rust</c> is the documented
    /// value; <c>native</c>, the plan's first name for it, is read the same way.
    /// </summary>
    /// <param name="nativeProblem">Why the Rust engine cannot run, or null when it can. Asked only when wanted.</param>
    /// <param name="trace">Told which engine was chosen and, when the Rust engine was asked for and is missing, why not.</param>
    public static bool UseRust(string? setting, Func<string?> nativeProblem, Action<string>? trace)
    {
        ArgumentNullException.ThrowIfNull(nativeProblem);

        string value = setting?.Trim().ToLowerInvariant() ?? string.Empty;
        if (value is not ("rust" or "native"))
        {
            if (value is not ("" or "managed"))
            {
                trace?.Invoke($"engine: {Variable}={setting} is not a known engine; using the managed engine");
            }

            trace?.Invoke("engine: managed for discovery, wake, pairing and sessions");
            return false;
        }

        // Asked for and missing is a fall-back, not a failed start: the managed engine is complete, and an app
        // that will not open over a developer setting helps nobody. The trace says so for whoever asked.
        if (nativeProblem() is { } problem)
        {
            trace?.Invoke($"engine: {Variable}={setting}, but {problem}; using the managed engine");
            System.Diagnostics.Debug.WriteLine($"Ripcord: {Variable}={setting} ignored: {problem}");
            return false;
        }

        trace?.Invoke("engine: the Rust engine for discovery, wake, pairing and sessions, LAN and account (seams 1 to 4)");
        return true;
    }
}
