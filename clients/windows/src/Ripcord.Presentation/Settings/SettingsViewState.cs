using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Settings;

/// <summary>Whether one HDR prerequisite is met, unmet, or not knowable yet.</summary>
public enum HdrCheckState
{
    Met,
    Unmet,

    /// <summary>Not answerable here: the console's own HDR output cannot be known until a session runs.</summary>
    Unknown,
}

/// <summary>One row of the HDR readiness checklist.</summary>
/// <param name="Label">Names the requirement and stays constant; the state carries whether it is met.</param>
/// <param name="Hint">The remedy, or null when the row is met and there is nothing to do.</param>
public sealed record HdrCheck(HdrCheckState State, string Label, string? Hint);

/// <summary>
/// Everything the settings page shows, as one value the page projects whole.
/// </summary>
public sealed record SettingsViewState(
    // ---- video ----
    IReadOnlyList<string> ResolutionOptions,
    int ResolutionIndex,
    double BitrateMbps,
    string BitrateLabel,
    int UpscaleIndex,
    bool AdaptiveQuality,
    bool ReportConnectionQuality,

    // ---- codec and HDR ----
    IReadOnlyList<string> CodecOptions,
    int CodecIndex,
    bool CodecPickerEnabled,
    string CodecHelp,
    bool RequestHdr,
    bool HdrToggleEnabled,
    IReadOnlyList<HdrCheck> HdrChecks,
    string HdrHelp,

    /// <summary>
    /// The HDR row's own description: what it does, or, when the toggle is greyed out, why.
    /// </summary>
    string HdrDescription,

    // ---- gpu ----
    int GpuPreferenceIndex,
    bool AdapterPickerVisible,
    IReadOnlyList<string> AdapterOptions,
    int AdapterIndex,
    string AdapterWarning,
    bool AdapterWarningVisible,

    // ---- input ----
    bool KeyboardEnabled,
    string KeyboardSummary,
    int ExitGestureIndex,
    string ExitGestureDescription,
    double UiStickDeadzone,
    string DeadzoneLabel,
    bool NavigationSounds,

    // ---- session behaviour ----
    bool FullScreenOnConnect,
    bool ConfirmOnDisconnect,
    bool RestConsoleOnDisconnect,
    /// <summary>
    /// The rungs a stream can open at; <see cref="DiagnosticsIndex"/> is the chosen one. The only control a
    /// pad-only player has over the HUD.
    /// </summary>
    IReadOnlyList<string> DiagnosticsOptions,
    int DiagnosticsIndex,

    // ---- credential banner ----
    string CredentialTitle,
    string CredentialMessage,
    StatusTone CredentialTone,

    /// <summary>
    /// Set when something failed to load or save. Shown in place of the credential banner.
    /// </summary>
    string? LoadError,

    /// <summary>The error is a failed save, not a failed load.</summary>
    bool SaveFailed = false);
