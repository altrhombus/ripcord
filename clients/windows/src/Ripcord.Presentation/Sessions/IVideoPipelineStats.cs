namespace Ripcord.Presentation.Sessions;

/// <summary>
/// Read-only access to whatever is decoding and presenting video: the device seam the diagnostics overlay
/// reads. Creating and configuring the pipeline stays with the front end.
/// </summary>
public interface IVideoPipelineStats
{
    /// <summary>False before the pipeline exists or after it has been torn down. A normal state, not an error.</summary>
    bool IsReady { get; }

    /// <summary>The graphics adapter in use, in the form a user could repeat back in a bug report.</summary>
    string AdapterDescription { get; }

    /// <summary>Sample the current counters. Returns the default snapshot when <see cref="IsReady"/> is false.</summary>
    VideoPipelineSnapshot Read();
}
