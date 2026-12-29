using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using Ripcord.Presentation;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Settings;
using Ripcord.Core.Consoles;
using Ripcord.Core.Input;
using Ripcord_App.Services;

namespace Ripcord_App.Pages;

/// <summary>
/// The settings page. Changes save immediately; video and GPU changes apply to the next connection. Options,
/// help text and gating live in <see cref="SettingsViewModel"/>. Change handlers are attached in code after
/// the first render, because XAML parsing raises change events during <c>InitializeComponent</c>.
/// </summary>
public sealed partial class SettingsPage : Page, IInitialFocusTarget
{
    private readonly SettingsViewModel _viewModel;

    // True while Render assigns the controls. Clearing a ComboBox's items raises SelectionChanged with -1,
    // which a handler would otherwise clamp to a real option and save.
    private bool _rendering;

    private readonly AccountViewModel _account;

    // One per console on the account that isn't added, kept across re-renders so an Add in progress or its
    // note survives (docs/console-flow.md, "Settings mirrors this").
    private readonly Dictionary<string, SuggestedConsoleViewModel> _adds = new(StringComparer.OrdinalIgnoreCase);

    public SettingsPage()
    {
        _viewModel = App.Services.CreateSettingsViewModel();
        _account = App.Services.CreateAccountViewModel();

        InitializeComponent();

        _viewModel.PropertyChanged += (_, _) => Render(_viewModel.State);
        _account.PropertyChanged += (_, _) => RenderAccount(_account.State);

        // The live pad readout. Released on Unloaded because the router outlives every page.
        Loaded += (_, _) => App.Input.FrameReceived += OnPadFrame;
        Unloaded += (_, _) => App.Input.FrameReceived -= OnPadFrame;
    }

    /// <summary>Shows what the pad is reporting. Frames arrive off the UI thread, so this marshals.</summary>
    private void OnPadFrame(ControllerStateFrame frame)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            PadButtonsText.Text = $"{frame.Buttons}";

