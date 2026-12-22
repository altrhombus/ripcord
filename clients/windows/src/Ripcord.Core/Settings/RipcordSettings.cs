using System.Text.Json.Serialization;

using Ripcord.Core.Input;
using Ripcord.Core.Sessions;

namespace Ripcord.Core.Settings;

/// <summary>Which GPU to run decode/present on. Mirrors the native GpuSelection so Core stays host-neutral.</summary>
public enum GpuPreference
{
    /// <summary>A decode-capable adapter that drives a display, lowest-power first. On a hybrid laptop the panel
    /// hangs off the integrated GPU, so anything else adds a per-frame cross-adapter copy.</summary>
    Auto = 0,
    PreferEfficiency = 1,
    PreferPerformance = 2,
    Specific = 3,
}

/// <summary>How the player leaves a running stream with a controller.</summary>
public enum ExitGesture
{
    /// <summary>Start + Select + L1 + R1 together. It collides with no button the console needs, notably not
    /// the home (Guide) button.</summary>
    StartSelectShoulders = 0,

    /// <summary>Both sticks clicked together. Quicker, but some games bind L3+R3.</summary>
    BothSticksClicked = 1,

    /// <summary>No controller gesture; keyboard/pointer only.</summary>
    None = 2,
}

/// <summary>
/// Everything the user can tune. One record, so it can be handed around, compared, and persisted atomically.
/// </summary>
public sealed record RipcordSettings
{
    // Properties are `set`, not `init`, on purpose. The System.Text.Json source generator (see SettingsStore)
    // assigns every property of an all-`init` record, so one absent from the JSON becomes default(T) and a file
    // written by an older build resets every setting it does not mention.
    // `SettingsStoreTests.PartiallyUnknownFile_KeepsWhatItCanAndDefaultsTheRest` pins this.

    // ---- video ----

    /// <summary>Requested stream width. 1080p60 at 20 Mbps is the default.</summary>
    public int Width { get; set; } = 1920;

    public int Height { get; set; } = 1080;

    public int TargetFps { get; set; } = 60;

    /// <summary>
    /// The starting bitrate asked for. The console aims for about 97% of it and lowers its own rate if the network
    /// can't keep up.
    /// </summary>
    public int BitrateKbps { get; set; } = 20_000;

    /// <summary>
    /// H.264 by default. HEVC, and HDR with it, is a choice in Settings. A stored HEVC on a PC that can't decode
    /// it falls back to H.264 at connect (ConnectFlow).
    /// </summary>
    public VideoCodec Codec { get; set; } = VideoCodec.H264;

    /// <summary>
    /// Request HDR. Only meaningful with <see cref="VideoCodec.Hevc"/>, since HDR needs a 10-bit stream and the
    /// AVC path the console offers is 8-bit. Off by default. With the console's HDR on, the SDR stream it sends
    /// for an HDR game has its highlights clipped; the HDR stream does not, and is shown natively on an HDR
    /// display and tone-mapped on an SDR one.
    /// </summary>
    public bool RequestHdr { get; set; }

    public LatencyMode LatencyMode { get; set; } = LatencyMode.Balanced;

    public UpscaleMode UpscaleMode { get; set; } = UpscaleMode.None;

    /// <summary>
    /// Show the bandwidth controller's recommendation in the diagnostics panel. Despite the name, nothing acts on
    /// the recommendation, so it changes no stream. The console adjusts its own bitrate regardless.
    /// </summary>
    public bool AdaptiveQuality { get; set; } = true;

    /// <summary>
    /// Send our measured link quality and desired bitrate to the console (CONNECTION_QUALITY). Kept so a stored
    /// value still reads, but not acted on and not offered in Settings: the console did not follow the target in
    /// kbps or in bps. <see cref="ToSessionConfig"/> always sends false.
    /// </summary>
    public bool ReportConnectionQuality { get; set; }

    /// <summary>The default answer for the disconnect prompt's rest-mode checkbox and, when
    /// <see cref="ConfirmOnDisconnect"/> is off, the choice applied outright. Off by default.</summary>
    public bool RestConsoleOnDisconnect { get; set; }

    /// <summary>Ask before ending a stream, with a rest-mode choice. On by default. Turn off to leave
    /// instantly using <see cref="RestConsoleOnDisconnect"/> as the standing answer.</summary>
    public bool ConfirmOnDisconnect { get; set; } = true;

    /// <summary>Windows' navigation sounds while a controller is in use (never for the mouse or keyboard). On by
    /// default.</summary>
    public bool NavigationSounds { get; set; } = true;

    // ---- device ----

    public GpuPreference GpuPreference { get; set; } = GpuPreference.Auto;

    /// <summary>Adapter LUID, used only when <see cref="GpuPreference"/> is <see cref="GpuPreference.Specific"/>.</summary>
    public ulong GpuLuid { get; set; }

    // ---- input ----

    public ExitGesture ExitGesture { get; set; } = ExitGesture.StartSelectShoulders;

