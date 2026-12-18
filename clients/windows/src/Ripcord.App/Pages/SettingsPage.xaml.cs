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
/// The tunables.
///
/// <para>
/// Changes save immediately — there is no OK/Cancel, matching how Windows 11 settings behave. Video and GPU
/// changes apply to the <em>next</em> connection, because both require rebuilding the decode pipeline (and, for
/// the GPU, a new device and swap chain).
/// </para>
///
/// <para>
/// Presentation only. Which options exist, what each help line says, when HDR is offerable, and whether a change
/// is worth saving all live in <see cref="SettingsViewModel"/>.
/// </para>
///
/// <para>
/// <b>Handlers are attached in code, after the first render — not in markup.</b> XAML parsing raises change
/// events on its own: <c>Slider.Minimum="2"</c> moves <c>Value</c> from 0 to 2 and fires <c>ValueChanged</c>
/// during <c>InitializeComponent</c>, so markup-attached handlers run before the page has loaded anything.
/// Attaching afterwards means the event cannot happen at all, and no loading flag is needed.
/// </para>
/// </summary>
public sealed partial class SettingsPage : Page, IInitialFocusTarget
{
    private readonly SettingsViewModel _viewModel;

    // Guards the projection, and is not a loading flag: handlers are attached after the first render, so none
    // is needed. This is set and cleared in exactly one method and read in exactly one place. It earns its keep
    // on one specific case:
    // clearing a ComboBox's items drives SelectedIndex to -1 and raises SelectionChanged on the way past, and a
    // handler seeing -1 would clamp it to a real option and save a setting the user never touched.
    private bool _rendering;

    private readonly AccountViewModel _account;

    // One per console on the account that isn't added, kept across re-renders so an Add in progress, or the
    // note it left, survives the account state changing underneath it (docs/console-flow.md, "Settings mirrors
    // this").
    private readonly Dictionary<string, SuggestedConsoleViewModel> _adds = new(StringComparer.OrdinalIgnoreCase);

    public SettingsPage()
    {
        _viewModel = App.Services.CreateSettingsViewModel();
        _account = App.Services.CreateAccountViewModel();

        InitializeComponent();

        _viewModel.PropertyChanged += (_, _) => Render(_viewModel.State);
        _account.PropertyChanged += (_, _) => RenderAccount(_account.State);

        // The live pad readout. Attached on Loaded and released on Unloaded because the router outlives every
        // page: a settings page that stayed subscribed would be held alive by it, and would go on formatting
        // stick positions into a page nobody is looking at.
        Loaded += (_, _) => App.Input.FrameReceived += OnPadFrame;
        Unloaded += (_, _) => App.Input.FrameReceived -= OnPadFrame;
    }

    /// <summary>
    /// Show what the pad is reporting, right now.
    ///
    /// <para>
    /// Frames arrive off the UI thread and at the pad's own rate, which is far faster than anybody can read.
    /// Marshalled, and only the two lines that answer the question somebody opened this row to ask: is the
    /// controller reaching Ripcord at all, and is that stick actually centred.
    /// </para>
    /// </summary>
    private void OnPadFrame(ControllerStateFrame frame)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // The enum's own name for "nothing held" needs no translation and no second string to maintain.
            PadButtonsText.Text = $"{frame.Buttons}";

