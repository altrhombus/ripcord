using System;
using System.Threading;
using Ripcord.Core.Input;
using Ripcord.Core.Reactive;
using Ripcord.Core.Settings;
using Ripcord.Input;

namespace Ripcord_App.Input;

/// <summary>
/// The app's single reader of the controller, and the arbiter of who gets it. Menu navigation and session
/// forwarding both read this router's <c>ControllerSourceFactory.Create()</c> composite, which includes the
/// DualSense raw-HID path.
///
/// <para>
/// The remap is applied exactly once, here, and is not idempotent: the session's <c>MergedInputSource</c>
/// must be constructed with an empty remap.
/// </para>
///
/// <para>
/// The DualSense HID source polls for its device at 2 Hz for the life of the app; <see cref="Stop"/> and
/// <see cref="Start"/> pause it.
/// </para>
/// </summary>
public sealed class InputRouter : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly NavIntentReader _navIntents = new();

    /// <summary>
    /// Which input method is driving. Fed by the shell on the UI thread, not from <see cref="OnFrame"/> on the
    /// polling thread, so the tracker stays single-threaded and <c>ModeChanged</c> is raised on the UI thread.
    /// </summary>
    private readonly InputModeTracker _modes = new();

    private IControllerSource? _source;
    private IDisposable? _stateSubscription;
    private IDisposable? _connectionSubscription;

    public InputRouter(ISettingsStore settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _navIntents.StickDeadzone = settings.Current.UiStickDeadzone;
    }

    /// <summary>Who owns the pad. Surfaces push and pop; the router only reads the top.</summary>
    public InputScopeStack Scopes { get; } = new();

    /// <summary>Connection events for every pad the composite sees. Null before <see cref="Start"/>.</summary>
    public IObservable<ControllerConnectionEvent>? Connections => _source?.Connections;

    /// <summary>The engines running, for the diagnostics readout.</summary>
    public string SourceName => _source?.SourceName ?? "none";

    // Boxed so it can be swapped whole from the polling thread and read from the UI thread without a lock.
    private object? _lastFrame;

    /// <summary>The last frame read, after the remap, or null before the first. Safe from any thread.</summary>
    public ControllerStateFrame? LastFrame => Volatile.Read(ref _lastFrame) as ControllerStateFrame?;

    /// <summary>Raw frames, after the remap, for whoever the top scope is.</summary>
    public event Action<ControllerStateFrame>? FrameReceived;

    /// <summary>Navigation intents, raised only while a non-Session scope owns the pad.</summary>
    public event Action<NavIntent>? IntentReceived;

    /// <summary>
    /// Begins reading. Call only after the window content exists: building the GameInput-backed component
    /// earlier was implicated in a native <c>combase</c> <c>E_UNEXPECTED</c> crash on the first D-pad press.
    /// </summary>
    public void Start()
    {
        if (_source is not null)
        {
            return;
        }

        _source = ControllerSourceFactory.Create();
        _stateSubscription = _source.StateChanges(string.Empty)
            .Subscribe(new AnonymousObserver<ControllerStateFrame>(OnFrame));

        _connectionSubscription = _source.Connections
            .Subscribe(new AnonymousObserver<ControllerConnectionEvent>(OnConnection));

        if (_source is CompositeControllerSource composite)
        {
            composite.ActiveEngineChanged += OnActiveEngine;
        }
    }

    public void Stop()
    {
        if (_source is CompositeControllerSource composite)
        {
            composite.ActiveEngineChanged -= OnActiveEngine;
        }

        _stateSubscription?.Dispose();
        _stateSubscription = null;
        _connectionSubscription?.Dispose();
        _connectionSubscription = null;

        (_source as IDisposable)?.Dispose();
        _source = null;
    }

    /// <summary>
    /// Controller ids currently connected. A set, not a count, because sources re-announce a connected pad.
    /// </summary>
    private readonly HashSet<string> _attached = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether any pad is attached right now. Unlike <see cref="PadFamily"/>, which has no "none" value, this
    /// is revoked on disconnect.
    /// </summary>
    public bool PadAttached { get; private set; }

    /// <summary>Raised on the polling thread when the answer to <see cref="PadAttached"/> changes.</summary>
    public event Action<bool>? PadAttachedChanged;

    /// <summary>Which family of pad last connected, for prompt labelling. See <see cref="OnConnection"/>.</summary>
    public PadFamily PadFamily { get; private set; } = PadFamily.Generic;

    /// <summary>Raised off the UI thread, on the polling engines' threads. Callers must marshal.</summary>
    public event Action<PadFamily>? PadFamilyChanged;

    /// <summary>How the person is driving the app right now.</summary>
    public InputMode Mode => _modes.Mode;

    /// <summary>Raised on the thread that reported the activity, in practice the UI thread.</summary>
    public event Action<InputMode>? ModeChanged
    {
        add => _modes.ModeChanged += value;
        remove => _modes.ModeChanged -= value;
    }

    /// <summary>The pad did something deliberate. Called by the shell when it acts on an intent.</summary>
    public void ReportControllerActivity() => _modes.ReportControllerActivity(DateTimeOffset.UtcNow);

    /// <summary>A key was pressed.</summary>
    public void ReportKeyboardActivity() => _modes.ReportKeyboardActivity(DateTimeOffset.UtcNow);

    /// <summary>A pointer button went down or the wheel turned. Never report mere movement.</summary>
    public void ReportPointerActivity() => _modes.ReportPointerActivity(DateTimeOffset.UtcNow);

    /// <summary>A touch contact began.</summary>
    public void ReportTouchActivity() => _modes.ReportTouchActivity(DateTimeOffset.UtcNow);

    /// <summary>Applies a changed stick-deadzone setting.</summary>
    public void UseDeadzone(double deadzone) => _navIntents.StickDeadzone = deadzone;

    /// <summary>
    /// Tracks attachment and sets which pad's button names the prompts use. The family comes from which engine
    /// reported the connection (the raw-HID engine binds only pads it recognises) and is never revoked on
    /// disconnect, so a sleeping pad does not relabel the prompts.
    /// </summary>
    private void OnConnection(ControllerConnectionEvent evt)
    {
        // Attachment tracks both directions; the family does not.
        bool attached;
        lock (_attached)
        {
            if (evt.Connected)
            {
                _attached.Add(evt.ControllerId);
            }
            else
            {
                _attached.Remove(evt.ControllerId);
            }

            attached = _attached.Count > 0;
        }

        if (attached != PadAttached)
        {
            PadAttached = attached;
            PadAttachedChanged?.Invoke(attached);
        }

        if (!evt.Connected)
        {
            return;
        }

        UseFamilyOf(evt.Source);
    }

    /// <summary>
    /// A pad from the other engine came into use. With both attached, the prompts follow the one in use.
    /// </summary>
    private void OnActiveEngine(string engine) => UseFamilyOf(engine);

    private void UseFamilyOf(string engine)
    {
        PadFamily family = engine.Contains("HID", StringComparison.OrdinalIgnoreCase)
            ? PadFamily.Vendor
            : PadFamily.Generic;

        if (family == PadFamily)
        {
            return;
        }

        PadFamily = family;
        PadFamilyChanged?.Invoke(family);
    }

    private void OnFrame(ControllerStateFrame raw)
    {
        // The one place the remap is applied. See the class note.
        ControllerStateFrame frame =
            ControllerInputMerger.ApplyRemap(raw, _settings.Current.InputBindings.GamepadRemap);

        Volatile.Write(ref _lastFrame, frame);
        FrameReceived?.Invoke(frame);

        // A stream, or a surface that reads the pad itself (IInputScope.ReadsPad), owns the pad: no menu
        // navigation. Reset, not ignore, so buttons held at the handover do not read as a fresh press later.
        if (Scopes.IsActive(InputScopeKind.Session) || Scopes.Top?.ReadsPad == true)
        {
            _navIntents.Reset(frame);
            return;
        }

        NavIntent intent = _navIntents.Read(frame, DateTimeOffset.UtcNow);
        if (!intent.IsEmpty)
        {
            IntentReceived?.Invoke(intent);
        }
    }

    public void Dispose() => Stop();
}
