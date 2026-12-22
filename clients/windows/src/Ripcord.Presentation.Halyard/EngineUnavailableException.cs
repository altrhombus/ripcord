namespace Ripcord.Presentation.Halyard;

/// <summary>
/// The Rust engine's library is missing, was built for another architecture, or disagrees with the bindings.
/// Thrown by <see cref="HalyardAppServices.Create"/>: every protocol seam runs on that engine and there is no
/// other, so the app cannot work and says so at start-up instead of failing seam by seam.
/// </summary>
public sealed class EngineUnavailableException : Exception
{
    public EngineUnavailableException(string reason)
        : base($"The Rust engine can't run: {reason}")
    {
        Reason = reason;
    }

    /// <summary>What went wrong, in the engine check's own words. Technical; shown small.</summary>
    public string Reason { get; }
}