    /// <summary>
    /// The first-run setup this install has finished, or skipped: 0 for none. The setup shows while it is behind
    /// the current one (SetupFlow.CurrentVersion, in the presentation layer).
    /// </summary>
    public int SetupVersion { get; set; }

    /// <summary>The consoles page's "Xbox controllers need GameInput" notice was closed, so it stays closed.</summary>
    public bool GameInputNoticeClosed { get; set; }

    /// <summary>
    /// Consoles on the account the player said "Not now" to, by the account's id for them, space-separated, so
    /// the console list stops suggesting them (docs/console-flow.md). Read and written through
    /// <see cref="DismissedSuggestionIds"/> and <see cref="WithDismissedSuggestion"/>. A string, not a list,
    /// because the record's generated equality compares a list by reference. The ids are hex and never contain a
    /// space.
    /// </summary>
    public string DismissedSuggestions { get; set; } = string.Empty;

    /// <summary>The ids in <see cref="DismissedSuggestions"/>.</summary>
    public IReadOnlyList<string> DismissedSuggestionIds()
        => DismissedSuggestions.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>These settings with one more dismissed id, or unchanged if it is there already (case ignored).</summary>
    public RipcordSettings WithDismissedSuggestion(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return DismissedSuggestionIds().Contains(id.Trim(), StringComparer.OrdinalIgnoreCase)
            ? this
            : this with { DismissedSuggestions = string.Join(' ', [.. DismissedSuggestionIds(), id.Trim()]) };
    }

    /// <summary>These settings without that dismissed id, or unchanged if it isn't there (case ignored).</summary>
    public RipcordSettings WithoutDismissedSuggestion(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        IReadOnlyList<string> ids = DismissedSuggestionIds();
        return ids.Contains(id.Trim(), StringComparer.OrdinalIgnoreCase)
            ? this with
            {
                DismissedSuggestions = string.Join(
                    ' ', ids.Where(d => !string.Equals(d, id.Trim(), StringComparison.OrdinalIgnoreCase))),
            }
            : this;
    }

    /// <summary>Keyboard bindings and gamepad button remap.</summary>
    public InputBindings InputBindings { get; set; } = new();

    /// <summary>Stick deflection that counts as a direction when navigating the app's own UI.</summary>
    public double UiStickDeadzone { get; set; } = 0.5;

    // ---- presentation / diagnostics ----

    /// <summary>Enter fullscreen automatically when a stream starts.</summary>
    public bool FullScreenOnConnect { get; set; } = true;

    /// <summary>
    /// Show the diagnostics overlay from the start. Default false. Superseded by
    /// <see cref="DiagnosticsOnConnect"/> but still read and written, so the preference survives a move between
    /// builds in either direction. Read it through <see cref="DiagnosticsRungOnConnect"/>.
    /// </summary>
    public bool ShowDiagnosticsOverlay { get; set; }

    /// <summary>
    /// How much of the HUD a stream opens at. Null means "no answer in the file", distinct from
    /// <see cref="DiagnosticsRung.Hidden"/>, and lets the old bool supply one; it stops being null the first time
    /// the user touches the setting. A new nullable property, not a retyped bool: a file the store cannot parse
    /// falls back to defaults and loses every preference.
    /// </summary>
    public DiagnosticsRung? DiagnosticsOnConnect { get; set; }

    /// <summary>
    /// The rung a stream should open at: this build's answer if the file has one, otherwise the older build's
    /// bool, otherwise hidden.
    /// </summary>
    [JsonIgnore]
    public DiagnosticsRung DiagnosticsRungOnConnect =>
        DiagnosticsOnConnect ?? (ShowDiagnosticsOverlay ? DiagnosticsRung.Summary : DiagnosticsRung.Hidden);

    /// <summary>
    /// Set the rung, keeping the legacy bool in step for an older build reading this file.
    /// </summary>
    public RipcordSettings WithDiagnosticsRung(DiagnosticsRung rung)
    {
        RipcordSettings updated = this with
        {
            DiagnosticsOnConnect = rung,
            ShowDiagnosticsOverlay = rung != DiagnosticsRung.Hidden,
        };

        return updated;
    }

    /// <summary>
    /// Where the player has put the full diagnostics panel, or null for where it goes by itself (beside the picture
    /// where there is room, otherwise on the left). See <see cref="PanelFrame"/>.
    /// </summary>
    public PanelFrame? DiagnosticsPanelFrame { get; set; }

    /// <summary>Build the session configuration these settings describe.</summary>
    public SessionConfig ToSessionConfig()
        => new(
            Width,
            Height,
            TargetFps,
            BitrateKbps,
            Codec,
            LatencyMode,
            // Never from the stored value: the console ignored the report's target, and Settings has no switch
            // for it.
            ReportConnectionQuality: false,
            // HDR is gated on HEVC: an 8-bit AVC stream cannot carry it, and asking for a combination the console
            // cannot serve risks it declining the whole launchSpec.
            RequestHdr && Codec == VideoCodec.Hevc ? DynamicRange.Hdr : DynamicRange.Sdr,
            RestConsoleOnDisconnect);
}
