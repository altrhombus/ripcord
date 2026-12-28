using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Ripcord.Client;
using Ripcord.Core.Consoles;
using Ripcord.Core.Input;
using Ripcord.Core.Platform;
using Ripcord.Core.Power;
using Ripcord.Core.Sessions;
using Ripcord.Core.Settings;
using Ripcord.Diagnostics;
using Ripcord.Input;
using Ripcord.Media;
using Ripcord.Presentation;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Sessions;
using Ripcord.Presentation.Settings;
using Ripcord.Core.Security;
using Ripcord_App.Accents;
using Ripcord_App.Dialogs;
using Ripcord_App.Input;
using Ripcord_App.Converters;
using Ripcord_App.Services;
using WinRT;
using Ripcord.Core.Reactive;

namespace Ripcord_App.Pages;

/// <summary>
/// The streaming surface. <see cref="SessionController"/> owns the session lifecycle; this page renders status,
/// routes controller input and handles immersive mode.
/// </summary>
public sealed partial class SessionPage : Page, IVideoPipelinePreparer, IInitialFocusTarget
{
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly RipcordAppServices _services = App.Services;
    private readonly ISettingsStore _settingsStore = App.Services.Settings;

    private RipcordSettings _settings = new();

    // Whether this stream reads the keyboard: InputBindings.KeyboardActiveFor, decided once at load.
    private bool _keyboardActive;

    // On-screen console buttons a pointer pressed, so the Click their release raises isn't sent as a second tap.
    private ControllerButtons _pointerDrivenButtons;

    // How long a keyboard or screen-reader press of an on-screen console button is held. [X]: chosen, long enough
    // for several input reports at the console's polling rate.
    private static readonly TimeSpan ConsoleButtonTap = TimeSpan.FromMilliseconds(100);

    // Pad and keyboard frames merged into the one stream the session consumes (MergedInputSource).
    private MergedInputSource? _inputSource;

    // The router's pad frames, re-published as an observable for _inputSource.
    private readonly Subject<ControllerStateFrame> _padFrames = new();

    // The element the key handlers are attached to: the window root, so delivery does not depend on focus.
    private UIElement? _keyRoot;

    // On-screen controls: the idle timer, and which console buttons are held so the bar never hides under a finger.
    private DispatcherTimer? _touchControlsTimer;
    private ControllerButtons _virtualButtonsHeld;

    /// <summary>How long the on-screen controls linger after the last pointer activity.</summary>
    private static readonly TimeSpan TouchControlsIdleTimeout = TimeSpan.FromSeconds(4);
    private IDisposable? _connectionsSubscription;

    private D3D12VideoDecodePipeline? _pipeline;
    private SessionController? _controller;

    /// <summary>
    /// The teardown this page started when it unloaded. Only the shutdown path awaits it: closing the window
    /// mid-stream exits the process, and the teardown must still close the control channel and, on the account
    /// route, leave the cloud session.
    /// </summary>
    public Task? Teardown { get; private set; }
    private IDisposable? _statusSubscription;
    private DispatcherTimer? _statsTimer;

    // Everything the overlay and the diagnostics readout say is composed in SessionViewModel.
    private readonly D3D12VideoPipelineStats _pipelineStats = new();
    private readonly SessionViewModel _viewModel;

    // What Render last applied, so the capability pills are rebuilt only when the set changes.
    private string _renderedPillSignature = string.Empty;

    private string _renderedSummaryPillSignature = string.Empty;


    private StreamWriter? _trace;

    private string? _tracePath;

    private int _traceRowsSinceFlush;

    /// <summary>
    /// False until the preamble is written. It carries the GPU name, which is not known until the first frame.
    /// </summary>
    private bool _tracePreambleWritten;

    /// <summary>
    /// Rows seen while waiting for the adapter name. Bounded so a session that never decodes still gets a header.
    /// </summary>
    private int _tracePreambleWaits;

    /// <summary>Which arrangement the panel is in, so the rebuild only runs when it changes.</summary>
    private bool _diagnosticsIsSheet;

    private PairedConsole? _console;
    private IPowerThermalMonitor? _powerMonitor;
    private ExitGestureDetector? _exitDetector;

    /// <summary>
    /// This page's claim on the pad: while it is on top the router produces no navigation intents. When another
    /// scope is pushed over it, the session releases what is physically held.
    /// </summary>
    private ShellInputScope? _sessionScope;
    private bool _leaving;

    // True while the disconnect confirmation is open, so a second exit trigger cannot stack a second dialog.
    private bool _confirmingLeave;

    // Cancels the connect flow's work (the wake poll among it) when the user leaves before the session is up.
    private CancellationTokenSource? _connectCts;

    // Rate sampling, pill tracking, the attached-controller set and the rolling histories are SessionViewModel's.

    // Whether we switched the window to fullscreen, so we only restore what we changed.
    private bool _enteredFullScreen;

    public SessionPage()
    {
        // Before InitializeComponent, so bindings never see a null.
        _viewModel = _services.CreateSessionViewModel(_pipelineStats);

        InitializeComponent();

        _viewModel.PropertyChanged += (_, _) => Render(_viewModel.State);
        Render(_viewModel.State);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        // Sized here because the token is a double and this is a GridLength: XAML will not convert, and binding
        // it throws at page load.
        TouchShelfRow.Height = new GridLength(ThemeBrush.LookupDouble("RipcordTouchShelfHeight", fallback: 90));
        _console = e.Parameter as PairedConsole;
        ShowConnectIdentity();

        // Seeded with the current mode because ModeChanged only fires on a change.
        _viewModel.SetInputMode(App.Input.Mode);
        App.Input.ModeChanged += OnInputModeChanged;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // The router outlives every page: unsubscribe, or it keeps this page alive.
        App.Input.ModeChanged -= OnInputModeChanged;
    }

    private void OnInputModeChanged(InputMode mode)
        => DispatcherQueue.TryEnqueue(() => _viewModel.SetInputMode(mode));

