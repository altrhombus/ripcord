using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Ripcord.Core.Consoles;
using Ripcord.Core.Launch;
using Ripcord.Presentation;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;
using Ripcord_App.Input;
using Ripcord_App.Accents;
using Ripcord_App.Controls;
using Ripcord_App.Converters;
using Ripcord_App.Services;

namespace Ripcord_App.Pages;

public sealed partial class ConsolesPage : Page, IInitialFocusTarget
{
    /// <summary>
    /// The grid when anything is paired, so the first press plays. Focusing a <see cref="GridView"/> hands
    /// focus to its first or last-focused item. Null with nothing paired; the shell falls back to tree order.
    /// </summary>
    public Control? InitialFocus
        => ConsoleGrid.Visibility == Visibility.Visible ? ConsoleGrid : null;

    private readonly RipcordAppServices _services;
    private readonly IPairedConsoleStore _store;

    // Fills in each card's live reachability and watches a rest-requested console settle. The probing policy
    // lives in the monitor; this page only decides when to ask.
    private readonly ConsoleReachabilityMonitor _reachability;

    /// <summary>
    /// The grid's items: every paired console, then the add tile. Observable so cards update in place.
    /// </summary>
    private readonly ObservableCollection<object> _items = [];

    // Consoles on the account not added yet (docs/console-flow.md). One collection, shown as tiles in the grid
    // beside the player's own consoles, or as rows on the empty list.
    private readonly ObservableCollection<SuggestedConsoleViewModel> _suggestions = [];

    // Cancels a suggestion lookup when the list is rebuilt or the page goes away.
    private CancellationTokenSource? _suggestCts;

    // A console just added from a suggestion, or put back by Undo, to take focus when its card is realised.
    private string? _focusConsoleId;

    // Withdraws the offer of Undo after a removal.
    private DispatcherQueueTimer? _removedTimer;
    private DispatcherQueueTimer? _networkSettle;

    /// <summary>How long Undo stays on offer. Held open while focus is on it.</summary>
    private static readonly TimeSpan UndoOfferedFor = TimeSpan.FromSeconds(12);

    // Cancels the in-flight status probes when the list is rebuilt or the page goes away, so a probe cannot
    // resolve onto a row that has since been replaced.
    private CancellationTokenSource? _probeCts;

    // The console (by host) we asked to rest as we left the last session, so the next Refresh shows it
    // "Going to sleep…" and watches it settle. Null when the last disconnect did not request rest.
    private string? _restRequestedId;

    // Stops the hero's focus-on-load firing again when containers are recycled. Reset by Refresh.
    private bool _heroFocusTaken;

    // The layout the cards were last composed for, used by container preparation to size the panel.
    private CardLayout _layout;

