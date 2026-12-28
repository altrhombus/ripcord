using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Ripcord.Presentation;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord_App.Accents;
using Ripcord_App.Controls;
using Ripcord_App.Input;
using Ripcord_App.Services;

namespace Ripcord_App.Pages;

/// <summary>
/// The add-a-console page. Presentation only: the state machine lives in <see cref="AddConsoleFlow"/>, and
/// this class projects one <see cref="AddConsoleFlowState"/> onto controls and turns clicks into flow calls.
/// </summary>
public sealed partial class AddConsolePage : Page, IStepBack
{
    /// <summary>The navigation parameter that opens the page as the first-run setup's console step.</summary>
    public static readonly object FromSetup = new();

    // A console the list suggested from this network, to start at; the navigation parameter, as FromSetup is.
    private Ripcord.Core.Discovery.DiscoveredConsole? _startAt;

    private readonly RipcordAppServices _services;

    // Built in OnNavigatedTo, where the navigation parameter arrives. OnNavigatedTo runs before Loaded, which
    // starts the flow.
    private AddConsoleFlow _flow = null!;

    // The step last drawn, so the celebration assembles once, on arrival, not on every state change after it.
    private AddConsoleStep? _renderedStep;

    /// <summary>This page's view-model over the shared account session, used only to run a sign-in from here.</summary>
    private readonly AccountViewModel _account;

    // Guards against a second navigation if Completed were ever raised twice.
    private bool _leaving;

    // What FocusForStep last seeded, so focus moves on a step change and not on every state change. The
    // control too: on the link step, what there is to press changes without the step changing.
    private AddConsoleStep? _focusedStep;
    private Control? _focusedTarget;

    // Keeps the caret on the same discovered console when the list reorders around it.
    private FocusAnchor? _discoveryAnchor;

    // True while focus is still where the Find step put it (Rescan, before anything was found) and the user has
    // not moved it. Only then does the first console to answer take focus; see OnDiscoveredChanged.
    private bool _awaitingFirstResult;

    public AddConsolePage()
    {
        // Resolved before InitializeComponent; see ConsolesPage.
        _services = App.Services;
        _account = _services.CreateAccountViewModel();

        InitializeComponent();

        // Started from Loaded: the scan is asynchronous and results must not arrive before the page is built.
        Loaded += (_, _) => _ = StartFlowAsync();

        // A contrast theme switched on or off while the page is up repaints the step trail; see StepDashPainter.
        Loaded += (_, _) => AppEffects.Changed += OnEffectsChanged;
        Unloaded += (_, _) => AppEffects.Changed -= OnEffectsChanged;

        BuildFamilyCard(Ps5Button, ConsoleFamily.Ps5);
        BuildFamilyCard(Ps4Button, ConsoleFamily.Ps4);
        BuildFamilyCard(XboxButton, ConsoleFamily.Xbox);
        // Hidden, not disabled, when unsupported. The column collapses with it so the other two fill the row.
        XboxButton.Visibility = Vis(ConsoleFamily.Xbox.IsSelectable);
        XboxColumn.Width = ConsoleFamily.Xbox.IsSelectable
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _flow = _services.CreateAddConsoleFlow(partOfSetup: ReferenceEquals(e.Parameter, FromSetup));
        _startAt = e.Parameter as Ripcord.Core.Discovery.DiscoveredConsole;
        _flow.PropertyChanged += (_, _) => Render(_flow.State);
        _flow.Completed += OnFlowCompleted;

        DiscoveredList.ItemsSource = _flow.Discovered;
        AccountList.ItemsSource = _flow.OnAccount;

        // The list inserts sorted, so a late answer can land above the focused row; the anchor keeps the caret.
        _discoveryAnchor = new FocusAnchor(DiscoveredList, DispatcherQueue);
        _discoveryAnchor.Watch(_flow.Discovered);

        _flow.Discovered.CollectionChanged += OnDiscoveredChanged;
        RescanButton.LostFocus += OnRescanLostFocus;

        Render(_flow.State);
    }

