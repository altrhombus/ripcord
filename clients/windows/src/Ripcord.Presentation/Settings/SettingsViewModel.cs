using Ripcord.Core.Consoles;
using Ripcord.Core.Input;
using Ripcord.Core.Sessions;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Threading;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Settings;

/// <summary>
/// The settings page's state and its save policy. The draft record is the truth; saving never reads controls.
/// Every setter is a no-op when the value is already held, which makes the change events XAML raises while
/// parsing and while this state is projected onto controls harmless. Do not add a loading flag.
/// </summary>
public sealed class SettingsViewModel : ObservableState<SettingsViewState>
{
    private readonly ISettingsStore _store;
    private readonly IPairedConsoleStore _consoles;
    private readonly IVideoCapabilitiesProbe _capabilities;

    private RipcordSettings _draft = new();

    // Probed once and remembered: each is a native query, and two of them are cheap only by comparison.
    private bool _hevcAvailable;
    private bool _displayHdr;

    // Enumerated lazily (EnsureAdaptersAsync): building the list creates and destroys a D3D12 device per adapter.
    private IReadOnlyList<VideoAdapterOption>? _adapters;

    private string? _loadError;
    private bool _saveFailed;
    private string? _adapterError;

    /// <summary>The resolutions offered: the only place an index is paired with a geometry.</summary>
    private static readonly (int Width, int Height, int Fps)[] Resolutions =
    [
        (1920, 1080, 60),
        (1920, 1080, 30),
        (1280, 720, 60),
        (1280, 720, 30),
        (960, 540, 60),
    ];

    /// <summary>
    /// Labels for <see cref="Resolutions"/>, in the same index order. A property, like every option table
    /// below: a static array would fix the strings to the culture current when the type was first touched.
    /// </summary>
    private static string[] ResolutionLabels =>
    [
        Strings.Settings_Resolution1080p60,
        Strings.Settings_Resolution1080p30,
        Strings.Settings_Resolution720p60,
        Strings.Settings_Resolution720p30,
        Strings.Settings_Resolution540p60,
    ];

    /// <summary>Index of the 1080p60 entry, the default, used when the stored geometry matches no offered row.</summary>
    private const int DefaultResolutionIndex = 0;

    private static string H264Label => Strings.Settings_CodecH264;

    private static string HevcLabel => Strings.Settings_CodecHevc;

    private static string[] UpscaleOptions => [Strings.Settings_UpscaleSmooth, Strings.Settings_UpscaleSharp];

    private static string[] GpuOptions =>
    [
        Strings.Settings_GpuAutomatic,
        Strings.Settings_GpuBatteryLife,
        Strings.Settings_GpuPerformance,
        Strings.Settings_GpuSpecific,
    ];

    private static string[] ExitGestureOptions =>
    [
        Strings.Settings_ExitGestureShoulders,
        Strings.Settings_ExitGestureSticks,
        Strings.Settings_ExitGestureKeyboard,
    ];