    public ConsolesPage()
    {
        // Resolved before InitializeComponent, so compiled bindings see live objects on their first pass.
        _services = App.Services;
        _store = _services.Consoles;
        _reachability = _services.CreateReachabilityMonitor();

        InitializeComponent();

        ConsoleGrid.ItemsSource = _items;
        EmptySuggestionList.ItemsSource = _suggestions;
        EmptySuggestionsHeading.Text = Strings.Suggestion_FoundOnAccount;

        // A press ends wherever the pointer ends it, handled or not: see EndPress.
        AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndPress()), handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndPress()), handledEventsToo: true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => EndPress()), handledEventsToo: true);

        // And a move with nothing held, for a release that reached none of the three.
        AddHandler(PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (_pressedCard is not null && !e.Pointer.IsInContact)
            {
                EndPress();
            }
        }), handledEventsToo: true);

        Loaded += (_, _) => Refresh();
        Loaded += (_, _) => _ = ShowGameInputNoticeAsync();
        Loaded += (_, _) => ShowRecoveryNotice();
        Loaded += (_, _) => System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        Unloaded += (_, _) =>
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            _networkSettle?.Stop();
            CancelProbes();
            _suggestCts?.Cancel();
        };
    }

    /// <summary>Open the GameInput notice when it is missing and the notice hasn't been closed before.</summary>
    private async Task ShowGameInputNoticeAsync()
    {
        if (_services.Settings.Current.GameInputNoticeClosed)
        {
            return;
        }

        bool installed;
        try
        {
            // Native, so off the UI thread.
            installed = await Task.Run(Ripcord.Input.GameInputControllerSource.IsRuntimeAvailable);
        }
        catch (Exception)
        {
            return;   // unknown says nothing
        }

        GameInputBar.IsOpen = !installed;
    }

    private void ShowRecoveryNotice()
    {
        if (!App.RecoveryUnseen)
        {
            return;
        }

        App.RecoveryUnseen = false;
        RecoveredBar.Title = Strings.Recovered_Title;
        RecoveredBar.Message = Strings.Recovered_Message;
        RecoveredOpenFolderButton.Content = Strings.Recovered_OpenFolder;
        RecoveredBar.IsOpen = true;
    }

    private void OnRecoveredOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(App.CrashLogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Ripcord] opening the log folder failed: {ex.Message}");
        }
    }

    private void OnGameInputBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        // Remembered only when closed by the person, not by the page.
        if (args.Reason == InfoBarCloseReason.CloseButton)
        {
            _services.Settings.Save(_services.Settings.Current with { GameInputNoticeClosed = true });
        }
    }

    /// <summary>
    /// Called by the window when a stream closes and this page is visible again; <c>Loaded</c> fires only
    /// once. Carries the rest-on-disconnect intent so the console just left shows as going to rest.
    /// </summary>
    public void OnReturnedFromStream(string? consoleId, bool restRequested)
    {
        _restRequestedId = restRequested ? consoleId : null;
        Refresh();
    }

    /// <summary>
    /// Rebuilds the page for what is paired: the first-run explanation when nothing is, otherwise the grid at
    /// the density <see cref="CardMetrics"/> returns. The one-console hero is that grid with one cell.
    /// </summary>
    private void Refresh()
    {
        CancelProbes();
        _heroFocusTaken = false;

        List<ConsoleCardViewModel> consoles = _store.Load().Select(_services.CreateConsoleCard).ToList();

        _items.Clear();
        _suggestions.Clear();

        foreach (ConsoleCardViewModel item in consoles)
        {
            _items.Add(item);
        }

        CardLayout layout = ApplyCardLayout(consoles.Count);

        // The add tile is in the collection only when the layout asks for it; the hero offers the link below.
        if (layout.ShowAddTile)
        {
            _items.Add(AddConsolePlaceholder.Instance);
        }

        ConsoleGrid.Visibility = Vis(consoles.Count > 0);
        EmptyState.Visibility = Vis(consoles.Count == 0);
        HeroAddLink.Visibility = Vis(consoles.Count > 0 && !layout.ShowAddTile);

        // The subtitle instructs someone to pick from several. With one console there is nothing to pick.
        SubtitleText.Visibility = Vis(consoles.Count > 1);

        PlaceSuggestions();
        _ = LoadSuggestionsAsync([.. consoles.Select(c => c.Console)]);

        TryLaunchDirectly(consoles);

        // Fire-and-forget: nothing on this page waits on the jump list; see PlayJumpList.
        _ = PlayJumpList.RefreshAsync(consoles.Select(c => c.Console).ToList());

        if (consoles.Count > 0)
        {
            // Consume the rest intent for this pass only; a later plain Refresh must not re-arm the watch.
            string? restId = _restRequestedId;
            _restRequestedId = null;

            _probeCts = new CancellationTokenSource();
            _ = _reachability.RefreshAsync(consoles, restId, _probeCts.Token);
        }
    }

    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Offers the consoles on the account and on this network that aren't added yet. Never an error: no
    /// account, a failed ask or nothing to suggest all mean no suggestions. The account's come first.
    /// </summary>
    private async Task LoadSuggestionsAsync(IReadOnlyList<PairedConsole> paired)
    {
        _suggestCts?.Cancel();
        var cts = new CancellationTokenSource();
        _suggestCts = cts;

        Task<IReadOnlyList<Ripcord.Core.Discovery.DiscoveredConsole>> here =
            _services.SuggestedOnThisNetworkAsync(paired, cts.Token);

        IReadOnlyList<CloudConsole> listed;
        try
        {
            listed = await _services.SuggestedConsolesAsync(paired, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Back on the UI thread (no ConfigureAwait here). A rebuild while asking makes this answer stale.
        if (!ReferenceEquals(_suggestCts, cts) || cts.IsCancellationRequested)
        {
            return;
        }

        foreach (CloudConsole console in listed)
        {
            SuggestedConsoleViewModel suggestion = _services.CreateSuggestion(console);
            suggestion.Added += OnSuggestionAdded;
            suggestion.Dismissed += () => RemoveSuggestion(suggestion);
            _suggestions.Add(suggestion);
        }

        PlaceSuggestions();

        IReadOnlyList<Ripcord.Core.Discovery.DiscoveredConsole> found;
        try
        {
            found = await here;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(_suggestCts, cts) || cts.IsCancellationRequested || found.Count == 0)
        {
            return;
        }

        foreach (Ripcord.Core.Discovery.DiscoveredConsole console in found)
        {
            AddNetworkSuggestion(console);
        }

        PlaceSuggestions();
    }

    private void AddNetworkSuggestion(Ripcord.Core.Discovery.DiscoveredConsole console)
    {
        if (_suggestions.Any(s => IsSuggestionFor(s, console)))
        {
            return;
        }

        // It may need a code, so Add opens the add page at its link step rather than pairing on the tile.
        SuggestedConsoleViewModel suggestion = _services.CreateNetworkSuggestion(console);
        suggestion.PairOnAddPage += chosen => Frame.Navigate(typeof(AddConsolePage), chosen);
        suggestion.Dismissed += () => RemoveSuggestion(suggestion);
        _suggestions.Add(suggestion);
    }

    private static bool IsSuggestionFor(SuggestedConsoleViewModel suggestion, Ripcord.Core.Discovery.DiscoveredConsole console)
        => suggestion.Found is { } shown && string.Equals(shown.Id, console.Id, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The network changed: scans again and drops the suggestions that no longer answer, adding any that now
    /// do. The ones that still answer stay as they are, so focus on one is kept.
    /// </summary>
    private async Task RescanNetworkSuggestionsAsync()
    {
        if (_suggestCts is not { } cts)
        {
            return;
        }

        IReadOnlyList<Ripcord.Core.Discovery.DiscoveredConsole> found;
        try
        {
            found = await _services.SuggestedOnThisNetworkAsync(
                [.. _items.OfType<ConsoleCardViewModel>().Select(c => c.Console)], cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(_suggestCts, cts) || cts.IsCancellationRequested)
        {
            return;
        }

        foreach (SuggestedConsoleViewModel gone in _suggestions
                     .Where(s => s.Found is not null && !found.Any(f => IsSuggestionFor(s, f))).ToList())
        {
            _suggestions.Remove(gone);
        }

        foreach (Ripcord.Core.Discovery.DiscoveredConsole console in found)
        {
            AddNetworkSuggestion(console);
        }

        PlaceSuggestions();
    }

    /// <summary>
    /// Places the suggestions: rows on the empty list, or tiles in the grid ahead of the add tile. A suggestion
    /// turns the one-console hero into a grid (<see cref="GridTileCount"/>).
    /// </summary>
    private void PlaceSuggestions()
    {
        foreach (SuggestedConsoleViewModel tile in _items.OfType<SuggestedConsoleViewModel>().ToList())
        {
            _items.Remove(tile);
        }

        int paired = _items.OfType<ConsoleCardViewModel>().Count();
        bool any = _suggestions.Count > 0;

        EmptySuggestions.Visibility = Vis(paired == 0 && any);

        // One accent per screen: with a console of theirs to add, the generic add steps back to a plain button.
        EmptyStateAddButton.Style = paired == 0 && any
            ? null
            : (Style)Application.Current.Resources["AccentButtonStyle"];

        if (paired == 0)
        {
            return;
        }

        CardLayout layout = ApplyCardLayout(GridTileCount());

        // The hero and the grid differ in where "add a console" lives: the tile in a grid, the link under a hero.
        bool hasAddTile = _items.Contains(AddConsolePlaceholder.Instance);
        if (layout.ShowAddTile && !hasAddTile)
        {
            _items.Add(AddConsolePlaceholder.Instance);
        }
        else if (!layout.ShowAddTile && hasAddTile)
        {
            _items.Remove(AddConsolePlaceholder.Instance);
        }

        HeroAddLink.Visibility = Vis(!layout.ShowAddTile);

        int at = _items.IndexOf(AddConsolePlaceholder.Instance) is var add and >= 0 ? add : _items.Count;
        foreach (SuggestedConsoleViewModel suggestion in _suggestions)
        {
            _items.Insert(at++, suggestion);
        }
    }

    private void RemoveSuggestion(SuggestedConsoleViewModel suggestion)
    {
        _suggestions.Remove(suggestion);
        PlaceSuggestions();
    }

    /// <summary>
    /// Gives <paramref name="consoleId"/>'s card focus as it appears, so the next press plays it
    /// (docs/console-flow.md, step 3).
    /// </summary>
    public void FocusConsoleWhenShown(string consoleId) => _focusConsoleId = consoleId;

    /// <summary>A suggestion became a console: rebuilds the list and gives its card focus.</summary>
    private void OnSuggestionAdded(PairedConsole paired)
    {
        // An Add can finish after this page was left. Its console is stored; the next load shows it.
        if (!IsLoaded)
        {
            return;
        }

        _focusConsoleId = paired.Id;
        Refresh();
        CelebrateWhenSettled(paired.Id, triesLeft: 10);
    }

    /// <summary>
    /// Celebrates on the new card once the list has settled, retrying a frame later while the card isn't
    /// realised. Not from container preparation: the grid can hand that first container to another item.
    /// </summary>
    private void CelebrateWhenSettled(string consoleId, int triesLeft)
        => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            ConsoleCardViewModel? item = _items.OfType<ConsoleCardViewModel>()
                .FirstOrDefault(c => string.Equals(c.Console.Id, consoleId, StringComparison.OrdinalIgnoreCase));
            var root = (ConsoleGrid.ContainerFromItem(item) as GridViewItem)?.ContentTemplateRoot as FrameworkElement;
            if (item is not null && (root is null || !root.IsLoaded) && triesLeft > 0)
            {
                CelebrateWhenSettled(consoleId, triesLeft - 1);
                return;
            }

            _services.DiagnosticTrace?.Invoke(
                $"consoles: celebrating the added card (card {(item is null ? "missing" : "present")}, "
                + $"{(root is null ? "not realised" : root.IsLoaded ? "on screen" : "not loaded")}, "
                + $"motion {(AppMotion.Enabled ? "on" : "off")}, {triesLeft} tries left)");
            CelebrateArrival(root);
        });

    /// <summary>
    /// The pairing celebration on the card (design.md, "The celebration"; console-flow.md, step 1): the wedge
    /// assembles, then its trail. Only for a suggestion's Add. Does nothing with animation effects off.
    /// </summary>
    private void CelebrateArrival(FrameworkElement? card)
    {
        if (!AppMotion.Enabled || card is null)
        {
            return;
        }

        if (card.FindName("CardWedge") is not UIElement wedge || card.FindName("CardTrail") is not UIElement trail)
        {
            _services.DiagnosticTrace?.Invoke("consoles: the added card's wedge or trail wasn't found; no celebration");
            return;
        }

        // Started once the card is loaded: a storyboard begun on an unloaded element completes at once. Nothing
        // is hidden ahead of that, since a recycled card whose Loaded never came would keep an invisible wedge.
        void Begin()
        {
            // Paced after the card's own item transition, or the transition swamps it: the card lands, then the
            // wedge, then the trail. Enter holds both at 0 until their turn.
            TimeSpan enter = AppMotion.Duration("RipcordDurationEnter");
            TimeSpan step = AppMotion.Duration("RipcordDurationStateChange");
            KeySpline ease = AppMotion.Ease("RipcordEaseEnter");
            var wedgeShift = new TranslateTransform();
            var trailShift = new TranslateTransform();
            wedge.RenderTransform = wedgeShift;
            trail.RenderTransform = trailShift;

            // The wedge comes in from its trailing edge; the trail streams out behind it, as the mark's does.
            var board = new Storyboard();
            RipcordMark.Enter(board, wedge, wedgeShift, from: 40, enter, enter, ease);
            RipcordMark.Enter(board, trail, trailShift, from: 12, enter + step, enter, ease);

            // Settled as plain values when it ends, so a recycled container keeps a visible wedge.
            board.Completed += (_, _) =>
            {
                _services.DiagnosticTrace?.Invoke("consoles: the added card's celebration finished");
                board.Stop();
                wedge.Opacity = 1;
                trail.Opacity = 1;
                wedge.RenderTransform = null;
                trail.RenderTransform = null;
            };
            board.Begin();
            _services.DiagnosticTrace?.Invoke("consoles: the added card's celebration started");
        }

        // After layout (Low), so it plays in a frame the card is drawn in.
        void Queue() => card.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Begin);

        if (card.IsLoaded)
        {
            Queue();
            return;
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            card.Loaded -= OnLoaded;
            Queue();
        }

        card.Loaded += OnLoaded;
    }

    // Consumed once: Refresh runs again on return from a stream, and a repeating launch argument would loop.
    private bool _launchConsumed;

    /// <summary>
    /// Acts on <c>--play</c> or <c>--play-last</c> if this launch carried one. Run from here because the
    /// argument names a console and this is where the paired list first exists. No match falls through to
    /// the list.
    /// </summary>
    private void TryLaunchDirectly(List<ConsoleCardViewModel> consoles)
    {
        if (_launchConsumed || consoles.Count == 0)
        {
            return;
        }

        _launchConsumed = true;

        ConsoleCardViewModel? target = App.Launch.Action switch
        {
            LaunchAction.Play => consoles.FirstOrDefault(
                c => App.Launch.Matches(c.Console.DisplayName, c.Console.Id)),

            // The stamp is written on the attempt, not on a successful stream.
            LaunchAction.PlayLast => consoles
                .Where(c => c.Console.LastConnectedUtc is not null)
                .OrderByDescending(c => c.Console.LastConnectedUtc)
                .FirstOrDefault(),

            _ => null,
        };

        if (target is null)
        {
            return;
        }

        // Enqueued, not called: a navigation from a page that is still loading is dropped.
        DispatcherQueue.TryEnqueue(() => Connect(target));
    }

    // ---- responsive columns ----------------------------------------------------------------------

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyCardLayout(GridTileCount());

    /// <summary>
    /// The tiles the layout is chosen for: the player's consoles plus the suggestions. One console and one
    /// suggestion is a grid of two, not a hero.
    /// </summary>
    private int GridTileCount()
    {
        int paired = _items.OfType<ConsoleCardViewModel>().Count();
        return paired == 0 ? 0 : paired + _suggestions.Count;
    }

    // Windows' text size, read once, as the rest of the app does (see App.ScaleSettingsWrapToTextSize).
    private static readonly double TextScale = new Windows.UI.ViewManagement.UISettings().TextScaleFactor;

    /// <summary>
    /// Sizes the grid's cells and caps its columns from <see cref="CardMetrics"/>, and returns the layout.
    /// </summary>
    private CardLayout ApplyCardLayout(int consoleCount)
    {
        CardLayout layout = CardMetrics.For(
            ActualWidth, consoleCount, TextScale, (double)Application.Current.Resources["RipcordPageColumnWidth"]);
        _layout = layout;

        foreach (ConsoleCardViewModel card in _items.OfType<ConsoleCardViewModel>())
        {
            card.Density = layout.Density;
            card.Geometry = layout.Geometry;
        }

        SizePanel();

        // A hero card is centred in the column; anything denser reads from the column's top-left.
        bool hero = layout.Density == CardDensity.Hero;
        ConsoleGrid.HorizontalAlignment = hero ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        ConsoleGrid.VerticalAlignment = hero ? VerticalAlignment.Center : VerticalAlignment.Stretch;

        // The hero sits above the geometric middle: a tenth of the page's height as bottom margin.
        ConsoleGrid.Margin = hero ? new Thickness(0, 0, 0, Math.Round(ActualHeight * 0.1)) : new Thickness(0);

        return layout;
    }

    /// <summary>
    /// Pushes the current cell size onto the wrapping panel, if it exists. <c>ItemsPanelRoot</c> is null until
    /// the first measure pass, so this is called again from container preparation. Writes only changed values:
    /// assigning these invalidates layout, and this runs inside a layout pass.
    /// </summary>
    private void SizePanel()
    {
        if (ConsoleGrid.ItemsPanelRoot is not ItemsWrapGrid panel)
        {
            return;
        }

        if (panel.ItemWidth != _layout.CellWidth)
        {
            panel.ItemWidth = _layout.CellWidth;
        }

        if (panel.ItemHeight != _layout.CellHeight)
        {
            panel.ItemHeight = _layout.CellHeight;
        }

        if (panel.MaximumRowsOrColumns != _layout.MaxColumns)
        {
            panel.MaximumRowsOrColumns = _layout.MaxColumns;
        }
    }

    /// <summary>
    /// The network changed: re-runs the reachability check and the scan for suggestions, so focus and the
    /// cards stay put. Raised
    /// several times per switch on a pool thread, so the check waits for the changes to stop.
    /// </summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_networkSettle is null)
        {
            _networkSettle = DispatcherQueue.CreateTimer();
            _networkSettle.Interval = TimeSpan.FromSeconds(3);
            _networkSettle.IsRepeating = false;
            _networkSettle.Tick += (_, _) =>
            {
                RecheckReachability();
                _ = RescanNetworkSuggestionsAsync();
            };
        }

        _networkSettle.Stop();
        _networkSettle.Start();
    });

    private void RecheckReachability()
    {
        List<ConsoleCardViewModel> cards = _items.OfType<ConsoleCardViewModel>().ToList();
        if (cards.Count == 0)
        {
            return;
        }

        CancelProbes();
        _probeCts = new CancellationTokenSource();
        _ = _reachability.RefreshAsync(cards, restRequestedId: null, _probeCts.Token);
    }

    private void CancelProbes()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
    }

    // ----------------------------------------------------------------------------------------------------
    // Actions
    // ----------------------------------------------------------------------------------------------------

    private void OnAddConsoleClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(AddConsolePage));

    /// <summary>The whole card is the action: a console connects, the add tile opens the add flow.</summary>
    private void OnConsoleCardClick(object sender, ItemClickEventArgs e)
    {
        switch (e.ClickedItem)
        {
            case AddConsolePlaceholder:
                Frame.Navigate(typeof(AddConsolePage));
                break;
            case ConsoleCardViewModel item:
                Connect(item);
                break;
            case SuggestedConsoleViewModel suggestion:
                suggestion.Add();
                break;
        }
    }

    private void Connect(ConsoleCardViewModel item)
    {
        // Stamped on the attempt, not on a successful stream: a recency hint, not a record of sessions.
        // Through Update, not Upsert: the card's copy is stale, and written whole it would put back a
        // credential a session has rolled forward since.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var stamped = item.Console with { LastConnectedUtc = now };
        _store.Update(item.Console.Id, stored => stored with { LastConnectedUtc = now });
        item.Update(stamped);

        PrepareConnectAnimation(item);

        // The stream is a window-level layer above the navigation chrome, not a page; see MainWindow.ShowStream.
        _services.Shell.ShowStream(stamped);
    }

    /// <summary>
    /// Hands the card's mark to the stream page as a connected animation. Best-effort: navigation happens
    /// without it if the container is not realised or the other page does not pick it up.
    /// </summary>
    private void PrepareConnectAnimation(ConsoleCardViewModel item)
    {
        if (!AppMotion.Enabled)
        {
            return;
        }

        try
        {
            // The mark inside the container, not the whole card: the stream page lands it on its own mark.
            UIElement? source = ConsoleGrid.ContainerFromItem(item) is GridViewItem container
                ? FindMark(container)
                : null;

            if (source is not null)
            {
                ConnectedAnimationService.GetForCurrentView()
                    .PrepareToAnimate(AppMotion.ConnectAnimationKey, source);
            }
        }
        catch (Exception)
        {
            // Decorative; never block the connect.
        }
    }

    private static FamilyMark? FindMark(DependencyObject root)
    {
        if (root is FamilyMark mark)
        {
            return mark;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindMark(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Writes a desktop shortcut that launches into this console, and reports whether it worked.</summary>
    private void CreateShortcut(ConsoleCardViewModel item)
    {
        string? path = PlayShortcut.WriteToDesktop(item.Console.DisplayName);

        ShortcutBar.Message = path is null ? ConsoleCardCopy.ShortcutFailed : ConsoleCardCopy.ShortcutMade;
        ShortcutBar.Severity = path is null
            ? InfoBarSeverity.Warning
            : InfoBarSeverity.Success;
        ShortcutBar.IsOpen = true;
    }

    /// <summary>
    /// The card's secondary actions, shared by the overflow button and the right-click / menu-key path.
    /// </summary>
    private MenuFlyout BuildConsoleFlyout(ConsoleCardViewModel item)
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };

        // A flyout is not an element, so its accessible name goes on the presenter it opens as.
        var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(
            Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty,
            ConsoleCardCopy.MenuName(item.State.DisplayName)));
        flyout.MenuFlyoutPresenterStyle = presenterStyle;

        // Glyphs escaped, not pasted: a raw private-use codepoint is invisible in a diff.
        var rename = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuRename, Icon = new FontIcon { Glyph = "\uE8AC" } };
        rename.Click += async (_, _) => await RenameAsync(item);

        var details = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuDetails, Icon = new FontIcon { Glyph = "\uE946" } };
        details.Click += async (_, _) => await ShowDetailsAsync(item);

        var remove = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuRemove, Icon = new FontIcon { Glyph = "\uE74D" } };
        remove.Click += (_, _) => Remove(item);

        // The shortcut works without package identity, which a jump list needs and the zip build lacks.
        var shortcut = new MenuFlyoutItem
        {
            Text = ConsoleCardCopy.MenuShortcut,
            Icon = new FontIcon { Glyph = "" },
        };
        shortcut.Click += (_, _) => CreateShortcut(item);

        flyout.Items.Add(rename);
        flyout.Items.Add(details);
        flyout.Items.Add(shortcut);

        // Only on a card the account isn't linked to, where matching by name couldn't settle it.
        if (ConsoleLinking.CanLink(item.Console))
        {
            var link = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuLink, Icon = new FontIcon { Glyph = "\uE71B" } };
            link.Click += async (_, _) => await LinkAsync(item);
            flyout.Items.Add(link);
        }
        // IsTabStop=false, or directional focus stops on the separator.
        flyout.Items.Add(new MenuFlyoutSeparator { IsTabStop = false });
        flyout.Items.Add(remove);

        return flyout;
    }

    private void OnConsoleOverflowClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConsoleCardViewModel item } button)
        {
            BuildConsoleFlyout(item).ShowAt(button);
        }
    }

    /// <summary>Right-click, the keyboard menu key and the pad's menu button all arrive here.</summary>
    private void OnCardContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ConsoleCardViewModel item } element)
        {
            return;
        }

        MenuFlyout flyout = BuildConsoleFlyout(item);

        // Only a pointer supplies a position; from the keyboard or a pad the menu hangs off the card.
        if (args.TryGetPosition(element, out Windows.Foundation.Point point))
        {
            flyout.ShowAt(element, new FlyoutShowOptions { Position = point });
        }
        else
        {
            flyout.ShowAt(element);
        }

        args.Handled = true;
    }

    // The card's hover cue, held as a flag on the item; see ConsoleCardViewModel.IsHighlighted.
    private void OnCardHighlight(object sender, PointerRoutedEventArgs e) => SetHighlight(sender, true);

    private void OnCardUnhighlight(object sender, PointerRoutedEventArgs e) => SetHighlight(sender, false);

    /// <summary>The pointer wash, and only the pointer. Focus is the container's ring.</summary>
    private static void SetHighlight(object sender, bool on)
    {
        if (sender is FrameworkElement { DataContext: ConsoleCardViewModel item })
        {
            item.IsHighlighted = on;

            // Reported separately for the card's wash and the wedge. Clearing on exit also clears a press left
            // by a pointer that left the card mid-press.
            item.IsPointerOver = on;
        }

        // The whole press, not just its flag, or the card stays at its pressed scale.
        if (!on)
        {
            SetPressed(sender, false);
        }
    }

    private void OnCardDown(object sender, PointerRoutedEventArgs e)
    {
        SetPressed(sender, true);
        _pressedCard = sender as FrameworkElement;
    }

    /// <summary>The card a press is in progress on, so the page can end it (EndPress).</summary>
    private FrameworkElement? _pressedCard;

    /// <summary>
    /// Ends the press in progress, from the page. A pressed card's GridViewItem captures the pointer, so the
    /// release, capture-lost and exit go to the container, not the card's Border where the handlers sit.
    /// </summary>
    private void EndPress()
    {
        if (_pressedCard is { } card)
        {
            _pressedCard = null;
            SetPressed(card, false);
        }
    }

    /// <summary>
    /// Release, cancel and capture-lost all end a press. A press that becomes a scroll or is interrupted by a
    /// flyout never raises Released.
    /// </summary>
    private void OnCardUp(object sender, PointerRoutedEventArgs e) => EndPress();

    /// <summary>How far a pressed card settles.</summary>
    private const double PressScaleFactor = 0.985;

    private static void SetPressed(object sender, bool down)
    {
        if (sender is not FrameworkElement { DataContext: ConsoleCardViewModel item } element)
        {
            return;
        }

        item.IsPressed = down;

        // The scale is a WinUI transform, so it lives here. Skipped when motion is off.
        if (!AppMotion.Enabled || element.FindName("PressScale") is not ScaleTransform scale)
        {
            return;
        }

        double target = down ? PressScaleFactor : 1.0;
        scale.ScaleX = target;
        scale.ScaleY = target;
    }

    /// <summary>
    /// Wires each realized container. The <see cref="GridViewItem"/> takes focus, not the template's Border
    /// inside it, so the context menu must hang on the container for the pad's North button to find it.
    /// Containers are recycled, so the flyout is reassigned on every pass.
    /// </summary>
    private void OnPrepareConsoleContainer(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is not GridViewItem container)
        {
            return;
        }

        // The first moment the wrapping panel is guaranteed to exist. See SizePanel.
        SizePanel();

        if (args.Item is SuggestedConsoleViewModel suggestion)
        {
            // A suggestion's one secondary action, where a card keeps its own: the context menu.
            var notNow = new MenuFlyoutItem { Text = suggestion.State.NotNowLabel };
            notNow.Click += (_, _) => suggestion.NotNow();
            container.ContextFlyout = new MenuFlyout { Items = { notNow } };
            return;
        }

        if (args.Item is not ConsoleCardViewModel item)
        {
            // The add tile has no per-console actions.
            container.ContextFlyout = null;
            return;
        }

        // Just added, from a suggestion or the add page: this card takes focus, so the next press plays it.
        if (_focusConsoleId is { } focusId && string.Equals(item.Console.Id, focusId, StringComparison.OrdinalIgnoreCase))
        {
            _focusConsoleId = null;
            _heroFocusTaken = true;
            _ = container.Focus(FocusState.Programmatic);
        }

        // The hover wash fades rather than switches, as Windows' own controls' hover does. Off with motion off.
        if ((args.ItemContainer.ContentTemplateRoot as FrameworkElement)?.FindName("HoverWash") is Microsoft.UI.Xaml.Shapes.Rectangle wash)
        {
            wash.OpacityTransition = AppMotion.Enabled
                ? new ScalarTransition { Duration = AppMotion.Duration("RipcordDurationStateChange") }
                : null;
        }

        // No focus handlers: hover is a wash, focus is the container's ring. See ConsoleCardViewModel.IsHighlighted.
        container.ContextFlyout = BuildConsoleFlyout(item);

        // At hero density the first card takes focus as its container is realised: the GridView realises its
        // items after the page's Loaded, so InitialFocus would land on nothing. Not in a dense grid, where
        // focusing the GridView restores the item it last had.
        if (item.Density == CardDensity.Hero && args.ItemIndex == 0 && !_heroFocusTaken)
        {
            _heroFocusTaken = true;
            _ = container.Focus(FocusState.Programmatic);
        }
    }

    private async Task RenameAsync(ConsoleCardViewModel item)
    {
        var box = new TextBox
        {
            Text = item.State.DisplayName,
            SelectionStart = 0,
            SelectionLength = item.State.DisplayName.Length,
            PlaceholderText = item.Console.ReportedName ?? item.Console.Name,
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ConsoleCardCopy.RenameTitle,
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 320,
                Children =
                {
                    new TextBlock
                    {
                        Text = ConsoleCardCopy.RenameExplanation,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    box,
                    new TextBlock
                    {
                        Text = ConsoleCardCopy.RenameHint,
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
            PrimaryButtonText = ConsoleCardCopy.RenameSave,
            CloseButtonText = ConsoleCardCopy.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };

        try
        {
            if (await ModalHost.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                return;
            }

            string entered = box.Text.Trim();
            string? nickname = entered.Length == 0 ? null : entered;
            var updated = item.Console with { Nickname = nickname };
            _store.Update(item.Console.Id, stored => stored with { Nickname = nickname });
            item.Update(updated);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync(ConsoleCardCopy.RenameFailed, PlainWithReason(ex));
        }
    }

    /// <summary>
    /// Link to your account (docs/console-flow.md, step 4, change 5): picks which of the account's consoles
    /// this card is. Data only; nothing is paired again. The refresh afterwards updates the card and drops
    /// the suggestion the account entry was showing.
    /// </summary>
    private async Task LinkAsync(ConsoleCardViewModel item)
    {
        ConsoleLinkChoices offer;
        try
        {
            offer = await _services.LinkChoicesAsync(item.Console, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync(ConsoleCardCopy.LinkFailed, PlainWithReason(ex));
            return;
        }

        var panel = new StackPanel { Spacing = 12, MinWidth = 320 };
        panel.Children.Add(new TextBlock
        {
            Text = offer.Problem ?? ConsoleCardCopy.LinkExplanation,
            TextWrapping = TextWrapping.Wrap,
        });

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 280 };
        foreach (CloudConsole choice in offer.Choices)
        {
            list.Items.Add(new ListViewItem { Content = choice.Name, Tag = choice });
        }

        if (offer.Choices.Count > 0)
        {
            panel.Children.Add(list);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ConsoleCardCopy.LinkTitle,
            Content = panel,
            CloseButtonText = offer.Choices.Count > 0 ? ConsoleCardCopy.Cancel : ConsoleCardCopy.Ok,
            DefaultButton = ContentDialogButton.Primary,
        };

        if (offer.Choices.Count > 0)
        {
            dialog.PrimaryButtonText = ConsoleCardCopy.LinkSave;
            dialog.IsPrimaryButtonEnabled = false;
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is not null;
        }
        else if (offer.NeedsSignIn)
        {
            dialog.PrimaryButtonText = ConsoleCardCopy.OpenSettings;
        }

        try
        {
            ContentDialogResult pressed = await ModalHost.ShowAsync(dialog);
            if (pressed == ContentDialogResult.Primary && offer.NeedsSignIn)
            {
                _services.Shell.ShowSettings(SettingsDestination.Account);
                return;
            }

            if (pressed != ContentDialogResult.Primary
                || list.SelectedItem is not ListViewItem { Tag: CloudConsole chosen })
            {
                return;
            }

            if (_services.LinkConsole(item.Console, chosen) is null)
            {
                await ShowErrorAsync(ConsoleCardCopy.LinkFailed, ConsoleCardCopy.LinkTaken);
                return;
            }

            Refresh();
            ShortcutBar.Message = ConsoleLinking.Linked(chosen);
            ShortcutBar.Severity = InfoBarSeverity.Success;
            ShortcutBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            await ShowErrorAsync(ConsoleCardCopy.LinkFailed, PlainWithReason(ex));
        }
    }

    private async Task ShowDetailsAsync(ConsoleCardViewModel item)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };

        // Which rows exist is decided and tested in the presentation layer.
        foreach (ConsoleDetail detail in ConsoleCardCopy.Details(item))
        {
            AddDetail(panel, detail.Label, detail.Value);
        }

        try
        {
            await ModalHost.ShowAsync(new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = item.State.DisplayName,
                Content = panel,
                CloseButtonText = ConsoleCardCopy.DetailsClose,
            });
        }
        catch (Exception)
        {
            // Another dialog is already open.
        }
    }

    private static void AddDetail(StackPanel panel, string label, string value)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var name = new TextBlock
        {
            Text = label,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        var text = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        Grid.SetColumn(text, 1);

        row.Children.Add(name);
        row.Children.Add(text);
        panel.Children.Add(row);
    }

    /// <summary>
    /// Removes the console now and offers Undo, with no confirmation (docs/console-flow.md, "Removing is
    /// undoable"). Undo puts back the whole record, credential included.
    /// </summary>
    private void Remove(ConsoleCardViewModel item)
    {
        ConsoleRemoval removal;
        try
        {
            removal = _services.RemoveConsole(item.Console);
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync(ConsoleCardCopy.RemoveFailed, PlainWithReason(ex));
            return;
        }

        Refresh();

        var undo = new Button { Content = ConsoleRemoval.UndoLabel };
        undo.Click += (_, _) => UndoRemove(removal);
        RemovedBar.Message = removal.Message;
        RemovedBar.ActionButton = undo;
        RemovedBar.IsOpen = true;

        if (_removedTimer is null)
        {
            _removedTimer = DispatcherQueue.CreateTimer();
            _removedTimer.Interval = UndoOfferedFor;
            _removedTimer.Tick += OnUndoOfferExpired;
        }

        _removedTimer.Stop();
        _removedTimer.Start();
    }

    private void UndoRemove(ConsoleRemoval removal)
    {
        if (removal.Undo())
        {
            // Back where it was, with focus on it, so the press after Undo plays it.
            _focusConsoleId = removal.Console.Id;
            Refresh();
        }

        RemovedBar.IsOpen = false;
    }

    /// <summary>Withdraw Undo, unless focus is on the bar: somebody reaching for the button keeps it.</summary>
    private void OnUndoOfferExpired(DispatcherQueueTimer timer, object args)
    {
        if (XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused
            && IsInside(focused, RemovedBar))
        {
            return;
        }

        timer.Stop();
        RemovedBar.IsOpen = false;
    }

    private void OnRemovedBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _removedTimer?.Stop();
    }

    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? at = element; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (ReferenceEquals(at, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The plain sentence, then the raw reason on its own line for a bug report.</summary>
    private static string PlainWithReason(Exception ex) => $"{Strings.Console_ChangeNotSaved}\n\n{ex.Message}";

    private async Task ShowErrorAsync(string title, string message)
    {
        try
        {
            await ModalHost.ShowAsync(new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = message,
                CloseButtonText = ConsoleCardCopy.Ok,
            });
        }
        catch (Exception)
        {
            // Another dialog is already open.
        }
    }
}