    /// <summary>
    /// The first console to answer takes focus, but only while focus is still on the seed and has never left
    /// it. Otherwise an arrival never moves focus.
    /// </summary>
    private void OnDiscoveredChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_awaitingFirstResult && e.Action == NotifyCollectionChangedAction.Add)
        {
            QueueHandOffToFirstResult();
        }
    }

    /// <summary>
    /// Hands focus to the first result once it can take it. Also started by the seed, since a console can
    /// answer before the seed runs. Polled: the container exists before the button inside it is focusable.
    /// </summary>
    private void QueueHandOffToFirstResult()
    {
        if (_handOffTimer is null)
        {
            _handOffTimer = DispatcherQueue.CreateTimer();
            _handOffTimer.Interval = TimeSpan.FromMilliseconds(50);
            _handOffTimer.IsRepeating = true;
            _handOffTimer.Tick += OnHandOffTick;
        }

        _handOffAttempts = 0;
        _handOffTimer.Start();
    }

    private void OnHandOffTick(DispatcherQueueTimer timer, object args)
    {
        // Give up after a second (20 ticks); focus stays where it is.
        if (TryHandOffToFirstResult() || ++_handOffAttempts >= 20)
        {
            timer.Stop();
        }
    }

    // Repeats while a hand-off waits for its button to load. One per page, stopped when the page is left.
    private DispatcherQueueTimer? _handOffTimer;
    private int _handOffAttempts;

    /// <summary>True when there is nothing more to wait for: focus was handed over, or the moment has passed.</summary>
    private bool TryHandOffToFirstResult()
    {
        if (!_awaitingFirstResult
            || XamlRoot is null
            || !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), RescanButton))
        {
            return true;
        }

        if (DiscoveredList.ContainerFromIndex(0) is not DependencyObject first
            || FocusManager.FindFirstFocusableElement(first) is not Control result)
        {
            return false;
        }

        _awaitingFirstResult = false;
        result.Focus(FocusState.Keyboard);
        return true;
    }

    private void OnRescanLostFocus(object sender, RoutedEventArgs e) => _awaitingFirstResult = false;

    /// <summary>
    /// The code route's exchange is left to finish, as Back is: leaving the page would cancel it part-way.
    /// The account route's wait has Stop, and leaving stops it.
    /// </summary>
    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        AddConsoleFlowState state = _flow.State;
        if (state.IsPairing && !state.CanStopPairing)
        {
            e.Cancel = true;
            return;
        }

        base.OnNavigatingFrom(e);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // Cancels an in-flight scan and an in-flight pairing.
        _ = _flow.DisposeAsync();

        // The flow outlives this call while it disposes, so release the anchor's handlers now.
        _discoveryAnchor?.Dispose();
        _discoveryAnchor = null;

        _flow.Discovered.CollectionChanged -= OnDiscoveredChanged;
        RescanButton.LostFocus -= OnRescanLostFocus;
        _awaitingFirstResult = false;
        _handOffTimer?.Stop();

        base.OnNavigatedFrom(e);
    }

    // ----------------------------------------------------------------------------------------------------
    // Render
    // ----------------------------------------------------------------------------------------------------

    /// <summary>Projects the whole state onto the controls in one pass.</summary>
    private void Render(AddConsoleFlowState s)
    {
        FamilyPanel.Visibility = Vis(s.Step == AddConsoleStep.Family);
        FindPanel.Visibility = Vis(s.Step == AddConsoleStep.Find);
        LinkPanel.Visibility = Vis(s.Step == AddConsoleStep.Link);
        PairingPanel.Visibility = Vis(s.Step == AddConsoleStep.Pairing);
        StopPairingButton.Content = Strings.Pairing_Stop;
        StopPairingButton.Visibility = Vis(s.CanStopPairing);
        DonePanel.Visibility = Vis(s.Step == AddConsoleStep.Done);

        _reachedDash = s.ReachedDash;
        PaintDashes();

        FamilyNote.Message = s.FamilyNote ?? string.Empty;
        FamilyNote.Severity = InfoBarSeverity.Informational;
        FamilyNote.IsOpen = s.FamilyNote is not null;

        FindHeading.Text = s.FindHeading;
        FindSubheading.Text = s.FindSubheading;
        ScanProgress.Visibility = Vis(s.IsScanning);
        // Enabled while scanning too, so a page opened mid-scan has somewhere safe to seed focus. Pressing it
        // mid-scan restarts the scan.
        RescanButton.IsEnabled = true;
        ManualEntryPanel.Visibility = Vis(s.ManualEntryOpen);

        FindSignInPanel.Visibility = Vis(s.FindSignInLeads);
        FindSignInText.Text = s.FindSignInText;
        FindSignInButton.Content = s.SignInActionLabel;
        FindChecksText.Text = s.FindChecks;
        FindChecksText.Visibility = Vis(s.FindChecks.Length > 0);
        ManualEntryButton.Visibility = Vis(!s.ManualEntryOpen);

        LinkHeading.Text = s.LinkHeading;
        ConsoleStepsText.Text = s.ConsoleStepsText;

        // The account-id box belongs to the code route; signed in, the id is known and the box is hidden.
        AccountEntryPanel.Visibility = Vis(!s.AccountIdIsAutomatic && s.CodeEntryShown);

        // Two sign-in offers, never both: the lead one while the form waits to be asked for, the quiet one by
        // the account-id field on the code route. The flow decides whether either appears.
        SignInLeadPanel.Visibility = Vis(s.SignInLeads);
        SignInLeadText.Text = s.SignInLeadText;
        SignInLeadButton.Content = s.SignInActionLabel;
        UseCodeLink.Content = s.CodeRouteLabel;

        SignInErrorBar.Message = s.SignInError;
        SignInErrorBar.IsOpen = s.SignInError.Length > 0;

        SignInInvitation.Message = s.SignInInvitation;
        SignInButton.Content = s.SignInActionLabel;
        SignInInvitation.IsOpen = s.SignInInvitation.Length > 0;

        SwitchRouteLink.Visibility = Vis(s.RouteChoiceOffered);
        SwitchRouteLink.Content = s.SwitchRouteLabel;

        ConsoleStepsCard.Visibility = Vis(s.CodeEntryShown);
        PasscodeBox.Visibility = Vis(s.CodeEntryShown);
        AccountKnownNote.Visibility = Vis(s.AccountIdIsAutomatic);
        AccountKnownNote.Message = s.AccountIdNote;
        AccountKnownNote.IsOpen = s.AccountIdIsAutomatic;

        // This page only chooses the tone (a StatusTone crosses the boundary, never a Brush). Shown only with
        // something to say: on the code route with nothing wrong the note is empty by design.
        bool accountNoteShown = s.AccountPairingOffered && s.AccountPairingNote.Length > 0;
        AccountPairingNote.Visibility = Vis(accountNoteShown);
        AccountPairingNote.Message = s.AccountPairingNote;
        // The note's own tone, not whether the route is available: the route can be available with a condition.
        AccountPairingNote.Severity = s.AccountPairingNoteTone switch
        {
            StatusTone.Positive => InfoBarSeverity.Success,
            StatusTone.Caution => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Informational,
        };
        AccountPairingNote.IsOpen = accountNoteShown;

        LinkStatus.Severity = InfoBarSeverity.Error;
        if (s.LinkError is not null && LinkStatus.Message != s.LinkError)
        {
            Announcer.Announce(LinkStatus, s.LinkError, important: true);
        }

        LinkStatus.Message = s.LinkError ?? string.Empty;

        // The raw reason, small, under the plain one: for a bug report, not for reading first.
        LinkStatus.Content = s.LinkErrorDetail.Length == 0 ? null : new TextBlock
        {
            Text = s.LinkErrorDetail,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Style = (Style)Application.Current.Resources["RipcordSubtleCaptionStyle"],
        };
        LinkStatus.IsOpen = s.LinkError is not null;

        if (s.Step == AddConsoleStep.Pairing && PairingStatusText.Text != s.PairingStatus)
        {
            Announcer.Announce(PairingStatusText, s.PairingStatus);
        }

        if (s.Step == AddConsoleStep.Done && DoneSubtext.Text != s.DoneSubtext)
        {
            Announcer.Announce(DoneSubtext, s.DoneSubtext, important: true);
        }

        PairingStatusText.Text = s.PairingStatus;
        PairingHint.Text = s.PairingHint;
        DoneSubtext.Text = s.DoneSubtext;

        // Prefill once, and only while empty: Render also runs on the user's own keystrokes.
        if (s.Step == AddConsoleStep.Done && NameBox.Text.Length == 0 && s.SuggestedName.Length > 0)
        {
            NameBox.Text = s.SuggestedName;
        }

        BackButton.Visibility = Vis(s.HasPreviousStep);
        BackButton.IsEnabled = s.CanGoBack;

        // Hidden while the form is still an offer: there is nothing to pair yet.
        PrimaryButton.Visibility = Vis(s.Step is AddConsoleStep.Link or AddConsoleStep.Done && !s.SignInLeads);
        // Composed portably, including at Done.
        PrimaryButton.Content = s.PairActionLabel;

        // "Play now" is a launch, so at Done it is the wedge (design.md). From setup the button returns to
        // setup, launches nothing, and stays an accent button.
        bool launches = s.Step == AddConsoleStep.Done && !_flow.IsPartOfSetup;
        PrimaryButton.Style = (Style)Application.Current.Resources[launches ? "RipcordWedgeButtonStyle" : "AccentButtonStyle"];

        if (s.Step == AddConsoleStep.Done && _renderedStep != AddConsoleStep.Done)
        {
            DoneMark.Assemble();
        }

        _renderedStep = s.Step;
        PrimaryButton.IsEnabled = s.Step == AddConsoleStep.Done || s.CanPair;

        // From setup the primary button is the only way on, so there is no second.
        SecondaryButton.Visibility = Vis(s.Step == AddConsoleStep.Done && !_flow.IsPartOfSetup);
        SecondaryButton.Content = s.DoneActionLabel;
        SecondaryButton.IsEnabled = true;

        FocusForStep(s);
    }

    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    // The last step reached, kept so the trail can be repainted when the contrast theme changes under the page.
    private int _reachedDash;

    private void PaintDashes() => StepDashPainter.Paint(_reachedDash, StepDash1, StepDash2, StepDash3);

    private void OnEffectsChanged() => PaintDashes();

    /// <summary>
    /// Seeds focus for a step that has just become visible. Only on a step change, so the caret is not pulled
    /// out of a text box mid-typing.
    /// </summary>
    private void FocusForStep(AddConsoleFlowState s)
    {
        AddConsoleStep step = s.Step;

        Control? target = step switch
        {
            // On the link step the state decides: the sign-in offer when it leads, the primary button when
            // the account route can pair, otherwise the code box.
            AddConsoleStep.Link when s.SignInLeads => SignInLeadButton,
            AddConsoleStep.Link when s.Route == PairingRoute.Account && s.CanPairWithAccount => PrimaryButton,
            AddConsoleStep.Family => Ps5Button,
            AddConsoleStep.Link => PasscodeBox,

            // Play now, not the name box: focusing a TextBox opens the soft keyboard on a handheld.
            AddConsoleStep.Done => PrimaryButton,

            // The first result if there is one, otherwise Rescan, which is always present. Not re-run when
            // results arrive later. An item's container is a ContentPresenter, not a Control, so look for the
            // focusable button inside it.
            AddConsoleStep.Find => (DiscoveredList.Items.Count > 0
                    && DiscoveredList.ContainerFromIndex(0) is DependencyObject first
                    ? FocusManager.FindFirstFocusableElement(first) as Control
                    : null) ?? RescanButton,

            // The pairing panel has no control, so nothing is seeded. Focus drops off the collapsed Link
            // controls and the watchdog recovers it. Do not add a focus call here.
            _ => null,
        };

        if (_focusedStep == step && (step != AddConsoleStep.Link || ReferenceEquals(_focusedTarget, target)
                                     || IsTypingInto()))
        {
            return;
        }

        // Recorded only once focus has landed. The first render runs from OnNavigatedTo, before the page is
        // in the tree, where Focus() returns false; the next render retries.
        if (target is null || target.Focus(FocusState.Keyboard))
        {
            _focusedStep = step;
            _focusedTarget = target;

            // Seeded on Rescan because nothing has answered: the first console that does may take focus.
            _awaitingFirstResult = step == AddConsoleStep.Find && ReferenceEquals(target, RescanButton);

            if (_awaitingFirstResult && DiscoveredList.Items.Count > 0)
            {
                QueueHandOffToFirstResult();
            }
        }
    }

    /// <summary>
    /// Whether the player has started typing into a field. A change on the link step must not move focus
    /// out of it.
    /// </summary>
    private bool IsTypingInto()
        => XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) switch
        {
            TextBox box => box.Text.Length > 0,
            PasswordBox box => box.Password.Length > 0,
            _ => false,
        };

    // ----------------------------------------------------------------------------------------------------
    // 1. Which console
    // ----------------------------------------------------------------------------------------------------

    /// <summary>Builds a family's card; the three differ only in their data.</summary>
    private static void BuildFamilyCard(Button button, ConsoleFamily family)
    {
        var panel = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };

        panel.Children.Add(new FamilyMark
        {
            Width = 16,
            Height = 28,
            Accent = AccentResources.Brush(family.Accent),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        panel.Children.Add(new TextBlock
        {
            Text = family.LongName,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });

        if (family.SupportChip is { } chip)
        {
            panel.Children.Add(new Border
            {
                Style = (Style)Application.Current.Resources["RipcordChipStyle"],
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = chip,
                    Style = (Style)Application.Current.Resources["RipcordSubtleCaptionStyle"],
                },
            });
        }

        button.Content = panel;
    }

    private async void OnFamilyClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            await _flow.SelectFamilyAsync(ConsoleFamily.ForPlatformName(key));
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 2. Find it
    // ----------------------------------------------------------------------------------------------------

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await _flow.RescanAsync();

    private void OnManualEntryClick(object sender, RoutedEventArgs e)
    {
        _flow.OpenManualEntry();
        HostBox.Focus(FocusState.Keyboard);
    }

    private void OnUseAddressClick(object sender, RoutedEventArgs e) => _flow.UseTypedAddress(HostBox.Text);

    private void OnDiscoveredConsoleClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DiscoveredConsoleCard card })
        {
            _flow.SelectDiscovered(card);
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 3. Link, 4. Pair
    // ----------------------------------------------------------------------------------------------------

    private void OnLinkInputChanged(object sender, TextChangedEventArgs e)
        => _flow.SetLinkInput(PasscodeBox.Text, AccountBox.Text);

    /// <summary>
    /// Starts the first scan. Fire-and-forget from an event handler, so it must not throw: a failing scanner
    /// leaves the page usable for a typed address.
    /// </summary>
    private async Task StartFlowAsync()
    {
        try
        {
            // Opened from a suggestion on the console list: straight to that console's link step.
            await (_startAt is { } console ? _flow.StartAtAsync(console) : _flow.StartAsync());
        }
        catch (Exception)
        {
            // The flow reports a failed scan through its own subheading.
        }
    }

    /// <summary>Signs in through a modal, without leaving the flow or the current step.</summary>
    private async void OnSignInClick(object sender, RoutedEventArgs e)
    {
        AccountSignInResult result = await AccountSignIn.RunAsync(_account, XamlRoot);

        // Reported either way: success starts the console-list lookup, failure is shown on this step.
        _flow.AccountSignInFinished(result.Failure);
    }

    private void OnStopPairingClick(object sender, RoutedEventArgs e) => _flow.StopPairing();

    /// <summary>Shows the code form.</summary>
    private void OnUseCodeClick(object sender, RoutedEventArgs e) => _flow.RevealCodeRoute();

    /// <summary>Switches to the other pairing route.</summary>
    private void OnSwitchRoute(object sender, RoutedEventArgs e)
        => _flow.SelectRoute(_flow.State.Route == PairingRoute.Account ? PairingRoute.Code : PairingRoute.Account);

    private async void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        switch (_flow.State.Step)
        {
            case AddConsoleStep.Link:
                await _flow.PairBySelectedRouteAsync();
                break;
            case AddConsoleStep.Done:
                // The flow ignores connect when it is the setup's step; the setup comes next.
                _flow.Finish(NameBox.Text, connect: true);
                break;
        }
    }

    private async void OnSecondaryClick(object sender, RoutedEventArgs e)
    {
        switch (_flow.State.Step)
        {
            case AddConsoleStep.Done:
                _flow.Finish(NameBox.Text, connect: false);
                break;
        }
    }

    /// <summary>
    /// The shell's Back (title bar, Esc, the pad's B) walks the flow's steps before it leaves the page. Held
    /// during the pairing exchange.
    /// </summary>
    bool IStepBack.TryStepBack()
    {
        AddConsoleFlowState state = _flow.State;
        if (state.IsPairing)
        {
            return true;
        }

        if (!state.HasPreviousStep)
        {
            return false;
        }

        _ = _flow.BackAsync();
        return true;
    }

    private async void OnBackClick(object sender, RoutedEventArgs e)
    {
        // False means the flow had nowhere left to step back to, so back means leaving it.
        if (!await _flow.BackAsync() && Frame.CanGoBack)
        {
            Frame.GoBack();
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 5. Done
    // ----------------------------------------------------------------------------------------------------

    private void OnFlowCompleted(AddConsoleCompletion completion)
    {
        if (_leaving)
        {
            return;
        }

        _leaving = true;

        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }

        // Back on the list, the added console's card takes focus. The list isn't cached: it is a new page
        // that builds its cards when it loads, after this.
        if (Frame.Content is ConsolesPage list)
        {
            list.FocusConsoleWhenShown(completion.Console.Id);
        }

        if (completion.ConnectNow)
        {
            _services.Shell.ShowStream(completion.Console);
        }
    }
}