    /// <summary>On touch only, tapping the notice opens the diagnostics.</summary>
    private void OnHealthAlertTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_viewModel.State.AlertHint != AlertHint.Tap)
        {
            return;
        }

        _viewModel.ToggleDiagnostics();
        e.Handled = true;
    }

    /// <summary>
    /// Land the pressed console card onto the connecting panel. Decorative: any failure just shows the page.
    /// </summary>
    private void TryStartConnectAnimation()
    {
        if (!AppMotion.Enabled)
        {
            return;
        }

        try
        {
            ConnectedAnimation? animation = ConnectedAnimationService.GetForCurrentView()
                .GetAnimation(AppMotion.ConnectAnimationKey);
            // Onto the mark, not StatusOverlay: the overlay covers the window and would stretch the card's
            // snapshot over it.
            animation?.TryStart(ConnectMark);
        }
        catch (Exception)
        {
            // Decorative only.
        }
    }

    /// <summary>
    /// Give the HUD's rungs an opacity fade; <see cref="ShowRung"/> does the rest. Skipped when Windows' animation
    /// effects are off.
    /// </summary>
    private void FadeHudRungs()
    {
        if (!AppMotion.Enabled)
        {
            return;
        }

        foreach (UIElement rung in new UIElement[] { HealthAlert, DiagnosticsSummary, DiagnosticsPanel })
        {
            rung.OpacityTransition = new ScalarTransition { Duration = AppMotion.Duration("RipcordDurationStateChange") };
        }
    }

    // What each rung was last asked to be, so a render that changes nothing starts nothing.
    private readonly Dictionary<UIElement, bool> _rungShown = [];

    /// <summary>
    /// Show or hide a rung of the HUD, fading. A rung keeps its place while it fades and collapses after, so the
    /// bottom band does not shrink under it mid-fade.
    /// </summary>
    private void ShowRung(UIElement rung, bool show)
    {
        if (_rungShown.TryGetValue(rung, out bool was) && was == show)
        {
            return;
        }

        _rungShown[rung] = show;

        if (rung.OpacityTransition is not { } fade)
        {
            rung.Opacity = 1;
            rung.Visibility = Vis(show);
            return;
        }

        if (show)
        {
            rung.IsHitTestVisible = true;
            if (rung.Visibility == Visibility.Collapsed)
            {
                // From nothing: snap to clear without the transition, lay it out, then fade it in.
                rung.OpacityTransition = null;
                rung.Opacity = 0;
                rung.OpacityTransition = fade;
                rung.Visibility = Visibility.Visible;
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (_rungShown[rung])
                    {
                        rung.Opacity = 1;
                    }
                });
            }
            else
            {
                rung.Opacity = 1;
            }

            return;
        }

        rung.IsHitTestVisible = false;
        rung.Opacity = 0;
        DispatcherQueueTimer done = DispatcherQueue.CreateTimer();
        done.Interval = fade.Duration;
        done.IsRepeating = false;
        done.Tick += (_, _) =>
        {
            if (!_rungShown[rung])
            {
                rung.Visibility = Visibility.Collapsed;
            }
        };
        done.Start();
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        TryStartConnectAnimation();
        FadeHudRungs();

        _settings = _settingsStore.Current;
        _panelFrame = _settings.DiagnosticsPanelFrame;
        WireMovablePanel();

        // Re-stated here: a setting may have changed between construction and load.
        _viewModel.UseSettings(_settings);

        _exitDetector = new ExitGestureDetector(_settings.ExitGesture);


        // Input set-up reaches native code and is non-fatal: a failure degrades to no input, never blocks connecting.
        try
        {
            // The keyboard is on when the setting says so, or when there is no pad (KeyboardActiveFor).
            _keyboardActive = _settings.InputBindings.KeyboardActiveFor(App.Input.PadAttached);
            InputEnginesText.Text = _keyboardActive
                ? _settings.InputBindings.KeyboardEnabled
                    ? $"engines: {App.Input.SourceName} + keyboard"
                    : $"engines: {App.Input.SourceName} + keyboard (on: no controller at connect)"
                : $"engines: {App.Input.SourceName} (keyboard off with a controller — enable it in Settings)";

            if (App.Input.Connections is { } connections)
            {
                _connectionsSubscription = connections.Subscribe(
                    new AnonymousObserver<ControllerConnectionEvent>(OnConnectionChanged));
            }

            App.Input.FrameReceived += OnPadFrame;

            // Keyboard support only. The router already applied the gamepad remap, so this takes an empty one:
            // applying a remap twice swaps a button back or chains it.
            _inputSource = new MergedInputSource(
                pad: _padFrames,
                _settings.InputBindings with
                {
                    GamepadRemap = new Dictionary<ControllerButtons, ControllerButtons>(),
                    KeyboardEnabled = _keyboardActive,
                });
        }
        catch (Exception ex)
        {
            _inputSource = null;
            ControllerConnectedText.Text = "unavailable";
            InputEnginesText.Text = $"input failed to start: {ex.Message}";
            Debug.WriteLine($"[Ripcord] input initialisation failed: {ex}");
        }

        // The on-screen controls are wired here but shown once the stream is live (OnStatusChanged).
        WireConsoleButtons();

        // Key routing on the window root, not this page: key events start at the focused element, and clicking the
        // video (a non-focusable SwapChainPanel) moves focus out of this page's subtree.
        _keyRoot = App.MainWindow?.Content as UIElement ?? this;
        _keyRoot.PreviewKeyDown += OnPageKeyDown;
        _keyRoot.PreviewKeyUp += OnPageKeyUp;

        // Focus loss stops key-up delivery, so anything held at that moment would stay held indefinitely.
        if (App.MainWindow is { } window)
        {
            window.Activated += OnWindowActivated;

            // The display decides HDR10 or tone-mapped SDR, so a move to another monitor must reach the renderer.
            _displayId = CurrentDisplayId(window.AppWindow);
            window.AppWindow.Changed += OnAppWindowChanged;
        }

        SizeChanged += Page_SizeChanged;
        ApplyDiagnosticsHeightLimit();

        FocusStreamSurface();

        // Cannot throw: StartSessionAsync reports its own failures through the status overlay.
        _ = StartSessionAsync();
    }

    private async Task StartSessionAsync()
    {
        // Clear the previous attempt's last line; retry comes back through here too.
        _viewModel.ResetConnect();

        _connectCts = new CancellationTokenSource();

        // Diagnostics run from here, before the session exists, so a failing connect still has a panel.
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _statsTimer.Tick += StatsTick;
        _statsTimer.Start();

        StartTrace();

        // A diagnostics row, not a gate: ConnectFlow itself refuses to connect without the constants.
        if (_services.Sessions.Availability is { Available: false } unavailable)
        {
            D3D12StatusText.Text = $"Control constants NOT loaded — {unavailable.Detail}";
        }

        // This page supplies the part that needs a GPU (IVideoPipelinePreparer, below). The probe runs the native
        // query off the UI thread (NativeCapabilityAccessTests).
        IVideoCapabilitiesProbe capabilities = _services.VideoCapabilities;
        var flow = new ConnectFlow(
            _services.Sessions, _services.WakeCoordinator, this, capabilities.IsHevcDecodeAvailableAsync);
        var stages = new Progress<ConnectStage>(stage =>
        {
            _viewModel.ShowConnectStage(stage);

            // Also to the trace: the surface keeps only the current stage.
            _services.DiagnosticTrace?.Invoke(
                $"connect stage [{stage.Phase}] {stage.Headline} - {stage.Detail}");
        });

        ConnectPlan? plan = await flow.RunAsync(_console, _settings, stages, _connectCts.Token);
        if (plan is null)
        {
            // The flow reported a terminal stage saying why, or the page was left mid-connect.
            return;
        }

        _viewModel.SetConnectNotice(plan.Notice);

        // An HDR stream already failed to draw on this page (OnTenBitUnrenderable): ask for SDR from here on.
        if (_forceSdr)
        {
            plan = plan with { Config = plan.Config with { RequestedDynamicRange = DynamicRange.Sdr } };
        }

        // A real power monitor, so the adaptive controller's battery and energy-saver caps can engage; the fallback
        // always claims external power. Trace lines bracket the device work so a stalled connect leaves a mark.
        void Trace(string line) => _services.DiagnosticTrace?.Invoke(line);

        Trace("connect: building the power monitor");
        _powerMonitor = PowerThermalMonitor.ForCurrentPlatform();
        Trace("connect: power monitor built");

        // Keep the flow's headline and replace only the detail.
        var connectProgress = new Progress<string>(line =>
        {
            _services.DiagnosticTrace?.Invoke($"connect: {line}");

            // Nothing on screen once the picture is up: the control channel keeps reporting, and ShowStatus would
            // re-raise the overlay over a live stream.
            if (_viewModel.State.IsStreamLive)
            {
                return;
            }

            // Nor once the connect has failed: Progress posts, so a late line would turn the failure back into a
            // busy screen.
            if (_viewModel.State.StatusActionsVisible)
            {
                return;
            }

            // Raw protocol lines show only at the Full diagnostics rung; below it, ConnectProgressCopy gives the
            // player-facing milestones.
            string? shown = _settings.DiagnosticsRungOnConnect == DiagnosticsRung.Full
                ? line
                : ConnectProgressCopy.ForPlayer(line);
            if (shown is null)
            {
                return;
            }

            ShowStatus(_viewModel.State.StatusHeadline, shown, terminal: false);
        });

        // The controller owns everything from here: handshake, media and input routing, stall detection, reconnect
        // and teardown. A retry asks the console to wake first (WakeBeforeRetry); its lines are guarded like the
        // connect's.
        var wakeProgress = new Progress<string>(line =>
        {
            _services.DiagnosticTrace?.Invoke($"reconnect wake: {line}");

            if (!_viewModel.State.IsStreamLive && !_viewModel.State.StatusActionsVisible)
            {
                ShowStatus(_viewModel.State.StatusHeadline, line, terminal: false);
            }
        });

        _controller = new SessionController(
            WakeBeforeRetry.Wrap(
                token => _services.Sessions.OpenAsync(
                    _console!, plan.Route, RequestLoginPinAsync, connectProgress, token),
                _services.WakeCoordinator,
                _console!,
                wakeProgress),
            _pipeline!,
            _inputSource,
            _powerMonitor,
            new SessionControllerOptions { HasNetwork = Ripcord.Core.Net.LocalRoute.Exists });

        _statusSubscription = _controller.Status.Subscribe(
            new AnonymousObserver<SessionStatus>(OnStatusChanged));

        OnStatusChanged(_controller.CurrentStatus);

        Trace("connect: handing over to the session controller");
        await _controller.StartAsync(plan.Config);
        Trace("connect: the session controller returned");
    }

    /// <summary>
    /// The session's login-passcode provider: shows the PIN dialog and returns the digits, or null if cancelled.
    /// Called from the session's connect thread, so it marshals onto the dispatcher.
    /// </summary>
    private Task<string?> RequestLoginPinAsync(bool isRetry, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The connect deadline stops while the prompt is open (HoldConnectDeadline).
        IDisposable? hold = _controller?.HoldConnectDeadline();
        _ = tcs.Task.ContinueWith(answered =>
        {
            hold?.Dispose();
            _services.DiagnosticTrace?.Invoke(
                $"passcode prompt closed: {(answered.Result is null ? "no passcode" : "passcode entered")}");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        _services.DiagnosticTrace?.Invoke($"passcode prompt opened{(isRetry ? " (again)" : string.Empty)}");

        bool queued = _dispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var dialog = new LoginPinDialog(isRetry) { XamlRoot = XamlRoot };

                // Posted, never called here: cancellation can fire on a thread-pool timer, and Hide() off the UI
                // thread throws RPC_E_WRONG_THREAD, which from a cancellation callback takes the process down.
                using CancellationTokenRegistration reg = cancellationToken.Register(() =>
                    _dispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            dialog.Hide();
                        }
                        catch (Exception)
                        {
                            // Already closed, or the window has gone.
                        }
                    }));
                ContentDialogResult result = await ModalHost.ShowAsync(
                    dialog, readsPad: true, prompts: LoginPinDialog.PadPrompts);
                tcs.TrySetResult(
                    result == ContentDialogResult.Primary || dialog.SubmittedByPad ? dialog.Pin : null);
            }
            catch (Exception)
            {
                // A dialog failure (no XamlRoot during teardown, say) must not hang the connect: treat it as
                // cancelled.
                tcs.TrySetResult(null);
            }
        });

        if (!queued)
        {
            tcs.TrySetResult(null);
        }

        return tcs.Task;
    }

    /// <summary>
    /// <see cref="IVideoPipelinePreparer"/>, the seam ConnectFlow calls. The pipeline is a page field with a page
    /// lifetime.
    /// </summary>
    Task<PreparedVideo> IVideoPipelinePreparer.PrepareAsync(SessionConfig config, CancellationToken cancellationToken)
        => InitVideoPipelineAsync(config);

    /// <summary>The display the window was last seen on, so a move within one monitor is not a change.</summary>
    private ulong _displayId;

    private static ulong CurrentDisplayId(Microsoft.UI.Windowing.AppWindow appWindow)
        => Microsoft.UI.Windowing.DisplayArea
            .GetFromWindowId(appWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest)
            .DisplayId.Value;

    /// <summary>
    /// Tell the pipeline when the window lands on a different monitor, so the renderer re-reads whether that
    /// display is in HDR. The call only raises a flag the decode worker picks up between frames.
    /// </summary>
    private void OnAppWindowChanged(
        Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange)
        {
            return;
        }

        ulong displayId = CurrentDisplayId(sender);
        if (displayId == _displayId)
        {
            return;
        }

        _displayId = displayId;
        _pipeline?.DisplayChanged();
    }

    /// <summary>Stand up the D3D12 decode pipeline and bind its swap chain to the panel.</summary>
    private async Task<PreparedVideo> InitVideoPipelineAsync(SessionConfig config)
    {
        // Adapter selection must be set before StartAsync (it decides which device to create); the upscale mode
        // is applied after, because its setter reaches into the renderer.
        _pipeline = new D3D12VideoDecodePipeline
        {
            GpuSelection = ToNativeGpuSelection(_settings.GpuPreference),
            SpecificAdapterLuid = _settings.GpuLuid,
            WindowHandle = App.MainWindow is { } window
                ? (ulong)WinRT.Interop.WindowNative.GetWindowHandle(window)
                : 0,
        };

        _pipeline.DeviceLost += OnDeviceLost;
        _pipeline.TenBitUnrenderable += OnTenBitUnrenderable;
        await _pipeline.StartAsync(config, default);
        _pipeline.UpscaleMode = _settings.UpscaleMode;

        var panelNative = VideoPanel.As<ISwapChainPanelNative>();
        Marshal.ThrowExceptionForHR(panelNative.SetSwapChain(new IntPtr((long)_pipeline.SwapChainPointer)));

        // From here the view-model can read the pipeline; before, the readout shows its empty state.
        _pipelineStats.Attach(_pipeline);

        AdapterText.Text = $"GPU: {_pipeline.ActiveAdapterDescription}";

        // Keep the swap chain sized to the panel in physical pixels. These only publish values for the decode
        // worker, so they never block the UI thread.
        VideoPanel.SizeChanged += OnVideoPanelSizeChanged;
        VideoPanel.CompositionScaleChanged += OnVideoPanelScaleChanged;
        UpdateSwapChainSize();

        return new PreparedVideo(_pipeline.CanPresentHdr, _pipeline.CanToneMapHdr);
    }

    private static Ripcord.Media.Interop.GpuSelection ToNativeGpuSelection(GpuPreference preference)
        => preference switch
        {
            GpuPreference.PreferEfficiency => Ripcord.Media.Interop.GpuSelection.PreferEfficiency,
            GpuPreference.PreferPerformance => Ripcord.Media.Interop.GpuSelection.PreferPerformance,
            GpuPreference.Specific => Ripcord.Media.Interop.GpuSelection.Specific,
            _ => Ripcord.Media.Interop.GpuSelection.Auto,
        };

    // ---- status ----

    /// <summary>
    /// A lifecycle change. The wording is the view-model's; this does the presenter, keep-display-awake and the
    /// exit hint.
    /// </summary>
    private void OnStatusChanged(SessionStatus status)
    {
        // Published from the controller's background loop, so marshal before touching XAML. Every transition
        // is traced.
        _services.DiagnosticTrace?.Invoke($"status: {status.Lifecycle} (attempt {status.ReconnectAttempt}): {status.Detail}"
            + (status.Reason is null ? string.Empty : $" ({status.Reason})"));

        _dispatcherQueue.TryEnqueue(() =>
        {
            _viewModel.ApplyLifecycle(status);

            // The session being live decides who owns the pad.
            UpdateSessionScope(status.IsLive);

            switch (status.Lifecycle)
            {
                case SessionLifecycle.Streaming:
                    EnterImmersiveMode();
                    _ = ShowExitHintBriefly();

                    // Shown once as the picture arrives, then they time out as usual.
                    ShowTouchControls();
                    break;

                case SessionLifecycle.Failed:
                case SessionLifecycle.Ended:
                    LeaveImmersiveMode();
                    _startModeApplied = false;

                    // The console ended it: ask whether it is still awake, so the screen offers what will work.
                    // Ends with the attempt, on a retry or on leaving. The record is read again: the session
                    // may have saved an address this page's copy lacks.
                    if (status.Lifecycle == SessionLifecycle.Ended
                        && _console is { } ended
                        && _connectCts is { } attempt)
                    {
                        PairedConsole now = _services.Consoles.Load().FirstOrDefault(c => PairedConsoleStore.IsSameConsole(c, ended)) ?? ended;
                        if (ConsoleEndCheck.CanAsk(now, _services.IsOnThisNetwork))
                        {
                            _ = ConsoleEndCheck.WatchAsync(
                                _services.ReachabilityProbe, now, _viewModel.ReportConsoleAfterEnd, attempt.Token);
                        }
                        else
                        {
                            _viewModel.ReportConsoleEndedUnasked();
                        }
                    }

                    break;
            }

            if (!status.IsLive)
            {
                HideTouchControls();
            }
        });
    }

    private void ShowStatus(string headline, string detail, bool terminal)
        => _viewModel.ShowStatus(headline, detail, terminal);

    private void HideStatus() => _viewModel.HideStatus();

    /// <summary>Take the connect composition off the picture, identity last.</summary>
    private void FadeOutStatusOverlay()
    {
        var fade = new Storyboard();

        var opacity = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(AppMotion.Duration("RipcordDurationStateChange")),
            EnableDependentAnimation = true,
        };

        Storyboard.SetTarget(opacity, StatusOverlay);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        fade.Children.Add(opacity);

        // Collapsed once invisible: left Visible at zero opacity it would swallow the first click over the game.
        fade.Completed += (_, _) =>
        {
            StatusOverlay.Visibility = Visibility.Collapsed;
            StatusOverlay.Opacity = 1;
        };

        fade.Begin();
    }

    /// <summary>Project the whole view-model state onto the controls.</summary>
    private void Render(SessionViewState s)
    {
        // Faded on the way out only, opacity only (all Ripcord.Motion.xaml permits on the video layer), and
        // skipped when motion is off.
        if (!s.StatusVisible && StatusOverlay.Visibility == Visibility.Visible && AppMotion.Enabled)
        {
            FadeOutStatusOverlay();
        }
        else
        {
            StatusOverlay.Opacity = 1;
            StatusOverlay.Visibility = Vis(s.StatusVisible);
        }

        StatusPlate.Visibility = Vis(s.StatusOverPicture);
        // Announced when the headline changes; detail lines alone are progress chatter.
        if (s.StatusVisible && StatusHeadline.Text != s.StatusHeadline)
        {
            Announcer.Announce(StatusHeadline, $"{s.StatusHeadline} {s.StatusDetail}", important: s.StatusActionsVisible);
        }

        StatusHeadline.Text = s.StatusHeadline;
        StatusDetail.Text = s.StatusDetail;
        StatusTechnical.Text = s.StatusTechnical;
        StatusTechnical.Visibility = Vis(s.StatusTechnical.Length > 0);
        RenderTrail(s);
        StatusActions.Visibility = Vis(s.StatusActionsVisible);

        // Which action leads: Try again after a failure, Back once the console ended the stream itself. The accent
        // marks the leader; InitialFocus follows it.
        RetryButton.Content = s.StatusRetryLabel;
        OpenSettingsButton.Content = s.StatusSignInLabel;
        OpenSettingsButton.Visibility = Vis(s.StatusSignInVisible);
        Style accent = (Style)Application.Current.Resources["AccentButtonStyle"];
        Style plain = (Style)Application.Current.Resources["DefaultButtonStyle"];
        RetryButton.Style = s.StatusLeadsBack ? plain : accent;
        LeaveButton.Style = s.StatusLeadsBack ? accent : plain;
        ConnectEscape.Visibility = Vis(s.ConnectEscapeVisible);
        ConnectEscape.Content = s.ConnectEscapeLabel;

        ControllerConnectedText.Text = s.ConnectedControllers;

        // Rung 1, kept current unconditionally: it has to be right the instant it becomes visible.
        ShowRung(HealthAlert, s.AlertVisible);
        if (s.AlertVisible)
        {
            // The notice, not the bare verdict: the verdict plus what to do about it.
            if (AlertText.Text != s.Diagnostics.HealthNotice)
            {
                Announcer.Announce(AlertText, s.Diagnostics.HealthNotice, important: true);
            }

            AlertText.Text = s.Diagnostics.HealthNotice;
            RenderHealthDot(AlertDot, s.Diagnostics.HealthLevel);

            // Named for the input in the player's hands. A pad gets neither pill: it has no route out of rung 1.
            AlertKeyPill.Visibility = Vis(s.AlertHint == AlertHint.Key);
            AlertTapPill.Visibility = Vis(s.AlertHint == AlertHint.Tap);
        }

        // The rung in the state is the one source of truth for how much of the HUD is up. The decoded size is
        // not known until the first frame, so placement cannot be settled at load.
        ApplyDiagnosticsPlacement();

        ShowRung(DiagnosticsSummary, s.Rung == DiagnosticsRung.Summary);
        ShowRung(DiagnosticsPanel, s.Rung == DiagnosticsRung.Full);

        if (s.Rung == DiagnosticsRung.Summary)
        {
            RenderSummary(s.Diagnostics, s.StatusVisible);
        }

        // Skip assigning the text properties while the panel is collapsed.
        if (s.Rung == DiagnosticsRung.Full)
        {
            RenderDiagnostics(s.Diagnostics);
        }
    }

    /// <summary>Rung 2: four numbers, coloured only where a reading has crossed its threshold.</summary>
    private void RenderSummary(SessionDiagnosticsState d, bool statusVisible)
    {
        // The verdict hides while the status screen is up, so one problem is not reported twice. The numbers and
        // Details stay.
        SummaryHealth.Visibility = Vis(!statusVisible);
        SummaryHealthDivider.Visibility = Vis(!statusVisible);

        SummaryHealthText.Text = d.Health;
        SummaryTipText.Text = d.HealthTip;
        ToolTipService.SetToolTip(SummaryTipText, string.IsNullOrEmpty(d.HealthTip) ? null : d.HealthTip);
        RenderHealthDot(SummaryDot, d.HealthLevel);

        SummaryResolutionText.Text = d.HeroResolution;
        SummaryFpsText.Text = d.HeroFps;
        SummaryBitrateText.Text = d.HeroBitrate;
        SummaryLossText.Text = d.HeroLoss;

        // Resolution and bitrate have no threshold; only frames and loss can be wrong by themselves.
        ApplySeverity(SummaryFpsText, d.FramesSeverity);
        ApplySeverity(SummaryLossText, d.LossSeverity);

        RenderPills(SummaryPills, d, ref _renderedSummaryPillSignature);
    }

    /// <summary>Paint a value with its severity, or leave it in the default foreground when it is fine.</summary>
    private static void ApplySeverity(TextBlock value, MetricSeverity severity)
    {
        value.ClearValue(TextBlock.ForegroundProperty);

        if (severity != MetricSeverity.Normal && SeverityBrush(severity) is { } brush)
        {
            value.Foreground = brush;
        }
    }

    private void RenderDiagnostics(SessionDiagnosticsState d)
    {
        AdapterText.Text = d.Adapter;
        ColourText.Text = d.Colour;
        VideoFormatText.Text = d.VideoFormat;
        HdrOutputText.Text = d.HdrOutput;
        ToneMapPeakText.Text = d.ToneMapPeak;
        ToneMapPeakLabel.Visibility = ToneMapPeakText.Visibility = Vis(d.ToneMapPeak.Length > 0);

        HeroResolutionText.Text = d.HeroResolution;
        HeroFpsText.Text = d.HeroFps;
        HeroBitrateText.Text = d.HeroBitrate;
        RenderCapabilityPills(d);
        DecoderText.Text = d.Decoder;

        RequestedText.Text = d.Requested;
        AdaptiveText.Text = d.Adaptive;
        AdaptiveLabel.Visibility = Vis(d.AdaptiveVisible);
        AdaptiveText.Visibility = AdaptiveLabel.Visibility;

        ReasonText.Text = d.Reason;
        ReasonLabel.Visibility = Vis(d.ReasonVisible);
        ReasonText.Visibility = ReasonLabel.Visibility;

        LinkText.Text = d.Link;
        HeadroomUsedColumn.Width = new GridLength(d.HeadroomUsedFraction, GridUnitType.Star);
        HeadroomFreeColumn.Width = new GridLength(1 - d.HeadroomUsedFraction, GridUnitType.Star);
        HeadroomText.Text = d.Headroom;
        PowerText.Text = d.Power;

        AudioText.Text = d.Audio;
        DecodeText.Text = d.Decode;
        QueuesText.Text = d.Queues;
        PathText.Text = d.Path;

        HealthText.Text = d.Health;
        HealthTipText.Text = d.HealthTip;
        RenderHealthDot(HealthDot, d.HealthLevel);
    }

    /// <summary>Rebuild the full panel's pill row when the set has changed.</summary>
    private void RenderCapabilityPills(SessionDiagnosticsState d)
        => RenderPills(CapabilityPills, d, ref _renderedPillSignature);

    /// <summary>
    /// Rebuild a pill row, only when the set has changed. The cached signature belongs to the target: two rungs
    /// show the same pills, and a shared cache would let one convince the other it was up to date.
    /// </summary>
    private static void RenderPills(ItemsControl target, SessionDiagnosticsState d, ref string cachedSignature)
    {
        if (d.CapabilityPillSignature == cachedSignature)
        {
            return;
        }

        cachedSignature = d.CapabilityPillSignature;
        target.Items.Clear();

        foreach (CapabilityPill pill in d.CapabilityPills)
        {
            target.Items.Add(new Border
            {
                // Application.Current.Resources, not this page's: the pill styles are app-level.
                Style = (Style)Application.Current.Resources[
                    pill.Accent ? "RipcordAccentPillStyle" : "RipcordPillStyle"],
                Margin = new Thickness(0, 0, 6, 0),
                Child = new TextBlock
                {
                    Text = pill.Label,
                    Style = (Style)Application.Current.Resources[
                        pill.Accent ? "RipcordAccentPillTextStyle" : "RipcordPillTextStyle"],
                },
            });
        }
    }

    /// <summary>
    /// The dot carries the verdict's colour, not the headline. Theme brushes, looked up defensively so a missing
    /// key cannot crash the overlay.
    /// </summary>
    private void RenderHealthDot(Shape dot, StreamHealthLevel level)
    {
        string brushKey = level switch
        {
            StreamHealthLevel.Healthy => "SystemFillColorSuccessBrush",
            StreamHealthLevel.Warning => "SystemFillColorCautionBrush",
            StreamHealthLevel.Critical => "SystemFillColorCriticalBrush",
            _ => "TextFillColorSecondaryBrush",
        };

        if (Application.Current.Resources.TryGetValue(brushKey, out object? brush) && brush is Brush themed)
        {
            dot.Fill = themed;
        }
    }

    /// <summary>
    /// A plotted metric's stroke: neutral while the reading is inside its threshold. Null when the key is missing,
    /// so the caller keeps the previous stroke.
    /// </summary>
    private static Brush? SeverityBrush(MetricSeverity severity)
    {
        string key = severity switch
        {
            MetricSeverity.Warning => "SystemFillColorCautionBrush",
            MetricSeverity.Critical => "SystemFillColorCriticalBrush",
            _ => "TextFillColorSecondaryBrush",
        };

        return Application.Current.Resources.TryGetValue(key, out object? brush) && brush is Brush themed
            ? themed
            : null;
    }

    /// <summary>Put the console's mark and name where the connect animation lands the card's mark.</summary>
    private void ShowConnectIdentity()
    {
        if (_console is null)
        {
            ConnectIdentity.Visibility = Visibility.Collapsed;
            return;
        }

        ConsoleFamily family = ConsoleFamily.ForPlatformName(_console.Platform);
        ConnectMark.Accent = AccentResources.Brush(family.Accent);
        ConnectConsoleName.Text = _console.DisplayName;
        ConnectIdentity.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Light the trail as far as the connect has travelled. A terminal stage keeps the phase it failed in.
    /// </summary>
    private void RenderTrail(SessionViewState s)
    {
        bool hasPhase = s.StatusVisible && s.Phase is not null;

        StatusTrail.Visibility = Vis(hasPhase);

        // The bar shows only for progress the trail cannot describe, and never at rest.
        StatusBusyBar.Visibility = Vis(s.StatusVisible && s.Phase is null && s.StatusBusy);

        if (!hasPhase)
        {
            return;
        }

        int reached = s.Phase switch
        {
            ConnectPhase.Preparing => 1,
            ConnectPhase.Waking => 2,
            _ => 3,
        };

        // The console's accent, through AccentResources so high contrast falls back to a system brush. The wedge's
        // foreground is set in markup: looked up here it would take the Windows theme, not this page's Dark.
        ConsoleFamily family = ConsoleFamily.ForPlatformName(_console?.Platform);
        StatusTrail.Accent = AccentResources.Brush(family.Accent);
        StatusTrail.Reached = reached;

        // Breathes while it waits. Still and dimmed, not reddened, once the screen is asking the player for
        // something (design.md).
        StatusTrail.Breathing = s.StatusBusy && !s.StatusActionsVisible;
        StatusTrail.Opacity = s.StatusActionsVisible ? 0.5 : 1.0;
    }

    /// <summary>Groups of the instrument panel, in the order they read. Column order in a sheet, row order otherwise.</summary>
    private IEnumerable<FrameworkElement> DiagnosticsGroups()
        => [DiagGroupStatus, DiagGroupTarget, DiagGroupMetrics, DiagGroupPipeline, DiagGroupDevice];

    /// <summary>
    /// Lay the panel out as a row when it sits in a letterbox bar, where it also stops scrolling. In the pillarbox
    /// rail and the overlay it stays a tall narrow column.
    /// </summary>
    private void ApplyDiagnosticsLayout(bool sheet)
    {
        if (sheet == _diagnosticsIsSheet)
        {
            return;
        }

        _diagnosticsIsSheet = sheet;

        DiagnosticsBody.RowDefinitions.Clear();
        DiagnosticsBody.ColumnDefinitions.Clear();

        int index = 0;
        foreach (FrameworkElement group in DiagnosticsGroups())
        {
            if (sheet)
            {
                // Star-sized, not auto: sized to content, the sparklines get whatever width is left over.
                DiagnosticsBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow(group, 0);
                Grid.SetColumn(group, index);
            }
            else
            {
                DiagnosticsBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(group, index);
                Grid.SetColumn(group, 0);
            }

            index++;
        }
    }

    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Claim the pad for the console, or release it. Tied to the session being live, so the pad still drives the
    /// interface while "Connecting…" is on screen.
    /// </summary>
    private void UpdateSessionScope(bool live)
    {
        if (live && _sessionScope is null)
        {
            _sessionScope = new ShellInputScope(
                InputScopeKind.Session,

                // Forwarding resumes when this scope is on top and stops when anything covers it. Setting
                // SuspendInputForwarding also pushes one neutral frame, which releases whatever was physically held.
                onActivated: () => SetForwarding(true),
                onDeactivated: () => SetForwarding(false));

            // No focusRoot: uncovering a stream resumes forwarding and puts keys back on the video surface, not on
            // a HUD button.

            App.Input.Scopes.Push(_sessionScope);
            return;
        }

        if (!live)
        {
            ReleaseSessionScope();
        }
    }

    private void ReleaseSessionScope()
    {
        if (_sessionScope is { } scope)
        {
            App.Input.Scopes.Pop(scope);
            _sessionScope = null;
        }
    }

    private void SetForwarding(bool on)
    {
        if (_controller is not null)
        {
            _controller.SuspendInputForwarding = !on;
        }

        // A key held when the keys stopped being the console's would still be held when they are again.
        if (!on)
        {
            _inputSource?.ReleaseAllKeys();
        }
    }

    /// <summary>
    /// Set once an HDR stream could not be drawn here. Every later connect on this page asks for SDR.
    /// </summary>
    private bool _forceSdr;

    /// <summary>
    /// The HDR stream cannot be drawn on this GPU (no zero-copy path, or it failed). Reconnect asking for SDR,
    /// once; if that was already the answer, say so and stop, rather than reconnecting forever.
    /// </summary>
    private void OnTenBitUnrenderable()
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            _services.DiagnosticTrace?.Invoke("video: HDR stream cannot be drawn here; reconnecting in SDR");

            if (_forceSdr)
            {
                ShowStatus(
                    Strings.Session_CantShowStream,
                    Strings.Session_CantShowStreamDetail,
                    terminal: true);
                return;
            }

            _forceSdr = true;
            ShowStatus(Strings.Session_ReconnectingSdr, Strings.Session_ReconnectingSdrDetail, terminal: false);
            _ = RestartSessionAsync();
        });
    }

    private void OnDeviceLost(int reason)
    {
        _dispatcherQueue.TryEnqueue(() => ShowStatus(
            Strings.Session_DeviceReset,
            string.Format(CultureInfo.CurrentCulture, Strings.Session_DeviceResetDetail, reason),
            terminal: true));
    }

    // ---- immersive mode ----

    /// <summary>The shell, which owns presenter and chrome decisions a Page cannot make.</summary>
    private IShellNavigator Shell => _services.Shell;

    /// <summary>
    /// Fullscreen with the chrome out of the way, and the display kept awake: a gamepad is not user activity to
    /// Windows, so the screen would otherwise blank mid-game.
    /// </summary>
    private void EnterImmersiveMode()
    {
        KeepDisplayAwake(true);
        CoverVideoUntilFirstPicture();

        // A start preference, applied once per connection: Streaming resumes after every reconnect, and applying
        // it then would override the mode the player has chosen since.
        if (_settings.FullScreenOnConnect && !_enteredFullScreen && !_startModeApplied)
        {
            Shell.SetFullScreen(true);
            _enteredFullScreen = true;
        }

        _startModeApplied = true;
    }

    // Set once the start preference has been applied for this connection; cleared when it fails or ends, so a
    // fresh start (Try again) applies it again.
    private bool _startModeApplied;

    private void LeaveImmersiveMode()
    {
        KeepDisplayAwake(false);

        if (_enteredFullScreen)
        {
            Shell.SetFullScreen(false);
            _enteredFullScreen = false;
        }
    }

    private DispatcherQueueTimer? _videoCoverTimer;

    /// <summary>Shows <c>VideoCover</c> until the pipeline has a picture to draw. Nothing to do once it has one.</summary>
    private void CoverVideoUntilFirstPicture()
    {
        if (_pipeline is null || _pipeline.HasDecodedFrame)
        {
            return;
        }

        VideoCover.Visibility = Visibility.Visible;
        if (_videoCoverTimer is null)
        {
            _videoCoverTimer = DispatcherQueue.CreateTimer();
            _videoCoverTimer.Interval = TimeSpan.FromMilliseconds(30);
            _videoCoverTimer.Tick += (timer, _) =>
            {
                if (_pipeline is null || _pipeline.HasDecodedFrame)
                {
                    VideoCover.Visibility = Visibility.Collapsed;
                    timer.Stop();
                }
            };
        }

        _videoCoverTimer.Start();
    }

    /// <summary>Toggle fullscreen without disturbing the session. Bound to F11.</summary>
    private void ToggleFullScreen()
    {
        bool goingFullScreen = !Shell.IsFullScreen;
        Shell.SetFullScreen(goingFullScreen);
        _enteredFullScreen = goingFullScreen;
    }

    private static void KeepDisplayAwake(bool keepAwake)
    {
        // ES_CONTINUOUS resets the idle timers; dropping the flags restores normal power behaviour. P/Invoked
        // rather than using DisplayRequest, which is unreliable in a WinUI 3 desktop app.
        const uint EsContinuous = 0x80000000;
        const uint EsDisplayRequired = 0x00000002;
        const uint EsSystemRequired = 0x00000001;

        _ = SetThreadExecutionState(keepAwake
            ? EsContinuous | EsDisplayRequired | EsSystemRequired
            : EsContinuous);
    }

    // DllImport, not LibraryImport, which would require AllowUnsafeBlocks for the whole project.
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private Task ShowExitHintBriefly()
    {
        // With no controller attached, the gesture is no way out: name Esc instead.
        if (_settings.ExitGesture == ExitGesture.None || !App.Input.PadAttached)
        {
            ExitHintText.Text = Strings.Session_PressEscToLeave;
        }
        else
        {
            ExitHintText.Text =
                string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.Session_GestureToLeave,
                    ExitGestureDetector.Describe(_settings.ExitGesture, App.Input.PadFamily));
        }

        ExitHint.Visibility = Visibility.Visible;
        return HideExitHintAfterDelay();
    }

    /// <summary>
    /// Hide the hint after a few seconds. Guarded: the page can be torn down while this is pending.
    /// </summary>
    private async Task HideExitHintAfterDelay()
    {
        long token = ++_hintToken;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(6));
        }
        catch (Exception)
        {
            return;
        }

        // A newer hint superseded this one, or the page is going away.
        if (token != _hintToken || _leaving)
        {
            return;
        }

        ExitHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>Distinguishes successive hints so an older timer cannot hide a newer message.</summary>
    private long _hintToken;

    // ---- leaving ----

    /// <summary>
    /// The session's own keys: Escape steps out, F11 toggles fullscreen, F3 toggles diagnostics. True when one
    /// was handled. Declines while a popup or dialog is open: this runs on a tunnelling handler at the window
    /// root, so it sees Escape before the dialog does.
    /// </summary>
    private bool TryHandleReservedKey(Windows.System.VirtualKey key)
    {
        // Tooltips are popups too and do not count: only a dialog or a flyout declines.
        if (XamlRoot is not null
            && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(popup => popup.Child is not ToolTip))
        {
            return false;
        }

        switch (key)
        {
            case Windows.System.VirtualKey.Escape:
                if (Shell.IsFullScreen)
                {
                    LeaveImmersiveMode();
                    ShowWindowedHintBriefly();
                }
                else
                {
                    LeaveSession();
                }

                return true;

            case Windows.System.VirtualKey.F11:
                ToggleFullScreen();
                return true;

            case Windows.System.VirtualKey.F3:
                ToggleDiagnosticsPanel();
                return true;

            default:
                return false;
        }
    }

    /// <summary>Escape steps back one level: fullscreen, then windowed, then leave the session.</summary>
    private void ExitAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;

        if (Shell.IsFullScreen)
        {
            LeaveImmersiveMode();
            ShowWindowedHintBriefly();
            return;
        }

        LeaveSession();
    }

    private void FullScreenAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleFullScreen();
    }

    /// <summary>Tell the user Escape again will disconnect, so the two-step behaviour is discoverable.</summary>
    private void ShowWindowedHintBriefly()
    {
        ExitHintText.Text = Strings.Session_WindowedHint;
        ExitHint.Visibility = Visibility.Visible;
        _ = HideExitHintAfterDelay();
    }

    private void LeaveButton_Click(object sender, RoutedEventArgs e) => LeaveSession();

    /// <summary>To the account settings, under the stream layer, then out of it: the failure said to sign in again.</summary>
    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        Shell.ShowSettings(SettingsDestination.Account);
        LeaveSession();
    }

    /// <summary>Leave the stream layer, as "Back to consoles" does: the window's Back from a pad.</summary>
    internal void Leave() => LeaveSession();

    /// <summary>
    /// Where a pad lands on this page: Try again once a connect has failed, the way out while one runs long, and
    /// otherwise nothing, since a live stream takes the pad and the window does not seed focus over it.
    /// </summary>
    Control? IInitialFocusTarget.InitialFocus
        => StatusActions.Visibility == Visibility.Visible
                ? (_viewModel.State.StatusLeadsBack ? LeaveButton : RetryButton)
            : ConnectEscape.Visibility == Visibility.Visible ? ConnectEscape
            : null;

    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        // A fresh controller: the previous one reached a terminal state and will not restart.
        _ = RestartSessionAsync();
    }

    private async Task RestartSessionAsync()
    {
        ShowStatus(Strings.Session_Connecting, Strings.Session_StartingNewSession, terminal: false);

        // The whole attempt, not just the controller: StartSessionAsync would overwrite a pipeline, timer, trace
        // and cancellation source that still hold a device, a decoder, a swap chain and a worker thread.
        await TeardownAttemptAsync();
        await StartSessionAsync();
    }

    /// <summary>
    /// Dismiss the stream layer, which unloads this page and starts the teardown. A live session first confirms
    /// (unless that is turned off) and offers rest or awake; a non-live one skips the prompt.
    /// </summary>
    private async void LeaveSession()
    {
        if (_leaving || _confirmingLeave)
        {
            return;
        }

        bool isLive = _controller?.CurrentStatus.IsLive == true;
        bool restMode = isLive && _settings.RestConsoleOnDisconnect;

        if (isLive && _settings.ConfirmOnDisconnect)
        {
            _confirmingLeave = true;

            // ModalHost gives the prompt the pad: the session scope's deactivation suspends forwarding and
            // releases what is held, and the pop restores forwarding on every exit path.
            try
            {
                var dialog = new DisconnectDialog(_settings.RestConsoleOnDisconnect) { XamlRoot = XamlRoot };
                if (await ModalHost.ShowAsync(dialog) != ContentDialogResult.Primary)
                {
                    return; // "Stay connected": the session keeps running
                }

                restMode = dialog.RestConsole;
            }
            catch (Exception)
            {
                // A dialog that cannot show must not trap the user in the session: leave with the standing default.
            }
            finally
            {
                _confirmingLeave = false;
            }
        }

        if (_leaving)
        {
            return; // teardown began while the dialog was up
        }

        _leaving = true;
        _connectCts?.Cancel();

        // The rest choice is made at disconnect, so push it to the live session before teardown reads it.
        if (_controller is not null)
        {
            _controller.RestConsoleOnDisconnect = restMode;
        }

        LeaveImmersiveMode();
        // The window gets the console and the rest intent, so the consoles list can re-probe and watch it settle.
        Shell.CloseStream(_console?.Id, restMode);
    }

    // ---- input ----

    /// <summary>
    /// A pad was attached or detached. Maps the transport enum onto the portable one; the rest is the view-model's.
    /// </summary>
    private void OnConnectionChanged(ControllerConnectionEvent evt)
        => _viewModel.ApplyControllerConnection(
            evt.ControllerId,
            evt.Connected,
            evt.Transport switch
            {
                ControllerTransport.Usb => ControllerLink.Usb,
                ControllerTransport.Bluetooth => ControllerLink.Bluetooth,
                _ => ControllerLink.Unknown,
            },
            evt.Source);

    private void OnPadFrame(ControllerStateFrame frame)
    {
        // To the console first: this is the only path a pad frame takes into _inputSource.
        _padFrames.OnNext(frame);

        // Runs on the input thread. The exit gesture is evaluated here because MainWindow ignores the pad while a
        // stream is capturing it.
        bool exit = _exitDetector?.Update(frame, DateTimeOffset.UtcNow) == true;
        double progress = _exitDetector?.Progress ?? 0;

        _dispatcherQueue.TryEnqueue(() =>
        {
            if (exit)
            {
                LeaveSession();
                return;
            }

            ExitProgressBar.Value = progress;
            ExitProgressPanel.Visibility = progress is > 0 and < 1 ? Visibility.Visible : Visibility.Collapsed;

            // Nothing else reads the frame on the UI thread; the live pad readout is in Settings.
        });
    }

    // ---- panel geometry ----

    private void OnVideoPanelSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSwapChainSize();

    private void OnVideoPanelScaleChanged(SwapChainPanel sender, object args) => UpdateSwapChainSize();

    private void UpdateSwapChainSize()
    {
        if (_pipeline is null)
        {
            return;
        }

        float scaleX = VideoPanel.CompositionScaleX;
        float scaleY = VideoPanel.CompositionScaleY;
        int width = Math.Max(1, (int)Math.Round(VideoPanel.ActualWidth * scaleX));
        int height = Math.Max(1, (int)Math.Round(VideoPanel.ActualHeight * scaleY));

        _pipeline.Resize(width, height);
        _pipeline.SetCompositionScale(scaleX, scaleY);

        // Black until the first frame: the swap chain's buffers start transparent, and a transparent panel shows
        // the window under it, white in Light. Queued after the resize so it clears the buffers that will be shown.
        // A live stream has not drawn yet when the window goes full screen on connect, so the pipeline is asked
        // too. Its presented count is no answer: it rises while the decoder is still producing nothing.
        if (!_viewModel.State.IsStreamLive || !_pipeline.HasDecodedFrame)
        {
            _pipeline.RenderClear(0, 0, 0);
        }
    }

    // ---- diagnostics ----

    /// <summary>
    /// Move focus off the on-screen chrome after it is used, so a button does not keep a focus ring or get
    /// re-triggered by Enter. Only when keyboard input is active; otherwise it would break Tab access to those
    /// buttons. Key delivery does not depend on it.
    /// </summary>
    private void FocusStreamSurface()
    {
        if (_keyboardActive)
        {
            // Programmatic, the one exception to visible focus: a focus visual here would be a rectangle over
            // the game.
            Focus(FocusState.Programmatic);
        }
    }

    private void StreamSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        FocusStreamSurface();
        ShowTouchControls();
    }

    private void StreamSurface_PointerMoved(object sender, PointerRoutedEventArgs e) => ShowTouchControls();

    /// <summary>
    /// Reveal the on-screen controls and restart their idle timer. Any pointer or touch activity brings them back.
    /// </summary>
    private void ShowTouchControls()
    {
        // Only over a live stream: before one the console is not listening.
        if (!_viewModel.State.IsStreamLive)
        {
            return;
        }

        TouchControls.Visibility = Visibility.Visible;

        _touchControlsTimer ??= new DispatcherTimer { Interval = TouchControlsIdleTimeout };
        _touchControlsTimer.Tick -= TouchControlsTimer_Tick;
        _touchControlsTimer.Tick += TouchControlsTimer_Tick;
        _touchControlsTimer.Stop();
        _touchControlsTimer.Start();
    }

    private void TouchControlsTimer_Tick(object? sender, object e)
    {
        _touchControlsTimer?.Stop();

        // Never hide mid-press: releasing a button the user is still holding would send a phantom release.
        if (_virtualButtonsHeld != ControllerButtons.None)
        {
            ShowTouchControls();
            return;
        }

        TouchControls.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Take the bar away because the stream went, releasing anything held on it first: a button left asserted
    /// would be held in the next stream.
    /// </summary>
    private void HideTouchControls()
    {
        _touchControlsTimer?.Stop();

        foreach (ControllerButtons button in Enum.GetValues<ControllerButtons>())
        {
            if (button != ControllerButtons.None && _virtualButtonsHeld.HasFlag(button))
            {
                _inputSource?.SetVirtualButton(button, pressed: false);
            }
        }

        _virtualButtonsHeld = ControllerButtons.None;
        TouchControls.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Wire the console buttons' pointer events, and Click for everything that is not a pointer. Registered in
    /// code with <c>handledEventsToo: true</c>: ButtonBase marks PointerPressed and PointerReleased handled before
    /// any XAML-declared handler runs.
    /// </summary>
    private void WireConsoleButtons()
    {
        foreach (Button button in new[] { PsButton, CreateButton, OptionsButton, TouchpadButton })
        {
            button.AddHandler(
                PointerPressedEvent, new PointerEventHandler(ConsoleButton_PointerPressed), handledEventsToo: true);
            button.AddHandler(
                PointerReleasedEvent, new PointerEventHandler(ConsoleButton_PointerReleased), handledEventsToo: true);

            // A drag off the button must release it, or it stays asserted for the rest of the session.
            button.AddHandler(
                PointerCaptureLostEvent, new PointerEventHandler(ConsoleButton_PointerReleased), handledEventsToo: true);

            // Click, for everything that isn't a pointer: Enter or Space, Narrator's Invoke, a pad's Accept.
            button.Click += ConsoleButton_Click;

            // Nothing can be sent without an input source.
            button.IsEnabled = _inputSource is not null;
        }
    }

    /// <summary>
    /// Press a console button from the bar with a pointer. Pointer events, not Click, so a hold reads as a hold:
    /// holding PS opens the console's power menu.
    /// </summary>
    private void ConsoleButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } || !Enum.TryParse(name, out ControllerButtons button))
        {
            return;
        }

        _virtualButtonsHeld |= button;
        _pointerDrivenButtons |= button;
        _pointerPressedAt[button] = System.Diagnostics.Stopwatch.GetTimestamp();
        _inputSource?.SetVirtualButton(button, pressed: true);
        ShowTouchControls();
    }

    // When each pointer-held console button went down, so its release can be held back to a minimum press.
    private readonly Dictionary<ControllerButtons, long> _pointerPressedAt = [];

    /// <summary>
    /// A press from anything but a pointer: a tap, held long enough for the console to see it. A pointer press
    /// raises Click too, on release, after it has already pressed and released the button; that one is skipped.
    /// </summary>
    private async void ConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } || !Enum.TryParse(name, out ControllerButtons button))
        {
            return;
        }

        if ((_pointerDrivenButtons & button) != 0)
        {
            _pointerDrivenButtons &= ~button;
            return;
        }

        _inputSource?.SetVirtualButton(button, pressed: true);
        await Task.Delay(ConsoleButtonTap);
        _inputSource?.SetVirtualButton(button, pressed: false);
    }

    /// <summary>
    /// Release a pointer-held console button, never sooner than <see cref="ConsoleButtonTap"/> after it went
    /// down: a release sent at once could fall between two input reports and never reach the console. A longer
    /// hold is released exactly when the pointer lets go.
    /// </summary>
    private async void ConsoleButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } || !Enum.TryParse(name, out ControllerButtons button))
        {
            return;
        }

        // PointerCaptureLost is wired to this too: a drag off the button must release it, or it stays held forever.
        _virtualButtonsHeld &= ~button;
        ShowTouchControls();

        if (_pointerPressedAt.Remove(button, out long pressedAt))
        {
            TimeSpan held = System.Diagnostics.Stopwatch.GetElapsedTime(pressedAt);
            if (held < ConsoleButtonTap)
            {
                _releasesWaiting |= button;
                await Task.Delay(ConsoleButtonTap - held);
                _releasesWaiting &= ~button;

                // Pressed again while the release was waiting: that press owns the button now.
                if (_virtualButtonsHeld.HasFlag(button))
                {
                    return;
                }
            }
        }
        else if (_releasesWaiting.HasFlag(button))
        {
            // The second of a release and a capture-lost for one press; the first is already seeing it out.
            return;
        }

        _inputSource?.SetVirtualButton(button, pressed: false);
    }

    // Console buttons whose release is waiting out the minimum press.
    private ControllerButtons _releasesWaiting;



    /// <summary>Re-bound the diagnostics panel to the window, so its body scrolls instead of overflowing.</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyDiagnosticsHeightLimit();

    /// <summary>
    /// Keep the bottom band above the window's button prompts, which cover <paramref name="inset"/> pixels of the
    /// bottom edge. See BottomBand in the markup; the window calls this whenever the prompts change.
    /// </summary>
    public void SetBottomInset(double inset) => BottomBand.Margin = new Thickness(0, 0, 0, inset);

    private void ApplyDiagnosticsHeightLimit() => ApplyDiagnosticsPlacement();

    /// <summary>
    /// Put the instrument panel where the video isn't. <c>HudPlacement</c> decides: a rail centred in a pillarbox,
    /// a <see cref="DiagnosticsPlacement.Sheet"/> along the bottom of a letterbox (see
    /// <see cref="ApplyDiagnosticsLayout"/>), otherwise an overlay on the picture's top-left corner. A panel the
    /// player has moved stays where they put it. The summary strip is held to the picture's width.
    /// </summary>
    private void ApplyDiagnosticsPlacement()
    {
        SessionDiagnosticsState d = _viewModel.State.Diagnostics;
        HudLayout layout = HudPlacement.For(ActualWidth, ActualHeight, d.VideoWidth, d.VideoHeight);

        // The panel is MaxWidth-constrained, not fixed, so it has no width until it has been measured.
        double panelWidth = DiagnosticsPanel.ActualWidth > 0
            ? DiagnosticsPanel.ActualWidth
            : DiagnosticsPanel.MaxWidth;

        // The summary strip is held to the picture's width. PillarWidth is one bar, so the picture is the
        // viewport less two of them.
        double pictureWidth = ActualWidth - (layout.PillarWidth * 2);
        DiagnosticsSummary.MaxWidth = pictureWidth > 120 && double.IsFinite(pictureWidth)
            ? pictureWidth
            : double.PositiveInfinity;

        DiagnosticsPutBackButton.Visibility = Vis(_panelFrame is not null);

        // Where the player put it, once they have: their size, wholly inside the window.
        if (_panelFrame is { } frame)
        {
            ApplyPanelRect(MovablePanel.Place(frame, ActualWidth, ActualHeight));
            return;
        }

        bool sheet = layout.Placement == DiagnosticsPlacement.Sheet;
        ApplyDiagnosticsLayout(sheet);

        // Centre the rail in the pillar it claims, not against the window edge.
        double inset = layout.Placement == DiagnosticsPlacement.Rail && double.IsFinite(panelWidth)
            ? Math.Max(16, (layout.PillarWidth - panelWidth) / 2)
            : 16;

        // A sheet must not grow past the bar it sits in, or it covers the picture. Anything else is bounded by the
        // window, so its body scrolls.
        Assign(DiagnosticsPanel, WidthProperty, double.NaN);
        Assign(DiagnosticsPanel, HeightProperty, double.NaN);
        Assign(DiagnosticsPanel, MaxWidthProperty, sheet ? double.PositiveInfinity : 400d);
        Assign(DiagnosticsPanel, MaxHeightProperty, Math.Max(120, sheet ? layout.BarHeight - 32 : ActualHeight - 48));
        Assign(DiagnosticsPanel, HorizontalAlignmentProperty, sheet ? HorizontalAlignment.Stretch : HorizontalAlignment.Left);
        Assign(DiagnosticsPanel, VerticalAlignmentProperty, sheet ? VerticalAlignment.Bottom : VerticalAlignment.Top);
        Assign(DiagnosticsPanel, MarginProperty, new Thickness(inset, 16, 16, 16));
    }

    /// <summary>
    /// Set a property only when it changes. Placement runs on every state change, and reassigning a value
    /// invalidates layout whether or not it differs.
    /// </summary>
    private static void Assign(FrameworkElement element, DependencyProperty property, object value)
    {
        if (!Equals(element.GetValue(property), value))
        {
            element.SetValue(property, value);
        }
    }

    // ---- the movable panel ----
    //
    // The full panel goes where HudPlacement puts it until the player moves it: dragged by its header, resized from
    // any edge, and kept from one stream to the next. "Put back", or a double-click on the header, returns it.
    // Pointer only: nothing on the stream layer takes the pad.

    // Where the player put it, or null for where it goes by itself.
    private PanelFrame? _panelFrame;
    private bool _panelDragging;
    private PanelEdges _panelGrip;
    private PanelRect _panelDragStart;
    private Windows.Foundation.Point _panelPointerStart;

    private void ApplyPanelRect(PanelRect rect)
    {
        ApplyDiagnosticsLayout(MovablePanel.ArrangesAsRow(rect.Width, rect.Height));
        Assign(DiagnosticsPanel, MaxWidthProperty, double.PositiveInfinity);
        Assign(DiagnosticsPanel, MaxHeightProperty, double.PositiveInfinity);
        Assign(DiagnosticsPanel, WidthProperty, rect.Width);
        Assign(DiagnosticsPanel, HeightProperty, rect.Height);
        Assign(DiagnosticsPanel, HorizontalAlignmentProperty, HorizontalAlignment.Left);
        Assign(DiagnosticsPanel, VerticalAlignmentProperty, VerticalAlignment.Top);
        Assign(DiagnosticsPanel, MarginProperty, new Thickness(rect.Left, rect.Top, 0, 0));
    }

    private void WireMovablePanel()
    {
        // handledEventsToo: the scroller inside takes its own presses, and an edge runs along it.
        DiagnosticsPanel.AddHandler(PointerPressedEvent, new PointerEventHandler(OnPanelPointerPressed), true);
        DiagnosticsPanel.AddHandler(PointerMovedEvent, new PointerEventHandler(OnPanelPointerMoved), true);
        DiagnosticsPanel.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnPanelPointerReleased), true);
        DiagnosticsPanel.PointerCaptureLost += (_, _) => EndPanelDrag();
        DiagnosticsPanel.PointerExited += (_, _) =>
        {
            if (!_panelDragging)
            {
                ProtectedCursor = null;
            }
        };
        DiagnosticsHeader.DoubleTapped += (_, e) =>
        {
            if (!IsInsideButton(e.OriginalSource))
            {
                e.Handled = true;
                PutPanelBack();
            }
        };
    }

    private void OnPanelPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Microsoft.UI.Input.PointerPoint point = e.GetCurrentPoint(DiagnosticsPanel);
        if (_panelDragging || !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        PanelEdges edges = MovablePanel.EdgesAt(
            DiagnosticsPanel.ActualWidth, DiagnosticsPanel.ActualHeight, point.Position.X, point.Position.Y);
        if (edges == PanelEdges.None && (!IsInsideHeader(e) || IsInsideButton(e.OriginalSource)))
        {
            return;
        }

        Windows.Foundation.Point origin = DiagnosticsPanel.TransformToVisual(this).TransformPoint(default);
        _panelDragStart = new PanelRect(origin.X, origin.Y, DiagnosticsPanel.ActualWidth, DiagnosticsPanel.ActualHeight);
        _panelPointerStart = e.GetCurrentPoint(this).Position;
        _panelGrip = edges;
        _panelDragging = DiagnosticsPanel.CapturePointer(e.Pointer);
        e.Handled = _panelDragging;
    }

    private void OnPanelPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panelDragging)
        {
            Windows.Foundation.Point over = e.GetCurrentPoint(DiagnosticsPanel).Position;
            PanelEdges edges = MovablePanel.EdgesAt(DiagnosticsPanel.ActualWidth, DiagnosticsPanel.ActualHeight, over.X, over.Y);
            ProtectedCursor = CursorFor(edges, edges == PanelEdges.None && IsInsideHeader(e) && !IsInsideButton(e.OriginalSource));
            return;
        }

        Windows.Foundation.Point now = e.GetCurrentPoint(this).Position;
        double dx = now.X - _panelPointerStart.X;
        double dy = now.Y - _panelPointerStart.Y;
        PanelRect rect = _panelGrip == PanelEdges.None
            ? MovablePanel.Move(_panelDragStart, dx, dy, ActualWidth, ActualHeight)
            : MovablePanel.Resize(_panelDragStart, _panelGrip, dx, dy, ActualWidth, ActualHeight);

        _panelFrame = MovablePanel.ToFrame(rect, ActualWidth, ActualHeight);
        DiagnosticsPutBackButton.Visibility = Visibility.Visible;
        ApplyPanelRect(rect);
        e.Handled = true;
    }

    private void OnPanelPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_panelDragging)
        {
            DiagnosticsPanel.ReleasePointerCapture(e.Pointer);
            EndPanelDrag();
            e.Handled = true;
        }
    }

    private void EndPanelDrag()
    {
        if (!_panelDragging)
        {
            return;
        }

        _panelDragging = false;
        ProtectedCursor = null;
        SavePanelFrame();
        FocusStreamSurface();
    }

    private void DiagnosticsPutBackButton_Click(object sender, RoutedEventArgs e)
    {
        PutPanelBack();
        FocusStreamSurface();
    }

    private void PutPanelBack()
    {
        _panelFrame = null;
        SavePanelFrame();
        ApplyDiagnosticsPlacement();
    }

    /// <summary>Kept for the next stream. Saved once a drag ends, never per move.</summary>
    private void SavePanelFrame()
    {
        try
        {
            _settingsStore.Save(_settingsStore.Current with { DiagnosticsPanelFrame = _panelFrame });
        }
        catch (Exception)
        {
            // Where it sits now is still right; only the next stream would not remember it.
        }
    }

    private bool IsInsideHeader(PointerRoutedEventArgs e)
    {
        Windows.Foundation.Point p = e.GetCurrentPoint(DiagnosticsHeader).Position;
        return p.X >= 0 && p.Y >= 0 && p.X <= DiagnosticsHeader.ActualWidth && p.Y <= DiagnosticsHeader.ActualHeight;
    }

    private bool IsInsideButton(object source)
    {
        for (DependencyObject? node = source as DependencyObject;
             node is not null && !ReferenceEquals(node, DiagnosticsPanel);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    private static Microsoft.UI.Input.InputCursor? CursorFor(PanelEdges edges, bool header)
    {
        Microsoft.UI.Input.InputSystemCursorShape? shape = edges switch
        {
            PanelEdges.Left | PanelEdges.Top or PanelEdges.Right | PanelEdges.Bottom
                => Microsoft.UI.Input.InputSystemCursorShape.SizeNorthwestSoutheast,
            PanelEdges.Right | PanelEdges.Top or PanelEdges.Left | PanelEdges.Bottom
                => Microsoft.UI.Input.InputSystemCursorShape.SizeNortheastSouthwest,
            PanelEdges.Left or PanelEdges.Right => Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast,
            PanelEdges.Top or PanelEdges.Bottom => Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth,
            _ => header ? Microsoft.UI.Input.InputSystemCursorShape.SizeAll : null,
        };

        return shape is { } s ? Microsoft.UI.Input.InputSystemCursor.Create(s) : null;
    }

    private void SaveDiagnosticsAccelerator_Invoked(
        KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        SaveDiagnostics();
    }

    private void SaveDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        SaveDiagnostics();
        FocusStreamSurface();
    }

    /// <summary>
    /// Open the session trace: one CSV per session, beside the F8 reports, recording every stats tick.
    /// </summary>
    private void StartTrace()
    {
        try
        {
            PruneOldTraces();

            string path = System.IO.Path.Combine(
                _services.Paths.StateDirectory,
                $"session-trace-{DateTime.Now:yyyyMMdd-HHmmss}.csv");

            _trace = new StreamWriter(path, append: false) { AutoFlush = false };
            _tracePreambleWritten = false;
            _tracePreambleWaits = 0;

            // Show where it went. Written from %LOCALAPPDATA%, so a screenshot of the HUD does not carry the
            // Windows user name (DiagnosticFiles.ForScreen).
            _tracePath = path;
            DiagnosticsSavedText.Text = $"tracing to: {ForScreen(path)}";

            // The preamble is not written here: see WriteTracePreamble.
        }
        catch (Exception ex)
        {
            // A diagnostics action never takes a live session with it.
            _trace = null;
            Debug.WriteLine($"[Ripcord] session trace could not be started: {ex}");
        }
    }

    /// <summary>Rows to wait for an adapter name before writing the preamble without one.</summary>
    private const int TracePreambleMaxWaits = 40;

    /// <summary>
    /// Write the preamble, once, as late as the adapter name allows. The adapter is only resolved on the first
    /// decoded frame, so the preamble waits for it, at most <see cref="TracePreambleMaxWaits"/> rows.
    /// </summary>
    private void WriteTracePreamble()
    {
        if (_trace is null || _tracePreambleWritten)
        {
            return;
        }

        string adapter = _pipelineStats.AdapterDescription;
        if (string.IsNullOrWhiteSpace(adapter))
        {
            if (++_tracePreambleWaits < TracePreambleMaxWaits)
            {
                return;
            }

            // Said plainly, so a reader can tell an unknown adapter from a missing field.
            adapter = "unknown (no frame decoded)";
        }

        SessionConfig config = _settings.ToSessionConfig();
        foreach (string line in SessionSampleLog.Preamble(
            typeof(SessionPage).Assembly.GetName().Version?.ToString() ?? "unknown",
            adapter, config.CodecPreference.ToString(),
            _settings.Width, _settings.Height, _settings.TargetFps, _settings.BitrateKbps))
        {
            _trace.WriteLine(line);
        }

        _tracePreambleWritten = true;
        _trace.Flush();
    }

    /// <summary>Write one row. Flushed on a cadence, not every line.</summary>
    private void AppendTrace()
    {
        if (_trace is null || _viewModel.LastSample is not { } sample)
        {
            return;
        }

        try
        {
            // The preamble gates the rows; the wait is bounded (see WriteTracePreamble).
            WriteTracePreamble();
            if (!_tracePreambleWritten)
            {
                return;
            }

            _trace.WriteLine(SessionSampleLog.Row(sample));

            if (++_traceRowsSinceFlush >= 20)
            {
                _traceRowsSinceFlush = 0;
                _trace.Flush();
            }
        }
        catch (Exception ex)
        {
            // Stop tracing rather than throwing every tick for the rest of the session.
            Debug.WriteLine($"[Ripcord] session trace stopped: {ex}");
            StopTrace();
        }
    }

    private void StopTrace()
    {
        StreamWriter? trace = _trace;
        _trace = null;

        try
        {
            trace?.Flush();
            trace?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Ripcord] session trace close failed: {ex}");
        }
    }

    private static string ForScreen(string path)
        => DiagnosticFiles.ForScreen(path, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>
    /// Keep the newest <see cref="DiagnosticFiles.SessionTracesKept"/> traces and delete the rest, before a new one
    /// is started. Only this app's own trace files, by name pattern, in its own state folder.
    /// </summary>
    private void PruneOldTraces()
    {
        try
        {
            var directory = new DirectoryInfo(_services.Paths.StateDirectory);
            if (!directory.Exists)
            {
                return;
            }

            IEnumerable<(string, DateTime)> traces = directory
                .EnumerateFiles("session-trace-*.csv")
                .Select(f => (f.FullName, f.LastWriteTimeUtc));

            // One fewer than the limit, because the trace about to be started is the newest.
            foreach (string old in DiagnosticFiles.ToPrune(traces, DiagnosticFiles.SessionTracesKept - 1))
            {
                File.Delete(old);
            }
        }
        catch (Exception ex)
        {
            // Housekeeping: a failure here must not cost the session or its new trace.
            Debug.WriteLine($"[Ripcord] old session traces could not be pruned: {ex.Message}");
        }
    }

    /// <summary>
    /// Write a plain-text snapshot of everything the overlay knows to the state directory, for machines where
    /// nothing can be attached to the process.
    /// </summary>
    private void SaveDiagnostics()
    {
        try
        {
            string directory = _services.Paths.StateDirectory;

            // Timestamped, not overwritten, so two runs can be compared.
            string path = System.IO.Path.Combine(
                directory,
                $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

            File.WriteAllText(path, BuildDiagnosticsReport());

            // Show where it went.
            DiagnosticsSavedText.Text = _tracePath is null
                ? $"saved: {ForScreen(path)}"
                : $"saved: {ForScreen(path)}  ·  trace: {ForScreen(_tracePath)}";
        }
        catch (Exception ex)
        {
            // Never let a diagnostics action be the thing that kills a live session.
            DiagnosticsSavedText.Text = $"could not save: {ex.Message}";
            Debug.WriteLine($"[Ripcord] diagnostics save failed: {ex}");
        }
    }

    /// <summary>
    /// The saved diagnostics text, composed in <see cref="SessionDiagnosticsReport"/> from the facts only this
    /// front end can supply.
    /// </summary>
    private string BuildDiagnosticsReport() => SessionDiagnosticsReport.Build(
        DateTimeOffset.Now,
        new DiagnosticsHostInfo(
            AppVersion: typeof(SessionPage).Assembly.GetName().Version?.ToString() ?? "unknown",
            OperatingSystem: $"{Environment.OSVersion} ({RuntimeInformation.OSArchitecture})",
            InputSourceName: App.Input.SourceName,
            Lifecycle: _controller?.CurrentStatus.Lifecycle,
            LifecycleDetail: _controller?.CurrentStatus.Detail ?? string.Empty,
            ReconnectAttempt: _controller?.CurrentStatus.ReconnectAttempt ?? 0),
        _settings,
        _viewModel.State,
        ReadTelemetry(),
        _pipelineStats,
        _viewModel.FpsHistory,
        _viewModel.LossHistory,
        _viewModel.RttHistory,
        _viewModel.BitrateHistory);


    /// <summary>
    /// Route a key press to the console. Marked handled only when the key is actually bound, so unbound keys still
    /// reach the window's own shortcuts.
    /// </summary>
    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // The session's reserved keys are handled here, not as accelerators: a KeyboardAccelerator only fires
        // while focus is inside its scope, and focus leaves this page on the first click on the video.
        if (TryHandleReservedKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        if (_inputSource is null || TypingSomewhere() || !KeysGoToTheConsole)
        {
            return;
        }

        // Handled stops a bound key from also triggering a menu mnemonic or the XAML focus engine.
        e.Handled = _inputSource.KeyDown((int)e.Key);
    }

    /// <summary>
    /// Whether a key press belongs to the console: only while the session is live and nothing covers it.
    /// Otherwise Tab, Enter, Space and the arrows are the page's own, for its buttons and dialogs.
    /// </summary>
    private bool KeysGoToTheConsole
        => _sessionScope is not null && App.Input.Scopes.IsActive(InputScopeKind.Session);


    /// <summary>
    /// Whether a text-entry control has focus. The key handlers sit on the window root, so without this a bound
    /// key typed into a field would go to the console instead.
    /// </summary>
    private bool TypingSomewhere()
        => FocusManager.GetFocusedElement(XamlRoot) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox;

    private void OnPageKeyUp(object sender, KeyRoutedEventArgs e)
    {
        // No typing guard on release: a key that went to the console on press must be released there too, or it
        // stays held.
        if (_inputSource is null)
        {
            return;
        }

        // Released there either way, but only kept from the page while the keys are the console's: a button
        // is pressed by Space on its release.
        bool bound = _inputSource.KeyUp((int)e.Key);
        e.Handled = bound && KeysGoToTheConsole;
    }

    /// <summary>Release every held key when the window is deactivated (see the subscription for why).</summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            _inputSource?.ReleaseAllKeys();

            // As for the keys: a virtual button held when focus left would stay asserted.
            _virtualButtonsHeld = ControllerButtons.None;
            _inputSource?.ReleaseVirtualButtons();
        }
    }

    private void ToggleDiagnostics(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ToggleDiagnosticsPanel();
        args.Handled = true;
    }

    private void DiagnosticsDetailButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ShowDiagnosticsDetail();

        // Hand focus back, or the button keeps it and swallows Space before it reaches the console.
        FocusStreamSurface();
    }

    private void DiagnosticsLessButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.HideDiagnosticsDetail();
        FocusStreamSurface();
    }

    private void DiagnosticsToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleDiagnosticsPanel();

        // Hand focus back, or every subsequent Space re-toggles the panel instead of reaching the console.
        FocusStreamSurface();
    }

    /// <summary>
    /// Show the HUD or hide it, at whatever rung it was last at, never a step deeper (see
    /// <see cref="SessionViewModel.ToggleDiagnostics"/>).
    /// </summary>
    private void ToggleDiagnosticsPanel()
    {
        _viewModel.ToggleDiagnostics();

        // Rendering is skipped while a rung is hidden, so catch the graph up now; Render already did the text.
        if (_viewModel.State.Rung == DiagnosticsRung.Full)
        {
            RenderGraph();
        }
    }

    /// <summary>
    /// One diagnostics sample. Does not require a live session: the GPU and decoder rows are meaningful before one
    /// exists. Rates, thresholds and wording live in <see cref="SessionViewModel.Sample"/>; this reads the live
    /// objects and redraws the sparklines.
    /// </summary>
    private void StatsTick(object? sender, object e)
    {
        // The connect gate needs the clock: ConnectFlow reports only on change, so a hung stage would never
        // promote its own line. Ticked before sampling and unconditionally, since the connect runs before any
        // telemetry.
        _viewModel.TickConnect();

        // Sampled whether or not the panel is showing; only the drawing is gated on visibility. False means the
        // sample was skipped (no pipeline, or too soon for a rate), so there is nothing new to plot.
        bool sampled = _viewModel.Sample(ReadTelemetry());

        if (sampled)
        {
            AppendTrace();
        }

        if (sampled && _viewModel.State.Rung == DiagnosticsRung.Full)
        {
            RenderGraph();
        }
    }

    /// <summary>Everything the view-model needs from the controller and the power monitor, as plain values.</summary>
    private SessionTelemetry ReadTelemetry()
    {
        if (_controller is not { } controller)
        {
            return SessionTelemetry.None with { Power = _powerMonitor?.Current };
        }

        return new SessionTelemetry(
            HasSession: true,
            Statistics: controller.LastStatistics ?? new SessionStatistics(0, 0, 0, 0, 0),
            RecommendedQuality: controller.RecommendedQuality,
            QualityReason: controller.QualityReason,
            MillisecondsSinceConnect: controller.MillisecondsSinceConnect,
            MillisecondsSinceLastFrame: controller.MillisecondsSinceLastFrame,
            Power: _powerMonitor?.Current);
    }

    /// <summary>
    /// Plot the four series. Each has its own full scale, so the graph shows shape over time, not relative heights.
    /// </summary>
    private void RenderGraph()
    {
        MetricHistory fps = _viewModel.FpsHistory;
        MetricHistory rtt = _viewModel.RttHistory;
        MetricHistory loss = _viewModel.LossHistory;
        MetricHistory bitrate = _viewModel.BitrateHistory;

        if (fps.Count < 2)
        {
            return;
        }

        // Frame rate is scaled against the requested rate with headroom. The other scales are the view-model's.
        SessionDiagnosticsState d = _viewModel.State.Diagnostics;

        PlotSpark(FpsLine, FpsSpark, fps, _viewModel.FramesPlot, d.FramesSeverity);
        PlotSpark(RttLine, RttSpark, rtt, SessionViewModel.LatencyPlot, d.LatencySeverity);
        PlotSpark(LossLine, LossSpark, loss, SessionViewModel.LossPlot, d.LossSeverity);

        // Bitrate never carries a severity: there is no bitrate that is wrong by itself.
        PlotSpark(BitrateLine, BitrateSpark, bitrate, _viewModel.BitratePlot, MetricSeverity.Normal);

        // Value and peak beside each line: a sparkline shows shape, not magnitude.
        FpsValueText.Text = $"{fps.Latest:F0}";
        FpsPeakText.Text = $"{fps.Max():F0}";
        RttValueText.Text = $"{rtt.Latest:F1} ms";
        RttPeakText.Text = $"{rtt.Max():F1}";
        LossValueText.Text = $"{loss.Latest:F1}%";
        LossPeakText.Text = $"{loss.Max():F1}%";
        BitrateValueText.Text = $"{bitrate.Latest:F1}";
        BitratePeakText.Text = $"{bitrate.Max():F1}";
    }

    /// <summary>Draw one series into its own canvas, scaled independently: the metrics share no unit.</summary>
    private static void PlotSpark(
        Polyline line, Canvas host, MetricHistory history, MetricPlot plot, MetricSeverity severity)
    {
        // The stroke's colour is the reading's severity, not the metric's identity.
        if (SeverityBrush(severity) is { } stroke)
        {
            line.Stroke = stroke;
        }

        double fullScale = plot.FullScale;

        // ActualWidth is 0 until the first layout pass and these canvases are star-sized, so skip until then.
        double width = host.ActualWidth;
        double height = host.ActualHeight > 0 ? host.ActualHeight : host.Height;
        if (width <= 0 || double.IsNaN(height) || height <= 0)
        {
            return;
        }

        var points = new PointCollection();
        double step = width / (history.Capacity - 1);

        // Right-aligned: the newest sample is at the right edge and the plot fills in leftwards.
        int offset = history.Capacity - history.Count;

        for (int i = 0; i < history.Count; i++)
        {
            double x = (offset + i) * step;
            double y = height - (history.NormalisedAt(i, fullScale) * height);
            points.Add(new Windows.Foundation.Point(x, y));
        }

        line.Points = points;
    }

    // ---- teardown ----

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        VideoPanel.SizeChanged -= OnVideoPanelSizeChanged;
        VideoPanel.CompositionScaleChanged -= OnVideoPanelScaleChanged;

        _statsTimer?.Stop();
        _statsTimer = null;
        _videoCoverTimer?.Stop();
        _videoCoverTimer = null;

        _connectionsSubscription?.Dispose();
        if (_keyRoot is not null)
        {
            _keyRoot.PreviewKeyDown -= OnPageKeyDown;
            _keyRoot.PreviewKeyUp -= OnPageKeyUp;
            _keyRoot = null;
        }
        if (App.MainWindow is { } window)
        {
            window.Activated -= OnWindowActivated;

            // AppWindow is already null when the page unloads because the window is closing.
            if (window.AppWindow is { } appWindow)
            {
                appWindow.Changed -= OnAppWindowChanged;
            }
        }

        App.Input.FrameReceived -= OnPadFrame;
        ReleaseSessionScope();

        _inputSource?.Dispose();
        _inputSource = null;

        LeaveImmersiveMode();

        // Not awaited here: blocking the UI thread on it freezes the window and risks a deadlock, since session
        // disposal awaits the control keep-alive task and joins the decode worker. The task is kept so a closing
        // window can wait on it (see Teardown).
        Teardown = TeardownAsync();
    }

    private Task TeardownAsync() => TeardownAttemptAsync();

    /// <summary>
    /// Release everything one connect attempt made: the stats timer, the cancellation source, the trace, the
    /// controller and the video pipeline. Used on the way out and before a restart (Try again, or the SDR
    /// fallback), which builds all of them again.
    /// </summary>
    private async Task TeardownAttemptAsync()
    {
        if (_statsTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= StatsTick;
            _statsTimer = null;
        }

        // Cancelled and dropped, not disposed: the attempt's flow may still be registering on its token.
        _connectCts?.Cancel();
        _connectCts = null;

        StopTrace();

        await TeardownControllerAsync();

        D3D12VideoDecodePipeline? pipeline = _pipeline;
        _pipeline = null;

        // Detach first: a stats tick that lands mid-teardown must see "not ready" rather than a disposing device.
        _pipelineStats.Attach(null);

        if (pipeline is not null)
        {
            pipeline.DeviceLost -= OnDeviceLost;
            pipeline.TenBitUnrenderable -= OnTenBitUnrenderable;
            try { await pipeline.DisposeAsync(); } catch (Exception) { /* teardown races */ }
        }
    }

    private async Task TeardownControllerAsync()
    {
        _statusSubscription?.Dispose();
        _statusSubscription = null;

        SessionController? controller = _controller;
        _controller = null;
        if (controller is not null)
        {
            try { await controller.DisposeAsync(); } catch (Exception) { /* teardown races */ }
        }

        // The monitor owns a polling timer.
        _powerMonitor?.Dispose();
        _powerMonitor = null;
    }
}

/// <summary>
/// WinUI 3 SwapChainPanel native interop: associates a DXGI swap chain (created by the native D3D12 renderer)
/// with the XAML panel. Declared here because CsWinRT does not project this COM interface from
/// microsoft.ui.xaml.media.dxinterop.h.
/// </summary>
[ComImport]
[Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISwapChainPanelNative
{
    [PreserveSig]
    int SetSwapChain(IntPtr swapChain);
}