    public SettingsViewModel(
        ISettingsStore store,
        IPairedConsoleStore consoles,
        IVideoCapabilitiesProbe capabilities,
        IUiDispatcher dispatcher)
        : base(dispatcher)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _consoles = consoles ?? throw new ArgumentNullException(nameof(consoles));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
    }

    /// <summary>The labels a front end needs to fill its pickers, in index order.</summary>
    public static IReadOnlyList<string> UpscaleLabels => UpscaleOptions;

    public static IReadOnlyList<string> GpuLabels => GpuOptions;

    public static IReadOnlyList<string> ExitGestureLabels => ExitGestureOptions;

    /// <summary>
    /// Read the stored settings and probe what this machine can do. Never throws: a probe that fails counts
    /// as "not available", and a store that cannot be read sets the load error.
    /// </summary>
    public async Task LoadAsync()
    {
        // The stored settings first and synchronously, so the page never renders defaults while the probes run.
        Mutate(() =>
        {
            _loadError = null;
            _saveFailed = false;

            try
            {
                _draft = _store.Current;
            }
            catch (Exception ex)
            {
                _loadError = ex.Message;
                _draft = new RipcordSettings();
            }
        });

        // Then the capabilities, which are native and must not run on the UI thread (IVideoCapabilitiesProbe).
        bool hevc = await ProbeAsync(_capabilities.IsHevcDecodeAvailableAsync).ConfigureAwait(false);
        bool hdr = await ProbeAsync(_capabilities.IsHdrDisplayAvailableAsync).ConfigureAwait(false);

        Mutate(() =>
        {
            _hevcAvailable = hevc;
            _displayHdr = hdr;

            // HDR needs HEVC. The draft is corrected, not only the toggle, so the next save does not store
            // a codec this machine cannot decode.
            if (!_hevcAvailable && (_draft.Codec == VideoCodec.Hevc || _draft.RequestHdr))
            {
                _draft = _draft with { Codec = VideoCodec.H264, RequestHdr = false };
            }
        });

        if (_draft.GpuPreference == GpuPreference.Specific)
        {
            await EnsureAdaptersAsync().ConfigureAwait(false);
        }
    }

    // ---- setters -------------------------------------------------------------------------------
    //
    // Each takes the value the user chose, not an event, and is a no-op when that value is already held.

    public void SetResolution(int index) => Apply(() =>
    {
        (int width, int height, int fps) = Resolutions[Math.Clamp(index, 0, Resolutions.Length - 1)];
        return _draft with { Width = width, Height = height, TargetFps = fps };
    });

    public void SetBitrateMbps(double mbps)
        => Apply(() => _draft with { BitrateKbps = (int)Math.Round(mbps * 1000) });

    public void SetUpscale(int index)
        => Apply(() => _draft with { UpscaleMode = index == 1 ? UpscaleMode.FsrFallback : UpscaleMode.None });

    public void SetAdaptiveQuality(bool on) => Apply(() => _draft with { AdaptiveQuality = on });

    public void SetReportConnectionQuality(bool on) => Apply(() => _draft with { ReportConnectionQuality = on });

    /// <summary>Choose a codec. Switching away from HEVC also clears the HDR request, in the same record.</summary>
    public void SetCodec(int index) => Apply(() =>
    {
        bool hevc = index == 1 && _hevcAvailable;
        return _draft with
        {
            Codec = hevc ? VideoCodec.Hevc : VideoCodec.H264,
            RequestHdr = hevc && _draft.RequestHdr,
        };
    });

    public void SetRequestHdr(bool on) => Apply(() => _draft with { RequestHdr = on && HdrSelectable });

    /// <summary>
    /// Choose how the GPU is picked. The preference applies immediately; the task completes once the adapter
    /// list has been fetched, which only "a specific GPU" needs.
    /// </summary>
    public async Task SetGpuPreferenceAsync(int index)
    {
        var preference = (GpuPreference)Math.Clamp(index, 0, GpuOptions.Length - 1);

        // A pinned LUID is dropped when the preference stops being "specific", so no stale adapter id is saved.
        Apply(() => _draft with
        {
            GpuPreference = preference,
            GpuLuid = preference == GpuPreference.Specific ? _draft.GpuLuid : 0,
        });

        if (preference == GpuPreference.Specific)
        {
            await EnsureAdaptersAsync().ConfigureAwait(false);
        }
    }

    public void SetAdapter(int index) => Apply(() =>
    {
        IReadOnlyList<VideoAdapterOption> adapters = _adapters ?? [];
        ulong luid = index >= 0 && index < adapters.Count ? adapters[index].Luid : 0;
        return _draft with { GpuLuid = luid };
    });

    public void SetKeyboardEnabled(bool on)
        => Apply(() => _draft with { InputBindings = _draft.InputBindings with { KeyboardEnabled = on } });

    /// <summary>
    /// Accept edited bindings from the rebinding dialog. The keyboard toggle lives in the same record and
    /// keeps its current state.
    /// </summary>
    public void SetInputBindings(InputBindings bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        Apply(() => _draft with
        {
            InputBindings = bindings with { KeyboardEnabled = _draft.InputBindings.KeyboardEnabled },
        });
    }

    public void SetExitGesture(int index)
        => Apply(() => _draft with
        {
            ExitGesture = (ExitGesture)Math.Clamp(index, 0, ExitGestureOptions.Length - 1),
        });

    public void SetDeadzone(double value) => Apply(() => _draft with { UiStickDeadzone = value });

    public void SetFullScreenOnConnect(bool on) => Apply(() => _draft with { FullScreenOnConnect = on });

    public void SetConfirmOnDisconnect(bool on) => Apply(() => _draft with { ConfirmOnDisconnect = on });

    public void SetNavigationSounds(bool on) => Apply(() => _draft with { NavigationSounds = on });

    public void SetRestOnDisconnect(bool on) => Apply(() => _draft with { RestConsoleOnDisconnect = on });

    /// <summary>
    /// Pick how much of the HUD a stream opens at. Goes through
    /// <see cref="RipcordSettings.WithDiagnosticsRung"/> so the legacy bool stays in step.
    /// </summary>
    public void SetDiagnosticsRung(int index) => Apply(
        () => _draft.WithDiagnosticsRung(DiagnosticsRungs[Math.Clamp(index, 0, DiagnosticsRungs.Length - 1)]));

    // ---- internals -----------------------------------------------------------------------------

    /// <summary>The rungs offered, in the order they are shown. Index into this, never cast.</summary>
    private static readonly DiagnosticsRung[] DiagnosticsRungs =
        [DiagnosticsRung.Hidden, DiagnosticsRung.Summary, DiagnosticsRung.Full];

    private static readonly string[] DiagnosticsLabels =
    [
        Strings.Settings_DiagnosticsOff,
        Strings.Settings_DiagnosticsSummary,
        Strings.Settings_DiagnosticsFull,
    ];

    /// <summary>Adopt a new draft and persist it, only if it differs. The one place a save happens.</summary>
    private void Apply(Func<RipcordSettings> next) => Mutate(() =>
    {
        RipcordSettings candidate = next();
        if (candidate == _draft)
        {
            return;
        }

        _draft = candidate;

        try
        {
            _store.Save(candidate);
        }
        catch (Exception ex)
        {
            // A failed save is shown, never swallowed: the control already shows the choice as applied.
            System.Diagnostics.Debug.WriteLine($"[Ripcord] saving settings failed: {ex.Message}");
            _loadError = Strings.Settings_SaveFailed;
            _saveFailed = true;
        }
    });

    private async Task EnsureAdaptersAsync()
    {
        if (_adapters is not null)
        {
            return;
        }

        IReadOnlyList<VideoAdapterOption> adapters;
        string? error;

        try
        {
            adapters = await _capabilities.EnumerateAdaptersAsync().ConfigureAwait(false);
            error = null;
        }
        catch (Exception ex)
        {
            adapters = [];
            error = string.Format(Strings.Settings_AdapterListFailed, ex.Message);
        }

        Mutate(() =>
        {
            _adapters = adapters;
            _adapterError = error;
        });
    }

    private static async Task<bool> ProbeAsync(Func<Task<bool>> query)
    {
        try
        {
            return await query().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A probe that fails counts as "not available".
            return false;
        }
    }

    /// <summary>HDR is only offerable with HEVC both selected and available: 10-bit is the prerequisite.</summary>
    private bool HdrSelectable => _hevcAvailable && _draft.Codec == VideoCodec.Hevc;

    protected override SettingsViewState Compose()
    {
        int resolutionIndex = Array.FindIndex(
            Resolutions,
            o => o.Width == _draft.Width && o.Height == _draft.Height && o.Fps == _draft.TargetFps);

        bool hevcSelected = _draft.Codec == VideoCodec.Hevc && _hevcAvailable;
        IReadOnlyList<VideoAdapterOption> adapters = _adapters ?? [];
        bool specific = _draft.GpuPreference == GpuPreference.Specific;

        // Warn only when the list has been read and nothing on it can decode. An empty list means "not
        // enumerated yet".
        bool noneUsable = adapters.Count > 0 && adapters.All(a => !a.SupportsHardwareDecode);
        string adapterWarning = _adapterError ?? (noneUsable
            ? Strings.Settings_NoHardwareDecode
            : string.Empty);

        return new SettingsViewState(
            ResolutionOptions: ResolutionLabels,
            ResolutionIndex: resolutionIndex >= 0 ? resolutionIndex : DefaultResolutionIndex,
            BitrateMbps: _draft.BitrateKbps / 1000.0,
            BitrateLabel: string.Format(Strings.Settings_BitrateMbps, _draft.BitrateKbps / 1000.0),
            UpscaleIndex: _draft.UpscaleMode == UpscaleMode.FsrFallback ? 1 : 0,
            AdaptiveQuality: _draft.AdaptiveQuality,
            ReportConnectionQuality: _draft.ReportConnectionQuality,

            // HEVC is offered only where a decoder exists: the codec is requested in the launchSpec at connect,
            // and a stream this machine cannot decode never displays.
            CodecOptions: _hevcAvailable ? [H264Label, HevcLabel] : [H264Label],
            CodecIndex: hevcSelected ? 1 : 0,
            CodecPickerEnabled: _hevcAvailable,
            CodecHelp: ComposeCodecHelp(),
            RequestHdr: _draft.RequestHdr && HdrSelectable,
            HdrToggleEnabled: HdrSelectable,
            HdrChecks: ComposeHdrChecks(hevcSelected),
            HdrHelp: !(_hevcAvailable && hevcSelected)
                ? Strings.Settings_HdrToneMapped
                // An affirmative line when the machine is ready. An SDR display is ready too: Ripcord tone-maps.
                : _displayHdr ? Strings.Settings_HdrReady : Strings.Settings_HdrReadySdrDisplay,
            HdrDescription: HdrSelectable ? Strings.Settings_HdrDescription
                : _hevcAvailable ? Strings.Settings_HdrNeedsHevc
                : Strings.Settings_HdrNeedsHevcDecoder,

            GpuPreferenceIndex: (int)_draft.GpuPreference,
            AdapterPickerVisible: specific,
            AdapterOptions: adapters.Select(DescribeAdapter).ToArray(),
            AdapterIndex: IndexOfPinnedAdapter(adapters),
            AdapterWarning: adapterWarning,
            AdapterWarningVisible: specific && adapterWarning.Length > 0,

            KeyboardEnabled: _draft.InputBindings.KeyboardEnabled,
            KeyboardSummary: ComposeKeyboardSummary(),
            ExitGestureIndex: (int)_draft.ExitGesture,
            ExitGestureDescription: ComposeExitGestureDescription(),
            UiStickDeadzone: _draft.UiStickDeadzone,
            // As a share of the stick's travel ("50%"), not the raw fraction.
            DeadzoneLabel: _draft.UiStickDeadzone.ToString("P0", System.Globalization.CultureInfo.CurrentCulture),

            FullScreenOnConnect: _draft.FullScreenOnConnect,
            ConfirmOnDisconnect: _draft.ConfirmOnDisconnect,
            NavigationSounds: _draft.NavigationSounds,
            RestConsoleOnDisconnect: _draft.RestConsoleOnDisconnect,
            DiagnosticsOptions: DiagnosticsLabels,
            DiagnosticsIndex: Array.IndexOf(DiagnosticsRungs, _draft.DiagnosticsRungOnConnect),

            CredentialTitle: !_consoles.CanSaveCredentials
                ? Strings.Settings_ConsolesNotSaved
                : _consoles.CredentialsEncrypted
                    ? Strings.Settings_ConsolesEncrypted
                    : Strings.Settings_ConsolesNotEncrypted,
            CredentialMessage: !_consoles.CanSaveCredentials
                ? Strings.Settings_CredentialsNotSaved
                : _consoles.CredentialsEncrypted
                    ? string.Format(Strings.Settings_CredentialsProtected, _consoles.ProtectionDescription)
                    // Never imply protection that is not there.
                    : string.Format(Strings.Settings_CredentialsUnprotected, _consoles.ProtectionDescription),
            CredentialTone: _consoles.CredentialsEncrypted ? StatusTone.Positive : StatusTone.Caution,

            LoadError: _loadError,
            SaveFailed: _saveFailed);
    }

    /// <summary>
    /// The codec row's help text. HEVC is a quality option: the console picks its resolution from the declared
    /// bandwidth whatever the codec, so the text must not promise a higher resolution on a limited connection.
    /// </summary>
    private string ComposeCodecHelp() => _hevcAvailable
        ? Strings.Settings_HevcExplained
        : Strings.Settings_HevcUnavailable;

    /// <summary>The HDR prerequisites, one row each, so the page shows which one is missing.</summary>
    private IReadOnlyList<HdrCheck> ComposeHdrChecks(bool hevcSelected) =>
    [
        new HdrCheck(
            _hevcAvailable && hevcSelected ? HdrCheckState.Met : HdrCheckState.Unmet,
            Strings.Settings_HdrCheckHevcCodec,
            !_hevcAvailable
                ? Strings.Settings_HdrNoHevcDecoder
                : hevcSelected ? null : Strings.Settings_HdrChooseHevc),

        new HdrCheck(
            _displayHdr ? HdrCheckState.Met : HdrCheckState.Unmet,
            Strings.Settings_HdrCheckDisplayMode,
            _displayHdr ? null : Strings.Settings_HdrTurnOnInWindows),

        new HdrCheck(
            HdrCheckState.Unknown,
            Strings.Settings_HdrCheckConsoleSends,
            Strings.Settings_HdrCheckedOnConnect),
    ];

    private string ComposeKeyboardSummary()
    {
        int bound = _draft.InputBindings.Keyboard.Count;
        int remapped = _draft.InputBindings.GamepadRemap.Count;

        return remapped > 0
            ? string.Format(Strings.Settings_KeysBoundAndRemapped, bound, remapped)
            : string.Format(Strings.Settings_KeysBound, bound);
    }

    private string ComposeExitGestureDescription() => _draft.ExitGesture == ExitGesture.None
        ? Strings.Settings_ExitNoGesture
        // Both pads' names: this page does not know which is in hand, and is read to choose rather than to act.
        : string.Format(
            Strings.Settings_ExitGestureHeld,
            ExitGestureDetector.Buttons(_draft.ExitGesture, PadFamily.Vendor),
            ExitGestureDetector.Buttons(_draft.ExitGesture, PadFamily.Generic));

    /// <summary>The adapter's name, with a note when it cannot hardware-decode or drives no display.</summary>
    private static string DescribeAdapter(VideoAdapterOption adapter)
    {
        string note = !adapter.SupportsHardwareDecode
            ? Strings.Settings_AdapterNoHardwareDecode
            : adapter.DrivesADisplay ? string.Empty : Strings.Settings_AdapterNotDrivingDisplay;

        return $"{adapter.Description}{note}";
    }

    private int IndexOfPinnedAdapter(IReadOnlyList<VideoAdapterOption> adapters)
    {
        for (int i = 0; i < adapters.Count; i++)
        {
            if (adapters[i].Luid == _draft.GpuLuid)
            {
                return i;
            }
        }

        return adapters.Count > 0 ? 0 : -1;
    }
}
