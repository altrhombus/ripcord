using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.Collections.Generic;
using System.Linq;
using Ripcord.Core.Consoles;
using Ripcord.Core.Input;
using Ripcord.Core.Settings;
using Ripcord.Input;
using Ripcord.Presentation;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Setup;
using Ripcord.Core.Launch;
using Ripcord_App.Controls;
using Ripcord_App.Input;
using Ripcord_App.Pages;
using Ripcord_App.Services;
using Ripcord.Core.Reactive;

namespace Ripcord_App;

/// <summary>
/// The application shell: navigation chrome, the stream layer above it, and gamepad-driven focus movement.
/// Pages reach window-level operations through <see cref="IShellNavigator"/>, not by casting to this class.
/// </summary>
public sealed partial class MainWindow : Window, IShellNavigator
{
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly ISettingsStore _settingsStore = App.Services.Settings;

    /// <summary>The app's one reader of the controller, shared by the menus and the session page.</summary>
    private readonly InputRouter _input = App.Input;

    /// <summary>
    /// The chrome's claim on the pad, pushed for the life of the window. A stream pushes a Session scope over
    /// it; a dialog pushes a Modal scope over that. Its activation edge re-seeds focus.
    /// </summary>
    private readonly ShellInputScope _chromeScope;

    /// <summary>Turns intents into focus movement, activation, scrolling and context menus.</summary>
    private readonly FocusPilot _focus;

    /// <summary>Re-seeds focus whenever it goes missing.</summary>
    private readonly FocusWatchdog _focusWatchdog;

    /// <summary>Controller text entry. One instance for the window, so two are never up.</summary>
    private readonly SoftKeyboardOverlay _softKeyboard = new();

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // The TitleBar must not be a focus target: directional focus would pick it over the buttons inside its
        // RightHeader, and it draws no focus visual. Its children stay focusable.
        AppTitleBar.IsTabStop = false;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ApplyAppIcon();

        // The backdrop is declared in markup, which cannot ask whether the user permits transparency.
        RestoreBackdrop();
        AppEffects.Changed += OnEffectsChanged;

        PaintCaptionButtons();
        if (Content is FrameworkElement themedRoot)
        {
            themedRoot.ActualThemeChanged += (_, _) => PaintCaptionButtons();

            // The minimum is in physical pixels, so it needs the scale, which exists once the content is loaded.
            themedRoot.Loaded += (_, _) =>
            {
                ApplyMinimumSize();
                if (themedRoot.XamlRoot is { } xamlRoot)
                {
                    xamlRoot.Changed += (_, _) => ApplyMinimumSize();
                }
            };
        }

        _settingsStore.Changed += s =>
            Post(() =>
            {
                _input.UseDeadzone(s.UiStickDeadzone);
                UseNavigationSounds(_input.Mode);
            });

        _focus = new FocusPilot(
            contentRoot: () => Content as FrameworkElement,
            seedFocus: FocusFirstContentElement,
            openTextEntry: OpenSoftKeyboard);

        _chromeScope = new ShellInputScope(
            InputScopeKind.Chrome,
            onActivated: () => Post(
                DispatcherQueuePriority.Low, FocusFirstContentElement),
            focusRoot: () => Content?.XamlRoot);

        // Keeps something focused when the other seeds (activation, navigation, the first pad press) miss.
        // needsSeed is the shell's question, not the pilot's, so the modal guard applies. See ModalOwnsFocus.
        _focusWatchdog = new FocusWatchdog(
            _dispatcherQueue,
            needsSeed: ShellShouldSeedFocus,
            seed: FocusFirstContentElement);

        // Seed focus on every navigation: the old page's focused element went away with it.
        ChromeFrame.Navigated += (_, _) =>
        {
            _arrivalSeedPending = true;
            Post(DispatcherQueuePriority.Low, FocusFirstContentElement);
        };

        NavigateToFirstPage();