            PadSticksText.Text =
                $"L ({frame.LeftStickX:F2}, {frame.LeftStickY:F2})   R ({frame.RightStickX:F2}, {frame.RightStickY:F2})   "
                + $"LT {frame.LeftTrigger:F2}  RT {frame.RightTrigger:F2}";
        });
    }

    /// <summary>
    /// Where the caller asked us to land. <see cref="SettingsDestination.Top"/> for an ordinary visit
    /// through the gear button.
    /// </summary>
    private SettingsDestination _destination;

    /// <summary>
    /// The sign-in button, but only for somebody who came here to press it.
    ///
    /// <para>
    /// This has to be the shell's answer rather than a Focus() call of this page's own. The shell seeds focus
    /// from ChromeFrame.Navigated at Low dispatcher priority - which is AFTER Loaded - so anything focused
    /// during load is overwritten a moment later by first-in-tree-order.
    /// </para>
    ///
    /// <para>
    /// Returned unconditionally when that is where they were headed: the button is COLLAPSED unless the build
    /// can sign in at all, and the shell already treats a Focus() that does not land as a reason to fall
    /// through to tree order.
    /// </para>
    ///
    /// <para>
    /// Null for an ordinary visit: tree order is the right default for a settings page.
    /// </para>
    /// </summary>
    public Control? InitialFocus
        => _destination == SettingsDestination.Account ? SignInButton : null;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _destination = e.Parameter as SettingsDestination? ?? SettingsDestination.Top;
    }

    /// <summary>
    /// Put the account section in front of somebody who asked for it: the account is the last card on a long
    /// scroll, and the pairing step's sign-in button would otherwise land them at the top.
    ///
    /// <para>
    /// After the load, because the account card's own contents decide its height and bringing it into view
    /// before then scrolls to where it used to be.
    /// </para>
    /// </summary>
    private void GoToDestination()
    {
        if (_destination != SettingsDestination.Account)
        {
            return;
        }

        // Scrolling only. Focus is answered through InitialFocus, because the shell seeds it after this
        // runs and would overwrite anything set here.
        AccountCard.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
    }

    /// <summary>
    /// async void, confined to this one launcher and unable to throw: everything inside is either guarded by the
    /// view-model or caught here. The load has to be asynchronous because the capability probes are native and
    /// crash the process if run on this thread — see <see cref="IVideoCapabilitiesProbe"/>.
    /// </summary>
    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.LoadAsync();
        }
        catch (Exception ex)
        {
            // The page must stay reachable even when something it reads is broken — it is where a user goes to
            // fix a bad configuration. Rendering still happens below, with whatever the view-model settled on.
            Debug.WriteLine($"[Ripcord] settings load failed: {ex}");
        }

        Render(_viewModel.State);
        RenderAccount(_account.State);
        WireHandlers();

        // Now the cards are their real heights, so bringing one into view scrolls to where it actually is.
        GoToDestination();

        // After the first render, and not awaited above: restoring a stored session is a network round trip,
        // and the rest of the page must not wait on it. It renders itself when it lands.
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
            }
        }
        catch (Exception ex)
        {
            // The view-model already reports its own failures through state; this is the belt-and-braces guard
            // that keeps the settings page reachable, which is where a user goes to fix a bad configuration.
            Debug.WriteLine($"[Ripcord] account restore failed: {ex}");
        }
    }

    /// <summary>
    /// Attach the change handlers. Once, after the first render — see the note on the class.
    /// </summary>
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

    /// <summary>
    /// Run the sign-in flow. The sequence lives in <see cref="AccountSignIn"/> because this page is not the only
    /// surface that starts one — the pairing flow signs in where it stands rather than sending the user here.
    /// </summary>
    private async Task SignInAsync()
    {
        AccountSignInResult result = await AccountSignIn.RunAsync(_account, XamlRoot);

        if (result.Failure is { } failure)
        {
            AccountError.Message = failure;
            AccountError.IsOpen = true;
        }
    }

    /// <summary>
    /// Project the account state. Separate from <see cref="Render"/> because the two view-models change
    /// independently and re-rendering the whole settings page on a sign-in would reset every combo box mid-edit.
    /// </summary>
    private void RenderAccount(AccountViewState s)
    {
        AccountCard.Header = s.Heading;
        AccountCard.Description = s.Detail;

        // Its header is set here rather than from a uid, so its accessible name has to be too.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AccountCard, s.Heading);

        AccountBusy.IsActive = s.IsBusy;
        SignInButton.Visibility = Vis(s.CanSignIn);
        SignOutButton.Visibility = Vis(s.CanSignOut);

        // With no credential there is nothing to press. Saying so in the description beats a dead button.
        AccountCard.IsEnabled = s.Step != AccountStep.Unavailable;

        AccountError.Message = s.Error ?? string.Empty;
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
            // Both facts are worth showing and neither is obvious from the console itself: remote play can be
            // switched off on the console, and remote wake is a separate standby setting people forget they
            // never enabled — which is exactly the case that otherwise presents as "it just won't connect".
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
    /// What a console on the account offers here: "Added" when Ripcord has it, Add when it doesn't and its family
    /// is one Ripcord knows, nothing otherwise. Add is the console list's one-press Add, the same object.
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
            add.Added += _ => RenderAccount(_account.State);
            add.PropertyChanged += (_, _) => RenderAccount(_account.State);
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

    /// <summary>
    /// Project the whole state onto the controls. One method rather than per-property handlers: the state
    /// arrives as one value, so the codec picker and the HDR toggle it gates cannot disagree.
    /// </summary>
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

    /// <summary>
    /// Fill a picker, but only when its contents have actually changed — a rebuild drops the selection and
    /// restores it, which is churn on every render for a list that changes at most once per visit.
    /// </summary>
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
        // A load failure outranks the credential status: this page is where a user goes to fix a bad
        // configuration, so what could not be read matters more than what is protected.
        if (s.LoadError is { } error)
        {
            CredentialProtectionBar.Severity = InfoBarSeverity.Error;
            CredentialProtectionBar.Title = Strings.Settings_SomeNotLoaded;
            CredentialProtectionBar.Message = error;
            CredentialProtectionBar.IsOpen = true;
            return;
        }

        // The good state is Informational, not Success. A permanent green bar for "nothing to do" would be the
        // loudest thing on the page; colour is for the states that ask something of the reader.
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

        // Glyph carries the state, colour reinforces it. Not colour alone: this has to stay legible to a
        // colour-blind user and in high contrast, where the theme brushes collapse toward the same value.
        row.Children.Add(new FontIcon
        {
            // Caption-sized, because the glyph sits inline with caption text. Through the token, not a
            // literal, for the same reason the XAML goes through it: a literal is a size no scale factor
            // can reach.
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
            // The remedy sits on the same line, dimmer: it is only wanted when the check is unmet, and a
            // separate line per hint would double the height of a list that is meant to be glanceable.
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

    /// <summary>
    /// Open the rebinding page, which saves each change through its own view-model as it is made.
    /// </summary>
    private async void KeyBindings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // A page, not a dialog: rebinding by capture wants every key, and a dialog reserves Enter and
            // Escape. It also saves as it goes, so there is nothing to read back here.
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