            PadSticksText.Text =
                $"L ({frame.LeftStickX:F2}, {frame.LeftStickY:F2})   R ({frame.RightStickX:F2}, {frame.RightStickY:F2})   "
                + $"LT {frame.LeftTrigger:F2}  RT {frame.RightTrigger:F2}";
        });
    }

    /// <summary>Where the caller asked to land. <see cref="SettingsDestination.Top"/> for an ordinary visit.</summary>
    private SettingsDestination _destination;

    /// <summary>
    /// The sign-in button when the caller asked for the account section, otherwise the first setting: the
    /// account card is first in the tree, and focus resting on Sign in would make an optional account read as
    /// the page's first step. Focus must be answered here: the shell seeds focus after Loaded and overwrites
    /// anything focused during load. Returned even when the button is collapsed; the shell then falls through
    /// to tree order.
    /// </summary>
    public Control? InitialFocus
        => _destination == SettingsDestination.Account ? SignInButton : ResolutionCombo;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _destination = e.Parameter as SettingsDestination? ?? SettingsDestination.Top;
    }

    /// <summary>
    /// Scrolls the account card into view when the caller asked for it. Must run after the load, when the
    /// cards have their real heights.
    /// </summary>
    private void GoToDestination()
    {
        if (_destination != SettingsDestination.Account)
        {
            return;
        }

        // Scrolling only. Focus is answered through InitialFocus.
        AccountCard.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
    }

    /// <summary>
    /// async void, so it must not throw. The load is asynchronous because the native capability probes crash
    /// the process on the UI thread; see <see cref="IVideoCapabilitiesProbe"/>.
    /// </summary>
    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.LoadAsync();
        }
        catch (Exception ex)
        {
            // Keep the page reachable; Render below shows whatever the view-model settled on.
            Debug.WriteLine($"[Ripcord] settings load failed: {ex}");
        }

        Render(_viewModel.State);
        RenderAccount(_account.State);
        WireHandlers();

        // After the render, so the cards have their real heights.
        GoToDestination();

        // Not awaited before the first render: restoring a stored session is a network round trip.
        await RestoreAccountAsync();
    }

    private async Task RestoreAccountAsync()
    {
        try
        {
            await _account.RestoreAsync();

            if (_account.State.Step == AccountStep.SignedIn)
            {
                await _account.LoadConsolesAsync();
                await _account.LoadAvatarAsync();
            }
        }
        catch (Exception ex)
        {
            // The view-model reports its own failures through state; this only keeps the page reachable.
            Debug.WriteLine($"[Ripcord] account restore failed: {ex}");
        }
    }

    /// <summary>Attaches the change handlers. Call once, after the first render.</summary>
    private void WireHandlers()
    {
        SignInButton.Click += async (_, _) => await SignInAsync();
        SignOutButton.Click += (_, _) => _account.SignOut();

        ResolutionCombo.SelectionChanged += (_, _) => Edit(() => _viewModel.SetResolution(ResolutionCombo.SelectedIndex));
        UpscaleCombo.SelectionChanged += (_, _) => Edit(() => _viewModel.SetUpscale(UpscaleCombo.SelectedIndex));
        CodecCombo.SelectionChanged += (_, _) => Edit(() => _viewModel.SetCodec(CodecCombo.SelectedIndex));
        // The one handler that awaits: picking "a specific GPU" has to go and enumerate them off-thread.
        GpuCombo.SelectionChanged += async (_, _) =>
        {
            if (_rendering)
            {
                return;
            }

            try
            {
                await _viewModel.SetGpuPreferenceAsync(GpuCombo.SelectedIndex);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Ripcord] GPU preference change failed: {ex}");
            }
        };
        AdapterCombo.SelectionChanged += (_, _) => Edit(() => _viewModel.SetAdapter(AdapterCombo.SelectedIndex));
        ExitGestureCombo.SelectionChanged += (_, _) => Edit(() => _viewModel.SetExitGesture(ExitGestureCombo.SelectedIndex));

        BitrateSlider.ValueChanged += (_, _) => Edit(() => _viewModel.SetBitrateMbps(BitrateSlider.Value));
        DeadzoneSlider.ValueChanged += (_, _) => Edit(() => _viewModel.SetDeadzone(DeadzoneSlider.Value));

        HdrToggle.Toggled += (_, _) => Edit(() => _viewModel.SetRequestHdr(HdrToggle.IsOn));
        KeyboardToggle.Toggled += (_, _) => Edit(() => _viewModel.SetKeyboardEnabled(KeyboardToggle.IsOn));
        FullScreenToggle.Toggled += (_, _) => Edit(() => _viewModel.SetFullScreenOnConnect(FullScreenToggle.IsOn));
        ConfirmOnDisconnectToggle.Toggled += (_, _) => Edit(() => _viewModel.SetConfirmOnDisconnect(ConfirmOnDisconnectToggle.IsOn));
        NavigationSoundsToggle.Toggled += (_, _) => Edit(() => _viewModel.SetNavigationSounds(NavigationSoundsToggle.IsOn));
        RestOnDisconnectToggle.Toggled += (_, _) => Edit(() => _viewModel.SetRestOnDisconnect(RestOnDisconnectToggle.IsOn));
        DiagnosticsPicker.SelectionChanged += (_, _) =>
            Edit(() => _viewModel.SetDiagnosticsRung(DiagnosticsPicker.SelectedIndex));
    }

    /// <summary>Forward a user edit, unless the change came from Render assigning the control itself.</summary>
    private void Edit(Action edit)
    {
        if (!_rendering)
        {
            edit();
        }
    }

    // ---- render ----

    /// <summary>Runs the sign-in flow, which lives in <see cref="AccountSignIn"/>.</summary>
    private async Task SignInAsync()
    {
        AccountSignInResult result = await AccountSignIn.RunAsync(_account, XamlRoot);

        if (result.Failure is { } failure)
        {
            AccountError.Message = failure;
            AccountError.IsOpen = true;
        }
    }

    private IconElement? _accountGlyph;
    private StackPanel? _accountIdentity;
    private PersonPicture? _accountPicture;
    private TextBlock? _accountName;
    private TextBlock? _accountDetail;
    private Uri? _shownAvatar;

    /// <summary>
    /// Signed in, the card leads with the account's picture and name; the picture falls back to initials until
    /// it has loaded, and when there is none. Otherwise the card keeps its glyph and a plain heading.
    /// </summary>
    private void RenderAccountHeader(AccountViewState s)
    {
        _accountGlyph ??= AccountCard.HeaderIcon;

        if (s.Step != AccountStep.SignedIn)
        {
            AccountCard.HeaderIcon = _accountGlyph;
            AccountCard.Header = s.Heading;
            AccountCard.Description = s.Detail;
            return;
        }

        if (_accountIdentity is null)
        {
            _accountPicture = new PersonPicture { Width = 40, Height = 40 };
            _accountName = new TextBlock();
            _accountDetail = new TextBlock
            {
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            };

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(_accountName);
            text.Children.Add(_accountDetail);

            _accountIdentity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            _accountIdentity.Children.Add(_accountPicture);
            _accountIdentity.Children.Add(text);
        }

        // The detail sits beside the picture with the name: the card's own description would start under it.
        _accountPicture!.DisplayName = s.Heading;
        _accountName!.Text = s.Heading;
        _accountDetail!.Text = s.Detail;
        AccountCard.ClearValue(SettingsCard.DescriptionProperty);

        if (s.Avatar != _shownAvatar)
        {
            _shownAvatar = s.Avatar;
            _accountPicture.ProfilePicture = s.Avatar is null
                ? null
                : new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(s.Avatar) { DecodePixelWidth = 80 };
        }

        AccountCard.ClearValue(SettingsCard.HeaderIconProperty);
        AccountCard.Header = _accountIdentity;
    }

    /// <summary>
    /// Projects the account state. Separate from <see cref="Render"/> so a sign-in does not reset every combo
    /// box mid-edit.
    /// </summary>
    private void RenderAccount(AccountViewState s)
    {
        RenderAccountHeader(s);

        // Its header is set here rather than from a uid, so its accessible name has to be too.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AccountCard, s.Heading);

        AccountBusy.IsActive = s.IsBusy;
        SignInButton.Visibility = Vis(s.CanSignIn);
        SignOutButton.Visibility = Vis(s.CanSignOut);

        // With no credential there is nothing to press.
        AccountCard.IsEnabled = s.Step != AccountStep.Unavailable;

        AccountError.Title = s.Error ?? string.Empty;
        AccountError.Message = s.ErrorDetail ?? string.Empty;
        AccountError.IsOpen = s.Error is not null;

        RenderCloudConsoles(s);
    }

    private void RenderCloudConsoles(AccountViewState s)
    {
        CloudConsolesExpander.Visibility = Vis(s.ConsolesLoaded && s.Consoles.Count > 0);
        if (!s.ConsolesLoaded)
        {
            return;
        }

        CloudConsolesExpander.Items.Clear();
        IReadOnlyList<PairedConsole> paired = App.Services.Consoles.Load();
        foreach (CloudConsole console in s.Consoles)
        {
            // Remote play can be off on the console, and remote wake is a separate standby setting.
            string detail = (console.RemotePlayEnabled, console.CanWakeRemotely) switch
            {
                (false, _) => Strings.Settings_ConsoleRemotePlayOff,
                (true, true) => Strings.Settings_ConsoleReady,
                (true, false) => Strings.Settings_ConsoleReadyNoWake,
            };

            CloudConsolesExpander.Items.Add(new SettingsCard
            {
                Header = console.Name,
                Description = detail,
                IsClickEnabled = false,
                Content = AddOrAdded(console, paired),
            });
        }
    }

    /// <summary>
    /// What a console on the account offers here: "Added" when Ripcord has it, Add when it doesn't and its
    /// family is selectable, nothing otherwise. Add is the console list's one-press Add.
    /// </summary>
    private FrameworkElement? AddOrAdded(CloudConsole console, IReadOnlyList<PairedConsole> paired)
    {
        if (paired.Any(p => ConsoleSuggestions.IsAdded(p, console)))
        {
            return new TextBlock
            {
                Text = Strings.Settings_ConsoleAdded,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            };
        }

        if (ConsoleFamily.ForHostType(console.Platform) is not { IsSelectable: true })
        {
            return null;
        }

        if (!_adds.TryGetValue(console.Id, out SuggestedConsoleViewModel? add))
        {
            add = App.Services.CreateSuggestion(console);
            // An Add can finish after this page was left: nothing to draw then.
            add.Added += _ => { if (IsLoaded) { RenderAccount(_account.State); } };
            add.PropertyChanged += (_, _) => { if (IsLoaded) { RenderAccount(_account.State); } };
            _adds[console.Id] = add;
        }

        SuggestedConsoleState state = add.State;
        var button = new Button { Content = state.ActionLabel, IsEnabled = state.CanAdd };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, state.AutomationName);
        button.Click += (_, _) => add.Add();
        if (!state.HasNote)
        {
            return button;
        }

        var panel = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(button);
        panel.Children.Add(new TextBlock
        {
            Text = state.Note,
            MaxWidth = 320,
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        });
        return panel;
    }

    /// <summary>Projects the whole state onto the controls in one pass, so gated controls cannot disagree.</summary>
    private void Render(SettingsViewState s)
    {
        _rendering = true;
        try
        {
            FillCombo(ResolutionCombo, s.ResolutionOptions, s.ResolutionIndex);
            FillCombo(UpscaleCombo, SettingsViewModel.UpscaleLabels, s.UpscaleIndex);
            FillCombo(CodecCombo, s.CodecOptions, s.CodecIndex);
            FillCombo(GpuCombo, SettingsViewModel.GpuLabels, s.GpuPreferenceIndex);
            FillCombo(ExitGestureCombo, SettingsViewModel.ExitGestureLabels, s.ExitGestureIndex);
            FillCombo(AdapterCombo, s.AdapterOptions, s.AdapterIndex);

            BitrateSlider.Value = Math.Clamp(s.BitrateMbps, BitrateSlider.Minimum, BitrateSlider.Maximum);
            BitrateValueText.Text = s.BitrateLabel;

            DeadzoneSlider.Value = Math.Clamp(s.UiStickDeadzone, DeadzoneSlider.Minimum, DeadzoneSlider.Maximum);
            DeadzoneValueText.Text = s.DeadzoneLabel;

            CodecCombo.IsEnabled = s.CodecPickerEnabled;
            CodecCard.Description = s.CodecHelp;
            HdrToggle.IsOn = s.RequestHdr;
            HdrToggle.IsEnabled = s.HdrToggleEnabled;
            HdrHelpText.Text = s.HdrHelp;
            HdrExpander.Description = s.HdrDescription;
            RenderHdrChecklist(s.HdrChecks);

            AdapterCard.Visibility = Vis(s.AdapterPickerVisible);
            AdapterWarning.Message = s.AdapterWarning;
            AdapterWarning.IsOpen = s.AdapterWarningVisible;

            KeyboardToggle.IsOn = s.KeyboardEnabled;
            KeyBindingsCard.Description = s.KeyboardSummary;
            ExitGestureCard.Description = s.ExitGestureDescription;

            FullScreenToggle.IsOn = s.FullScreenOnConnect;
            ConfirmOnDisconnectToggle.IsOn = s.ConfirmOnDisconnect;
            NavigationSoundsToggle.IsOn = s.NavigationSounds;
            RestOnDisconnectToggle.IsOn = s.RestConsoleOnDisconnect;
            FillCombo(DiagnosticsPicker, s.DiagnosticsOptions, s.DiagnosticsIndex);

            RenderCredentialBar(s);
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>Fills a picker, rebuilding its items only when they changed.</summary>
    private static void FillCombo(ComboBox combo, IReadOnlyList<string> options, int selected)
    {
        if (combo.Items.Count != options.Count || !SameItems(combo, options))
        {
            combo.Items.Clear();
            foreach (string option in options)
            {
                combo.Items.Add(option);
            }
        }

        combo.SelectedIndex = selected >= 0 && selected < options.Count ? selected : -1;
    }

    private static bool SameItems(ComboBox combo, IReadOnlyList<string> options)
    {
        for (int i = 0; i < options.Count; i++)
        {
            if (combo.Items[i] as string != options[i])
            {
                return false;
            }
        }

        return true;
    }

    private void RenderCredentialBar(SettingsViewState s)
    {
        // A load failure outranks the credential status.
        if (s.LoadError is { } error)
        {
            CredentialProtectionBar.Severity = InfoBarSeverity.Error;
            CredentialProtectionBar.Title = s.SaveFailed ? Strings.Settings_NotSaved : Strings.Settings_SomeNotLoaded;
            CredentialProtectionBar.Message = error;
            CredentialProtectionBar.IsOpen = true;
            return;
        }

        // The good state is Informational, not Success.
        CredentialProtectionBar.Severity = s.CredentialTone switch
        {
            StatusTone.Caution => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational,
        };

        CredentialProtectionBar.Title = s.CredentialTitle;
        CredentialProtectionBar.Message = s.CredentialMessage;
    }

    private void RenderHdrChecklist(IReadOnlyList<HdrCheck> checks)
    {
        HdrChecklist.Children.Clear();

        foreach (HdrCheck check in checks)
        {
            HdrChecklist.Children.Add(BuildHdrRow(check));
        }
    }

    private static StackPanel BuildHdrRow(HdrCheck check)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        // The glyph carries the state and colour reinforces it, so it stays legible in high contrast.
        row.Children.Add(new FontIcon
        {
            // Caption-sized through the token, so the scale factor reaches it.
            FontSize = (double)Application.Current.Resources["RipcordIconSizeCaption"],
            VerticalAlignment = VerticalAlignment.Center,
            Glyph = check.State switch
            {
                HdrCheckState.Met => "",     // CheckMark
                HdrCheckState.Unmet => "",   // Cancel
                _ => "",                     // Info
            },
            Foreground = (Brush)Application.Current.Resources[check.State switch
            {
                HdrCheckState.Met => "SystemFillColorSuccessBrush",
                HdrCheckState.Unmet => "SystemFillColorCautionBrush",
                _ => "TextFillColorTertiaryBrush",
            }],
        });

        var text = new TextBlock
        {
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

        text.Inlines.Add(new Run { Text = check.Label });

        if (check.Hint is { Length: > 0 } hint)
        {
            // The remedy sits on the same line, dimmer.
            text.Inlines.Add(new Run
            {
                Text = "  " + hint,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            });
        }

        row.Children.Add(text);
        return row;
    }

    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    // ---- actions ----

    /// <summary>Opens the rebinding page, which saves each change itself.</summary>
    private async void KeyBindings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // A page, not a dialog: capture needs every key, and a dialog reserves Enter and Escape.
            Frame.Navigate(typeof(KeyBindingsPage));
        }
        catch (Exception ex)
        {
            // async void: this cannot be allowed to throw into the message loop.
            Debug.WriteLine($"[Ripcord] key bindings navigation failed: {ex.Message}");
        }
    }

    /// <summary>The whole setup again. It ends on the consoles page, as a first run does.</summary>
    private void OnRunSetupClick(object sender, RoutedEventArgs e)
        => Frame.Navigate(typeof(SetupPage), Ripcord.Presentation.Setup.SetupScope.Full);
}