        // Both, because a bar going away collapses without reliably reporting a size change.
        HintBar.SizeChanged += (_, _) => PushBottomInset();
        HintBar.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => PushBottomInset());

        // Deferred to Loaded: creating a GameInput-backed WinRT component before the window content is realized
        // can crash natively.
        ChromeFrame.Loaded += (_, _) =>
        {
            _input.IntentReceived += OnNavIntent;
            _input.Start();

            // Pushing the chrome scope seeds initial focus, via its activation edge. With nothing focused,
            // directional pad input does nothing.
            _input.Scopes.Push(_chromeScope);
            _focusWatchdog.Start();

            // The bar draws whatever the top scope declares, and redraws when the top scope or the input device
            // changes.
            HintBar.SetPadFamily(_input.PadFamily);
            HintBar.SetPadAttached(_input.PadAttached);
            HintBar.SetMode(_input.Mode);
            HintBar.Show(_input.Scopes.Top?.Prompts);

            _input.Scopes.TopChanged += scope =>
                Post(() => HintBar.Show(scope?.Prompts));

            _input.ModeChanged += mode =>
                Post(() =>
                {
                    HintBar.SetMode(mode);
                    UseNavigationSounds(mode);
                });
            UseNavigationSounds(_input.Mode);

            // A's verb follows focus: "Play" on a card, "Toggle" on a switch, "Type" in a field.
            FocusManager.GotFocus += (_, e) => HintBar.SetAcceptVerb(AcceptVerbFor(e.NewFocusedElement));

            // Connection events arrive on a polling thread, hence the marshal.
            _input.PadFamilyChanged += family =>
                Post(() => HintBar.SetPadFamily(family));

            _input.PadAttachedChanged += attached =>
                Post(() => HintBar.SetPadAttached(attached));
        };

        // Pointer and keyboard activity, for the mode tracker. Handled events count too. Pointer movement is
        // not reported: a window appearing under a stationary cursor generates it.
        if (Content is UIElement contentRoot)
        {
            contentRoot.AddHandler(
                UIElement.PointerPressedEvent,
                new PointerEventHandler((_, e) =>
                {
                    if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
                    {
                        _input.ReportTouchActivity();
                    }
                    else
                    {
                        _input.ReportPointerActivity();
                    }
                }),
                handledEventsToo: true);

            contentRoot.AddHandler(
                UIElement.KeyDownEvent,
                new KeyEventHandler((_, _) => _input.ReportKeyboardActivity()),
                handledEventsToo: true);
        }

        AddAccelerators();

        // WinUI does not restore focus when the window is reactivated. Re-seed at low priority, so the visual
        // tree has settled first.
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
            {
                Post(
                    DispatcherQueuePriority.Low,
                    () => SeedFocusIfNothingHasIt());
            }
        };

        // Closing mid-stream has to end the session before the process goes. The session page's teardown is not
        // awaited on the UI thread, so at shutdown it would be dropped, and with it the control-channel close
        // and, on the account route, the HTTPS call that leaves the cloud session.
        AppWindow.Closing += OnAppWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;

        Closed += (_, _) =>
        {
            AppWindow.Changed -= OnAppWindowChanged;

            // First, so no queued focus check runs against the closed window: reading Window.Content from a
            // released native window is an access violation, which no catch can stop.
            _focusWatchdog.Dispose();
            _closed = true;
            _focusTrace?.Dispose();

            AppEffects.Changed -= OnEffectsChanged;
            _input.IntentReceived -= OnNavIntent;
            _input.Dispose();
        };
    }

    // ---- stream layer ----

    /// <summary>True while the stream layer is showing.</summary>
    public bool IsStreaming => StreamFrame.Visibility == Visibility.Visible;

    /// <summary>
    /// Tells the session page how much of the bottom of the window the button prompts cover, 0 while they are
    /// hidden. The prompts sit over the stream layer, and the page lifts its bottom band clear of them.
    /// </summary>
    private void PushBottomInset()
    {
        double inset = HintBar.Visibility == Visibility.Visible ? HintBar.ActualHeight : 0;

        if (StreamFrame.Content is SessionPage page)
        {
            page.SetBottomInset(inset);
        }

        // The prompts cover the chrome pages the same way.
        ChromeFrame.Margin = new Thickness(0, 0, 0, inset);
    }

    /// <summary>True while the window is in the fullscreen presenter.</summary>
    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    /// <summary>
    /// Shows the stream layer for <paramref name="console"/>. The stream is a separate layer above the chrome,
    /// not a Frame navigation.
    /// </summary>
    public void ShowStream(PairedConsole console)
    {
        StreamFrame.Navigate(typeof(SessionPage), console);
        StreamFrame.Visibility = Visibility.Visible;
        PushBottomInset();

        // No backdrop while opaque video covers the window: Mica would cost power for nothing visible.
        SystemBackdrop = null;

        // Dark under the stream layer. A window that grows, as it does going full screen, shows its own
        // background until the next frame is drawn, and in Light that is a white flash around the picture.
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = ElementTheme.Dark;
        }

        // Hide the chrome underneath so nothing renders behind the video.
        ChromeFrame.Visibility = Visibility.Collapsed;
        ApplyStreamChrome();
    }

    /// <summary>Set once the close has been allowed through, so the second <c>Close()</c> passes.</summary>
    private bool _closeAllowed;

    /// <summary>Set in <c>Closed</c>. Work posted before the close finds it set when it runs.</summary>
    private bool _closed;

    /// <summary>Traces the whole window's focus moves when <c>RIPCORD_TRACE_FOCUS</c> asks for them.</summary>
    private readonly FocusTrace? _focusTrace = FocusTrace.StartIfEnabled("shell");

    /// <summary>
    /// Queues work for the UI thread, dropped if the window has closed by the time it runs. Every callback this
    /// window queues goes through here: the dispatcher drains its queue during shutdown, after the window has
    /// closed, and an exception out of a dispatcher callback is a fail-fast. The check is made when the work
    /// runs, not when it is queued.
    /// </summary>
    private bool Post(DispatcherQueueHandler work) => Post(DispatcherQueuePriority.Normal, work);

    private bool Post(DispatcherQueuePriority priority, DispatcherQueueHandler work)
        => _dispatcherQueue.TryEnqueue(priority, () =>
        {
            if (!_closed)
            {
                work();
            }
        });

    /// <summary>
    /// In full screen, keeps the content flush with the top of the display (<see cref="ContentBridge"/>). Posted
    /// at low priority because the presenter change places the content host after this event. Repeated on every
    /// size change while full screen.
    /// </summary>
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Leaving full screen hands the window a fresh overlapped presenter, which knows nothing of the minimum.
        if (args.DidPresenterChange)
        {
            ApplyMinimumSize();

            // Back from full screen, where the caption strip was cleared: the title bar sets its own again.
            if (!IsFullScreen)
            {
                Post(DispatcherQueuePriority.Low, () => SetTitleBar(AppTitleBar));
            }
        }

        if ((args.DidPresenterChange || args.DidSizeChange) && IsFullScreen)
        {
            Post(DispatcherQueuePriority.Low, () =>
            {
                if (IsFullScreen)
                {
                    ContentBridge.PinToClientArea(WinRT.Interop.WindowNative.GetWindowHandle(this));
                    ClearCaptionRegion();
                }
            });
        }
    }

    /// <summary>
    /// Sets the window's icon, which is also the taskbar's for the zip build: the tile normally, and the
    /// one-colour mark under a contrast theme, white on dark themes and black on the light one. The packaged
    /// build's tiles switch through their contrast-qualified assets.
    /// </summary>
    private void ApplyAppIcon()
    {
        string icon = "Assets/AppIcon.ico";

        if (AppEffects.HighContrast)
        {
            Windows.UI.Color window = new Windows.UI.ViewManagement.UISettings()
                .UIElementColor(Windows.UI.ViewManagement.UIElementType.Window);
            double luminance = (0.299 * window.R) + (0.587 * window.G) + (0.114 * window.B);
            icon = luminance < 128 ? "Assets/AppIcon.contrast-black.ico" : "Assets/AppIcon.contrast-white.ico";
        }

        AppWindow.SetIcon(icon);
    }

    /// <summary>
    /// What the accept button does on <paramref name="focused"/>, for the hint bar, or null for the scope's own
    /// "Select".
    /// </summary>
    private static string? AcceptVerbFor(object? focused) => focused switch
    {
        GridViewItem { Content: ConsoleCardViewModel card } => card.State.PrimaryActionLabel,
        ToggleSwitch or CheckBox => ButtonLabels.VerbToggle,
        Microsoft.UI.Xaml.Controls.Primitives.ToggleButton and not RadioButton => ButtonLabels.VerbToggle,
        TextBox or PasswordBox or RichEditBox => ButtonLabels.VerbType,
        ComboBox => ButtonLabels.VerbOpen,
        _ => null,
    };

    /// <summary>
    /// Windows' own navigation sounds, on while a pad is in use and the setting allows them, off otherwise.
    /// ElementSoundPlayer plays only for its own controls' gestures, so FocusPilot plays the pad's moves and
    /// presses through it.
    /// </summary>
    private void UseNavigationSounds(InputMode mode)
        => ElementSoundPlayer.State = mode == InputMode.Controller && _settingsStore.Current.NavigationSounds
            ? ElementSoundPlayerState.On
            : ElementSoundPlayerState.Off;

    /// <summary>
    /// The smallest the window may be made, in effective pixels. Below it the console card's play mark is cut
    /// off. 640 is also where the console grid drops to one column (<c>CardMetrics.SingleColumnWidth</c>).
    /// </summary>
    private const double MinimumWidth = 640;

    /// <inheritdoc cref="MinimumWidth"/>
    private const double MinimumHeight = 480;

    /// <summary>
    /// Holds the window to <see cref="MinimumWidth"/> × <see cref="MinimumHeight"/>. The presenter takes physical
    /// pixels, so this runs again whenever the scale changes or the presenter is replaced.
    /// </summary>
    private void ApplyMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter
            || (Content as FrameworkElement)?.XamlRoot is not { } root)
        {
            return;
        }

        double scale = root.RasterizationScale;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(MinimumWidth * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(MinimumHeight * scale);
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Nothing streaming, or we are already on the way out: let it close.
        if (_closeAllowed || StreamFrame.Content is not SessionPage page)
        {
            return;
        }

        args.Cancel = true;
        _ = CloseWhenSessionHasEndedAsync(page);
    }

    /// <summary>
    /// Ends the session, then closes for real. Waits at most four seconds for the teardown, whose own cloud call
    /// has a three-second timeout, then closes anyway.
    /// </summary>
    private async Task CloseWhenSessionHasEndedAsync(SessionPage page)
    {
        try
        {
            // Unloads the page, which starts the teardown and sets its task.
            CloseStream();

            if (page.Teardown is { } teardown)
            {
                await Task.WhenAny(teardown, Task.Delay(TimeSpan.FromSeconds(4)));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Ripcord] session teardown on close failed: {ex}");
        }
        finally
        {
            _closeAllowed = true;
            Close();
        }
    }

    /// <summary>
    /// Tears the stream layer down and restores normal navigation. <paramref name="closedConsoleId"/> and
    /// <paramref name="restRequested"/> carry the just-ended session's console and whether it was asked to rest,
    /// so the consoles list can re-probe on return and show a rest-requested console settling.
    /// </summary>
    public void CloseStream(string? closedConsoleId = null, bool restRequested = false)
    {
        SetFullScreen(false);
        RestoreBackdrop();
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = ElementTheme.Default;
        }

        StreamFrame.Visibility = Visibility.Collapsed;

        // Clearing the content unloads SessionPage, which triggers its async teardown. The stacks are cleared
        // so repeated sessions do not accumulate history.
        StreamFrame.Content = null;
        StreamFrame.BackStack.Clear();
        StreamFrame.ForwardStack.Clear();

        ChromeFrame.Visibility = Visibility.Visible;
        TitleBarRow.Height = new GridLength(48);
        AppTitleBar.Visibility = Visibility.Visible;
        TitleBarCommands.Visibility = Visibility.Visible;
        AppTitleBar.IsBackButtonVisible = ChromeFrame.CanGoBack;

        // Returning to the consoles list does not re-fire its Loaded, so tell it to re-probe.
        if (ChromeFrame.Content is ConsolesPage consolesPage)
        {
            consolesPage.OnReturnedFromStream(closedConsoleId, restRequested);
        }
    }

    /// <summary>
    /// Puts the backdrop back, honouring the transparency setting. Re-read each time, because the setting can
    /// change while a stream is running.
    /// </summary>
    private void RestoreBackdrop()
        => SystemBackdrop = AppEffects.TransparencyEnabled ? new MicaBackdrop() : null;

    /// <summary>
    /// Colours the minimise, maximise and close buttons for the theme the window is in, on every theme or
    /// contrast change: left to the platform they keep a light background in a dark window after High Contrast
    /// is turned off. In High Contrast every colour is cleared, handing the buttons back to the system. The
    /// values are Windows 11's own caption-button fills.
    /// </summary>
    private void PaintCaptionButtons()
    {
        AppWindowTitleBar bar = AppWindow.TitleBar;

        if (AppEffects.HighContrast)
        {
            bar.ButtonBackgroundColor = null;
            bar.ButtonInactiveBackgroundColor = null;
            bar.ButtonForegroundColor = null;
            bar.ButtonInactiveForegroundColor = null;
            bar.ButtonHoverBackgroundColor = null;
            bar.ButtonHoverForegroundColor = null;
            bar.ButtonPressedBackgroundColor = null;
            bar.ButtonPressedForegroundColor = null;
            return;
        }

        bool dark = (Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
        Windows.UI.Color glyph = dark ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0xE4, 0x00, 0x00, 0x00);
        Windows.UI.Color inactive = dark ? Windows.UI.Color.FromArgb(0x5D, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x5C, 0x00, 0x00, 0x00);

        bar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = glyph;
        bar.ButtonInactiveForegroundColor = inactive;
        bar.ButtonHoverBackgroundColor = dark ? Windows.UI.Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x09, 0x00, 0x00, 0x00);
        bar.ButtonHoverForegroundColor = glyph;
        bar.ButtonPressedBackgroundColor = dark ? Windows.UI.Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x06, 0x00, 0x00, 0x00);
        bar.ButtonPressedForegroundColor = glyph;
    }

    /// <summary>
    /// Transparency or high contrast changed while running: repaint the caption buttons, pick the icon again and,
    /// outside a stream, re-decide the backdrop.
    /// </summary>
    private void OnEffectsChanged()
    {
        PaintCaptionButtons();
        ApplyAppIcon();

        // Not while streaming: the backdrop is off for the duration.
        if (!IsStreaming)
        {
            RestoreBackdrop();
        }
    }

    /// <summary>Enters or leaves fullscreen.</summary>
    public void SetFullScreen(bool fullScreen)
    {
        if (fullScreen == IsFullScreen)
        {
            return;
        }

        AppWindow.SetPresenter(fullScreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);

        if (IsStreaming)
        {
            ApplyStreamChrome();
        }
    }

    /// <summary>
    /// Chrome for the stream layer. Fullscreen covers the title bar row; windowed keeps the title bar so the
    /// window can still be moved, resized and closed.
    /// </summary>
    private void ApplyStreamChrome()
    {
        bool fullScreen = IsFullScreen;

        TitleBarRow.Height = fullScreen ? new GridLength(0) : new GridLength(48);
        AppTitleBar.Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;

        // The title bar's commands go: they navigate the chrome frame, which is collapsed behind the video.
        TitleBarCommands.Visibility = Visibility.Collapsed;
        AppTitleBar.IsBackButtonVisible = false;

        Grid.SetRow(StreamFrame, fullScreen ? 0 : 1);
        Grid.SetRowSpan(StreamFrame, fullScreen ? 2 : 1);
    }

    /// <summary>
    /// Clears the caption strip the window keeps across its top in full screen, where a press would move the
    /// window instead of reaching the stream's diagnostics panel. The title bar sets its own again when it is
    /// back.
    /// </summary>
    private void ClearCaptionRegion()
    {
        try
        {
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, []);
        }
        catch (Exception)
        {
            // The cost is a drag that moves the window; nothing to recover.
        }
    }

    private void TitleBar_BackRequested(TitleBar sender, object args) => GoBack();

    /// <summary>
    /// Moves focus for a plain arrow key through <see cref="FocusPilot"/>, the pad's path, instead of WinUI's
    /// own arrow-key navigation, so the two behave the same. A key only arrives here unhandled, so text boxes,
    /// sliders and the GridView's own item navigation keep their arrows; a dialog's keys never reach the
    /// window's root.
    /// </summary>
    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        NavDirection direction = e.Key switch
        {
            Windows.System.VirtualKey.Up => NavDirection.Up,
            Windows.System.VirtualKey.Down => NavDirection.Down,
            Windows.System.VirtualKey.Left => NavDirection.Left,
            Windows.System.VirtualKey.Right => NavDirection.Right,
            _ => NavDirection.None,
        };

        if (direction == NavDirection.None || _closed || ModalOwnsFocus || ModifierHeld())
        {
            return;
        }

        _focus.MoveFocus(direction);
        e.Handled = true;
    }

    /// <summary>Alt, Ctrl or Shift is down, so the arrow belongs to a shortcut such as Alt+Left.</summary>
    private static bool ModifierHeld()
        => IsDown(Windows.System.VirtualKey.Menu)
            || IsDown(Windows.System.VirtualKey.Control)
            || IsDown(Windows.System.VirtualKey.Shift);

    private static bool IsDown(Windows.System.VirtualKey key)
        => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>
    /// Window-level keyboard shortcuts. In code because <c>VirtualKey</c> has no name for the comma, so
    /// <c>Ctrl+,</c> can only be written as its numeric code. The app sets no <c>TabIndex</c>: tab order follows
    /// declaration order.
    /// </summary>
    private void AddAccelerators()
    {
        if (Content is not UIElement root)
        {
            return;
        }

        // Hidden, or WinUI shows the root's first accelerator as a tooltip anywhere in the window.
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        root.KeyDown += OnRootKeyDown;

        // Alt+Left/Right: back and forward.
        Add(Windows.System.VirtualKey.Left, Windows.System.VirtualKeyModifiers.Menu, GoBack);
        Add(Windows.System.VirtualKey.Right, Windows.System.VirtualKeyModifiers.Menu, () =>
        {
            if (ChromeFrame.CanGoForward)
            {
                ChromeFrame.GoForward();
            }
        });

        // Ctrl+, for settings, Ctrl+N to add a console.
        Add((Windows.System.VirtualKey)188, Windows.System.VirtualKeyModifiers.Control, () => NavigateToUtility(typeof(SettingsPage)));
        Add(Windows.System.VirtualKey.N, Windows.System.VirtualKeyModifiers.Control, () =>
        {
            if (!Shell().IsStreaming)
            {
                ChromeFrame.Navigate(typeof(AddConsolePage));
            }
        });

        // Escape goes back, outside a stream only. This accelerator sees Escape before the session page's own
        // does, so while streaming it must decline, not swallow.
        AddIf(Windows.System.VirtualKey.Escape, Windows.System.VirtualKeyModifiers.None, () =>
        {
            if (Shell().IsStreaming)
            {
                return false; // the session's Escape, not ours
            }

            GoBack();
            return true;
        });

        // F6 cycles between the window's two focus regions: the title-bar commands and the page.
        Add(Windows.System.VirtualKey.F6, Windows.System.VirtualKeyModifiers.None, CycleRegion);

        // AddIf is for an accelerator that may decline: marking the event handled stops it reaching anything
        // else, so the handler reports whether it acted.
        void Add(Windows.System.VirtualKey key, Windows.System.VirtualKeyModifiers modifiers, Action invoke)
            => AddIf(key, modifiers, () =>
            {
                invoke();
                return true;
            });

        void AddIf(Windows.System.VirtualKey key, Windows.System.VirtualKeyModifiers modifiers, Func<bool> invoke)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };

            accelerator.Invoked += (_, args) => args.Handled = invoke();

            root.KeyboardAccelerators.Add(accelerator);
        }
    }

    private IShellNavigator Shell() => this;

    /// <summary>
    /// Moves focus between the title bar's commands and the page content, from where focus is now, not from
    /// where it was last put.
    /// </summary>
    private void CycleRegion()
    {
        if (Content?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        bool inTitleBar = FocusManager.GetFocusedElement(xamlRoot) is DependencyObject focused
                          && IsDescendantOf(focused, AppTitleBar);

        if (inTitleBar)
        {
            FocusFirstContentElement();
            return;
        }

        SettingsButton.Focus(FocusState.Keyboard);
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        for (DependencyObject? current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Navigates to the consoles, or to the first-run setup when this install has not finished one
    /// (SetupFlow.ScopeFor). Never the setup when the app was started to play a console.
    /// </summary>
    private void NavigateToFirstPage()
    {
        SetupScope? setup = null;
        if (App.Launch.Action == LaunchAction.Shell)
        {
            int paired;
            try
            {
                paired = App.Services.Consoles.Load().Count;
            }
            catch (Exception)
            {
                paired = 0;   // the consoles page says why the store can't be read
            }

            setup = SetupFlow.ScopeFor(App.Services.Settings.Current, paired);
        }

        if (setup is { } scope)
        {
            ChromeFrame.Navigate(typeof(SetupPage), scope);
        }
        else
        {
            ChromeFrame.Navigate(typeof(ConsolesPage));
        }
    }

    /// <summary>
    /// The single back route: the title-bar chevron, Alt+Left, Escape and the pad's East button outside a stream
    /// all come through here.
    /// </summary>
    private void GoBack()
    {
        // Close what is on top first, such as an open context menu.
        if (_focus.TryDismissPopup())
        {
            return;
        }

        // Then a page's own steps.
        if (ChromeFrame.Content is IStepBack steps && steps.TryStepBack())
        {
            return;
        }

        if (ChromeFrame.CanGoBack)
        {
            ElementSoundPlayer.Play(ElementSoundKind.GoBack);
            ChromeFrame.GoBack();
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => NavigateToUtility(typeof(SettingsPage));

    private void OnAboutClick(object sender, RoutedEventArgs e) => NavigateToUtility(typeof(AboutPage));

    /// <summary><see cref="IShellNavigator.ShowSettings"/>. The same route the gear button takes.</summary>
    public void ShowSettings(SettingsDestination destination = SettingsDestination.Top)
        => NavigateToUtility(typeof(SettingsPage), destination);

    /// <summary>
    /// Opens one of the two utilities by navigation, so Back returns to what was there. Re-entry without a
    /// parameter is ignored, so pressing the same command twice does not stack duplicates.
    /// </summary>
    private void NavigateToUtility(Type pageType, object? parameter = null)
    {
        // A carried parameter re-navigates even when the page is already showing.
        if (ChromeFrame.Content?.GetType() != pageType || parameter is not null)
        {
            ChromeFrame.Navigate(pageType, parameter);
        }
    }

    /// <summary>
    /// Acts on one navigation intent. Reached only while a non-Session scope owns the pad; the router does that
    /// arbitration.
    /// </summary>
    private void OnNavIntent(NavIntent intent)
    {
        Post(() =>
        {
            // An exception here must not take the process down.
            try
            {
                // Reported here, not from the router's frame handler, so the tracker stays on one thread.
                _input.ReportControllerActivity();

                // Nothing focused: this press first seeds focus. A direction then still runs. An activation
                // does not, because it would act on whatever the seed landed on.
                if (SeedFocusIfNothingHasIt() && (intent.Accept || intent.Context || intent.Back))
                {
                    return;
                }

                if (intent.Direction != NavDirection.None)
                {
                    _focus.MoveFocus(intent.Direction);
                }

                if (intent.Scroll != 0)
                {
                    _focus.Scroll(intent.Scroll);
                }

                if (intent.Accept)
                {
                    _focus.ActivateFocusedElement();
                }

                if (intent.Context)
                {
                    _focus.OpenContextMenu();
                }

                if (intent.Back)
                {
                    // A popup or dialog closes first, the disconnect prompt over a live stream included. On the
                    // stream layer (a connect, or one that failed) Back leaves it. Otherwise the chrome goes back.
                    if (_focus.TryDismissPopup())
                    {
                        // Closed what was on top.
                    }
                    else if (IsStreaming && StreamFrame.Content is SessionPage page)
                    {
                        page.Leave();
                    }
                    else
                    {
                        GoBack();
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Gamepad UI navigation error: {ex}");
            }
        });
    }

    /// <summary>
    /// Puts the soft keyboard up for a text field, and reports whether it opened. Only in Controller mode.
    /// </summary>
    private bool OpenSoftKeyboard(Control target)
    {
        if (_input.Mode != InputMode.Controller)
        {
            return false;
        }

        return _softKeyboard.TryOpen(target);
    }

    /// <summary>
    /// True while a modal owns focus, when the shell must not seed focus. The sign-in dialog hosts a WebView2, a
    /// native child HWND: with Win32 focus inside it <c>FocusManager.GetFocusedElement</c> returns null, which
    /// <see cref="FocusPilot.NeedsFocusSeed"/> reads as nothing focused. For any modal,
    /// <see cref="FocusFirstContentElement"/> would focus the page behind it.
    /// </summary>
    private bool ModalOwnsFocus => _input.Scopes.Top?.Kind == InputScopeKind.Modal;

    /// <summary>
    /// Whether the shell should put focus into the page. Every seeding path asks this, the focus watchdog
    /// included: <see cref="FocusPilot.NeedsFocusSeed"/> alone has no <see cref="ModalOwnsFocus"/> guard.
    /// </summary>
    private bool ShellShouldSeedFocus() => !ModalOwnsFocus && _focus.NeedsFocusSeed();

    /// <summary>
    /// Puts focus somewhere if it is nowhere. Returns true when it had to act, so a caller can treat the press
    /// that prompted it as spent. False while a modal owns focus.
    /// </summary>
    private bool SeedFocusIfNothingHasIt()
    {
        if (!ShellShouldSeedFocus())
        {
            return false;
        }

        FocusFirstContentElement();
        return true;
    }

    /// <summary>Seeds focus inside the page content, not the chrome.</summary>
    private void FocusFirstContentElement()
    {
        // Every seeding path leads here, so the guard is here. Never focus the page behind a modal, and once
        // the window has closed ChromeFrame.Content throws.
        if (_closed || ModalOwnsFocus)
        {
            return;
        }

        // The layer on screen: while the stream layer is up the chrome frame is collapsed, and seeding into it
        // focuses nothing.
        if ((IsStreaming ? StreamFrame.Content : ChromeFrame.Content) is not FrameworkElement content)
        {
            return;
        }

        // FocusState.Keyboard everywhere below, never Programmatic, which draws no focus visual.

        // The page's own answer first. Focus() reports whether it landed: a GridView with no realised items
        // accepts the call and focuses nothing.
        if (content is IInitialFocusTarget target
            && target.InitialFocus is { } preferred
            && preferred.Focus(FocusState.Keyboard))
        {
            RecheckArrival(content);
            return;
        }

        // Descend past containers. FindFirstFocusableElement can return a ScrollViewer, and directional search
        // from a container that encloses every candidate finds nothing, so focus could never leave it.
        DependencyObject scope = content;
        for (int depth = 0; depth < 8; depth++)
        {
            if (FocusManager.FindFirstFocusableElement(scope) is not Control first)
            {
                break;
            }

            if (first is not ScrollViewer scroller)
            {
                first.Focus(FocusState.Keyboard);
                _seedRetries = 0;
                RecheckArrival(content);
                return;
            }

            if (scroller.Content is not DependencyObject inner)
            {
                break;
            }

            scope = inner;
        }

        // Nothing focusable on the page: it may still be populating. Ask again shortly, for up to half a
        // second, before settling for the chrome.
        if (_seedRetries < SeedRetryLimit)
        {
            _seedRetries++;
            _seedRetry ??= CreateSeedRetry();
            _seedRetry.Start();
            return;
        }

        // The title-bar commands are always there, so a pad has somewhere to move from.
        _seedRetries = 0;
        _arrivalSeedPending = false;
        SettingsButton.Focus(FocusState.Keyboard);
    }

    /// <summary>
    /// A page change is under way and focus should end up in the new page. Cleared once it has, after the one
    /// layout pass that can still move it.
    /// </summary>
    private bool _arrivalSeedPending;

    /// <summary>
    /// Whether focus, just after a page change, has ended up outside the new page: on the title bar, where Windows
    /// puts it when the control that held it leaves with the old page. That can happen after the seed.
    /// </summary>
    private bool ArrivalFocusStrayed()
    {
        if (!_arrivalSeedPending || ModalOwnsFocus || _closed || IsStreaming || ChromeFrame.Content is not DependencyObject page
            || Content?.XamlRoot is not { } root)
        {
            return false;
        }

        for (var node = FocusManager.GetFocusedElement(root) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, page))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// After an arrival seed lands, looks once more when the next layout has run, and seeds again if focus has
    /// strayed out of the page.
    /// </summary>
    private void RecheckArrival(FrameworkElement content)
    {
        if (!_arrivalSeedPending)
        {
            return;
        }

        void OnLayout(object? sender, object e)
        {
            content.LayoutUpdated -= OnLayout;
            Post(DispatcherQueuePriority.Low, () =>
            {
                bool strayed = ArrivalFocusStrayed();
                _arrivalSeedPending = false;
                if (strayed)
                {
                    FocusFirstContentElement();
                }
            });
        }

        content.LayoutUpdated += OnLayout;
    }

    private const int SeedRetryLimit = 10;
    private int _seedRetries;
    private DispatcherQueueTimer? _seedRetry;

    private DispatcherQueueTimer CreateSeedRetry()
    {
        DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(50);
        timer.IsRepeating = false;

        // Only if nothing has claimed focus in the meantime, and never behind a modal.
        timer.Tick += (_, _) =>
        {
            if (ShellShouldSeedFocus() || ArrivalFocusStrayed())
            {
                FocusFirstContentElement();
            }
            else
            {
                _seedRetries = 0;
            }
        };

        return timer;
    }

}
