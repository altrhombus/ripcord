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
    /// Whatever this page currently says is the point of it. Open the window, press A, playing.
    ///
    /// <para>
    /// The grid, not a specific container: focusing a <see cref="GridView"/> hands focus to its own first (or
    /// last-focused) item, which survives the list being rebuilt underneath. The one-console case is a
    /// hero-sized cell in the same grid, so it is covered too.
    /// </para>
    ///
    /// <para>
    /// With nothing paired it is null and the shell falls back to tree order: an empty install has no console
    /// to offer and the add button is genuinely the point.
    /// </para>
    /// </summary>
    public Control? InitialFocus
        => ConsoleGrid.Visibility == Visibility.Visible ? ConsoleGrid : null;

    private readonly RipcordAppServices _services;
    private readonly IPairedConsoleStore _store;

    // Fills in each card's live reachability, and watches a rest-requested console settle. The probing policy —
    // concurrency, the rest-settle budget, what a transient non-answer means mid-transition — lives in the
    // monitor, where it is unit-tested; this page only decides when to ask.
    private readonly ConsoleReachabilityMonitor _reachability;

    /// <summary>
    /// The grid's items: every paired console, then the add tile. Observable so a rename, a removal or a
    /// newly paired console updates the card in place and animates, instead of the whole list being replaced
    /// underneath the user.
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

    /// <summary>
    /// How long Undo stays on offer: long enough to read the line and reach the button with a pad. Held open
    /// while focus is on it.
    /// </summary>
    private static readonly TimeSpan UndoOfferedFor = TimeSpan.FromSeconds(12);

    // Cancels the in-flight status probes when the list is rebuilt or the page goes away, so a probe cannot
    // resolve onto a row that has since been replaced.
    private CancellationTokenSource? _probeCts;

    // The console (by host) we asked to rest as we left the last session, so the next Refresh shows it
    // "Going to sleep…" and watches it settle. Null when the last disconnect did not request rest.
    private string? _restRequestedHost;

    // Guards the hero's focus-on-load against firing again when containers are recycled - a scroll or a
    // refresh re-realises them, and pulling focus back to the card mid-interaction would be worse than never
    // giving it. Reset by Refresh, which is the only place the layout can change underneath it.
    private bool _heroFocusTaken;

    // The layout the cards were last composed for, so container preparation can size the panel without
    // recomputing it from a width that may have moved since.
    private CardLayout _layout;

    public ConsolesPage()
    {
        // Resolved BEFORE InitializeComponent, so compiled bindings evaluate against live objects on their first
        // pass rather than against fields that are still null.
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
            // Native, so off the UI thread, as the About page asks it.
            installed = await Task.Run(Ripcord.Input.GameInputControllerSource.IsRuntimeAvailable);
        }
        catch (Exception)
        {
            return;   // unknown says nothing
        }

        GameInputBar.IsOpen = !installed;
    }

    private void OnGameInputBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        // Closed by the person, not by the page: remembered, so it doesn't come back on every start.
        if (args.Reason == InfoBarCloseReason.CloseButton)
        {
            _services.Settings.Save(_services.Settings.Current with { GameInputNoticeClosed = true });
        }
    }

    /// <summary>
    /// Called by the window when a stream closes and this page becomes visible again. The page's own
    /// <c>Loaded</c> fires once, so returning from a stream re-probes from here; it also carries the
    /// rest-on-disconnect intent so the just-left console can be shown transitioning to rest.
    /// </summary>
    public void OnReturnedFromStream(string? consoleHost, bool restRequested)
    {
        _restRequestedHost = restRequested ? consoleHost : null;
        Refresh();
    }

    /// <summary>
    /// Rebuild the page for whatever is actually paired.
    ///
    /// <para>
    /// Two surfaces. Nothing paired → the first-run explanation. Anything else → the grid, at whatever density
    /// <see cref="CardMetrics"/> returns for the viewport and the count. The one-console "hero" is that grid
    /// holding a single hero-sized cell.
    /// </para>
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

        // The ghost tile belongs in the collection only when the grid is dense enough for it to read as "one
        // more of these". Beside a single hero-sized card it would look like half the page's purpose, so that
        // layout offers the quiet link below instead.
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

        // Kept in step with whatever is paired. Fire-and-forget because nothing on this page waits on it and
        // a jump list that failed to rebuild is not worth a word to anyone - see PlayJumpList.
        _ = PlayJumpList.RefreshAsync(consoles.Select(c => c.Console).ToList());

        if (consoles.Count > 0)
        {
            // Consume the rest intent for this pass only; a later plain Refresh must not re-arm the watch.
            string? restHost = _restRequestedHost;
            _restRequestedHost = null;

            _probeCts = new CancellationTokenSource();
            _ = _reachability.RefreshAsync(consoles, restHost, _probeCts.Token);
        }
    }

    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Ask which consoles on the account, and on this network, aren't added yet, and offer them. Never an error:
    /// no account, a failed ask or nothing to suggest all mean the page simply has no suggestions. The account's
    /// come first, as they answer; this network's after its short scan.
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
            // It may need a code, so Add opens the add page at its link step rather than pairing on the tile.
            SuggestedConsoleViewModel suggestion = _services.CreateNetworkSuggestion(console);
            suggestion.PairOnAddPage += chosen => Frame.Navigate(typeof(AddConsolePage), chosen);
            suggestion.Dismissed += () => RemoveSuggestion(suggestion);
            _suggestions.Add(suggestion);
        }

        PlaceSuggestions();
    }

    /// <summary>
    /// Put the suggestions on the page: rows on the empty list, or tiles in the grid ahead of the add tile. A
    /// suggestion turns the one-console hero into a grid (<see cref="GridTileCount"/>), and dismissing the last one
    /// turns it back.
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
    /// Give <paramref name="consoleId"/>'s card focus as it appears, so the next press plays it: the console the add
    /// page just added, or the one an "Added" row there led to (docs/console-flow.md, step 3).
    /// </summary>
    public void FocusConsoleWhenShown(string consoleId) => _focusConsoleId = consoleId;

    /// <summary>
    /// A suggestion became a console: rebuild the list so it is a card like the others, and give that card focus,
    /// so the next press plays it.
    /// </summary>
    private void OnSuggestionAdded(PairedConsole paired)
    {
        _focusConsoleId = paired.Id;
        Refresh();
        CelebrateWhenSettled(paired.Id, triesLeft: 10);
    }

    /// <summary>
    /// Find the new card once the list has settled and celebrate on it. Not from the container being prepared:
    /// the list is rebuilt and its suggestions placed again right after, and the grid can hand that first
    /// container to another item in between, so the animation played on something else or on nothing (seen on
    /// hardware twice). Asked again a frame later, a few times, while the card isn't realised yet.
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
    /// The pairing celebration, on the card (design.md, "The celebration"; console-flow.md, step 1): a suggestion's
    /// Add has no "Paired." step of its own, so the card it became assembles as the mark does there, its wedge and
    /// then its trail. Only for that: the add page has already celebrated, and an "Added" row only leads to a card.
    /// Fire-and-forget, as all motion is, and nothing at all with Windows' animation effects off.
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

        // Started once the card is on screen: a storyboard begun on an element that isn't loaded completes at once
        // and silently. Nothing is hidden ahead of that, because containers are recycled, and a card whose Loaded
        // never came would keep an invisible Play wedge.
        void Begin()
        {
            // Paced as an entrance, not a state change, and after the card's own: the grid brings the rebuilt card
            // in with its item transition, and a wedge assembling at the same moment, in 0.15 s, was swamped by it
            // and never seen (hardware, twice, with the trace showing it ran). Both parts are hidden from the start
            // (Enter holds them at 0 until their turn), the card lands, then the wedge, then the trail.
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

            // Settled as plain values when it ends, not held by the storyboard, so a recycled container keeps a
            // visible wedge whatever becomes of the animation.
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

        // After layout too (Low), so the first frame it plays in is one the card is drawn in.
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

    // Consumed once. Coming back from a stream runs Refresh again, and a launch argument that fired every
    // time would trap the player in a loop they cannot leave without killing the process.
    private bool _launchConsumed;

    /// <summary>
    /// Act on <c>--play</c> or <c>--play-last</c>, if this launch carried one.
    ///
    /// <para>
    /// From here rather than from startup because this is the first moment the paired-console list exists,
    /// and the argument names a console rather than an address. A name that matches nothing falls through to
    /// the list, which is the honest outcome: the shortcut is stale, and showing every console is what the
    /// person was reaching for anyway.
    /// </para>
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

            // Most recently reached for, which is what "last" means to the person who typed it - the stamp
            // is written on the attempt, not on a successful stream.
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

        // Enqueued rather than called. Refresh runs from the page's Loaded, and navigating away from a page
        // that is still loading leaves the frame in a state where the navigation is dropped - the console
        // was stamped as played and nothing happened, which is the worst of both. By the time the queue
        // drains the page has finished loading and the navigation takes.
        DispatcherQueue.TryEnqueue(() => Connect(target));
    }

    // ---- responsive columns ----------------------------------------------------------------------

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyCardLayout(GridTileCount());

    /// <summary>
    /// The tiles the layout is chosen for: the player's consoles, and the suggestions beside them. A suggestion
    /// counts, so one console and one suggestion is a grid of two, not a hero with a footnote: with something
    /// else to add, the page is a choice again.
    /// </summary>
    private int GridTileCount()
    {
        int paired = _items.OfType<ConsoleCardViewModel>().Count();
        return paired == 0 ? 0 : paired + _suggestions.Count;
    }

    // Windows' text size, read once: the page is built fresh on each visit, and the rest of the app reads it at
    // start-up too (see App.ScaleSettingsWrapToTextSize).
    private static readonly double TextScale = new Windows.UI.ViewManagement.UISettings().TextScaleFactor;

    /// <summary>
    /// Size the grid's cells and cap its columns, from <see cref="CardMetrics"/>.
    ///
    /// <para>
    /// Breakpoints, cell sizes and the column cap live in <c>CardMetrics</c>, which is pure and has tests; this
    /// method hands it a width and applies the answer.
    /// </para>
    ///
    /// <para>
    /// Returns the layout so the caller can also ask it about the add tile, rather than computing it twice.
    /// </para>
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

        // A single hero-sized card is the page, centred in the column; anything denser is a list and reads from the
        // column's top-left, under the title.
        bool hero = layout.Density == CardDensity.Hero;
        ConsoleGrid.HorizontalAlignment = hero ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        ConsoleGrid.VerticalAlignment = hero ? VerticalAlignment.Center : VerticalAlignment.Stretch;

        // The hero sits a little above the middle of the space it is centred in: the eye's centre of a page is
        // above its geometric one, and dead centre read as sinking. A tenth of the page's height, given back at
        // the bottom so the block rises by half that.
        ConsoleGrid.Margin = hero ? new Thickness(0, 0, 0, Math.Round(ActualHeight * 0.1)) : new Thickness(0);

        return layout;
    }

    /// <summary>
    /// Push the current cell size onto the wrapping panel, if it exists.
    ///
    /// <para>
    /// <c>ItemsPanelRoot</c> is null while the page is loading and still null in the grid's own <c>Loaded</c>:
    /// it is materialised from the <c>ItemsPanelTemplate</c> during the first measure pass. Setting the size
    /// before then goes nowhere and leaves the markup's own <c>ItemWidth</c> standing, which puts a
    /// hero-density CARD inside a grid-density CELL and wraps the console's name to one letter per line.
    /// </para>
    ///
    /// <para>
    /// So it is called again from container preparation, which cannot run before the panel exists. Guarded
    /// against writing values that already match, because assigning these invalidates layout and this is
    /// reached from inside a layout pass.
    /// </para>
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
    /// The network changed under the page (home to a hotspot, or back): what each card says about where its
    /// console is was true of the old network, so ask again. Only the reachability check, not a rebuild, so
    /// focus and the cards stay put. Windows raises this several times for one switch, on a pool thread, and
    /// the new addresses take a moment to settle, so the check waits for the changes to stop.
    /// </summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_networkSettle is null)
        {
            _networkSettle = DispatcherQueue.CreateTimer();
            _networkSettle.Interval = TimeSpan.FromSeconds(3);
            _networkSettle.IsRepeating = false;
            _networkSettle.Tick += (_, _) => RecheckReachability();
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
        _ = _reachability.RefreshAsync(cards, restRequestedHost: null, _probeCts.Token);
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

    /// <summary>
    /// The whole card is the action. Which action depends on what the item is — a console connects, the ghost
    /// tile opens the add flow.
    /// </summary>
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
        // Remember when, so the card can say "played 2 hours ago" next time. Stamped on the attempt rather
        // than on a successful stream: this is a recency hint for ordering the user's attention, not a record
        // of sessions, and a failed connect is still the console they were last reaching for.
        // Stamped through Update, not Upsert: the card's copy dates from when the list was shown, and written
        // whole it would put back a credential a session has rolled forward since.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var stamped = item.Console with { LastConnectedUtc = now };
        _store.Update(item.Console.Id, stored => stored with { LastConnectedUtc = now });
        item.Update(stamped);

        PrepareConnectAnimation(item);

        // The stream is a window-level layer above the navigation chrome, not a page inside it — see
        // MainWindow.ShowStream. SessionPage then owns a SessionController for the whole lifecycle.
        _services.Shell.ShowStream(stamped);
    }

    /// <summary>
    /// Hand the card off to the stream page, so starting a session carries the eye across instead of cutting
    /// to black. Best-effort in every direction: if the container is not realised, or the animation is not
    /// picked up by the other page, navigation happens without it.
    /// </summary>
    private void PrepareConnectAnimation(ConsoleCardViewModel item)
    {
        if (!AppMotion.Enabled)
        {
            return;
        }

        try
        {
            // Always the container: every card is a GridViewItem, the hero included.
            //
            // The card's mark, not the card: the stream page lands it on its own mark, top left. A whole card
            // stretched over the window is, in Light, a white screen.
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
            // Purely decorative — never let it stand between the user and their game.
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

    /// <summary>
    /// Write a desktop shortcut that launches straight into this console, and say whether it worked.
    ///
    /// <para>
    /// Told rather than assumed: the desktop can be redirected somewhere read-only or onto a share that is
    /// not there, and a menu item that silently does nothing is worse than one that says it could not.
    /// </para>
    /// </summary>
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
    /// The card's secondary actions. Built here rather than in markup so the overflow button and the
    /// right-click / menu-key path share one definition \u2014 two copies would drift the moment either grew an
    /// entry.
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

        // Glyphs escaped rather than pasted: a private-use codepoint sitting raw in a C# string is invisible
        // in a diff and quietly mangled by anything that re-encodes the file.
        var rename = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuRename, Icon = new FontIcon { Glyph = "\uE8AC" } };
        rename.Click += async (_, _) => await RenameAsync(item);

        var details = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuDetails, Icon = new FontIcon { Glyph = "\uE946" } };
        details.Click += async (_, _) => await ShowDetailsAsync(item);

        var remove = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuRemove, Icon = new FontIcon { Glyph = "\uE74D" } };
        remove.Click += (_, _) => Remove(item);

        // The artefact somebody adds to Steam, to a handheld launcher, or pins to their taskbar. It is the
        // half of "launch at a console" that works without package identity - a jump list needs it and the
        // zip has none, and the zip is how most people will run this.
        var shortcut = new MenuFlyoutItem
        {
            Text = ConsoleCardCopy.MenuShortcut,
            Icon = new FontIcon { Glyph = "" },
        };
        shortcut.Click += (_, _) => CreateShortcut(item);

        flyout.Items.Add(rename);
        flyout.Items.Add(details);
        flyout.Items.Add(shortcut);

        // Only on a card the account isn't linked to: the case matching by name couldn't settle (two consoles of
        // one name, or one renamed since). Linked cards have nothing to choose.
        if (ConsoleLinking.CanLink(item.Console))
        {
            var link = new MenuFlyoutItem { Text = ConsoleCardCopy.MenuLink, Icon = new FontIcon { Glyph = "\uE71B" } };
            link.Click += async (_, _) => await LinkAsync(item);
            flyout.Items.Add(link);
        }
        // IsTabStop=false, or directional focus stops on it: a separator is decoration and activating it does
        // nothing, so a pad user gets a dead step between Details and Remove.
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

    /// <summary>
    /// Right-click, the keyboard menu key and the pad's menu button all arrive here, so reaching the overflow
    /// does not require aiming a pointer at a 32-pixel button.
    /// </summary>
    private void OnCardContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ConsoleCardViewModel item } element)
        {
            return;
        }

        MenuFlyout flyout = BuildConsoleFlyout(item);

        // A context request carries a point only when a pointer raised it. From the keyboard or a pad it does
        // not, and the menu should then hang off the card itself rather than the window's origin.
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

    // The card's hover cue. Held as a flag on the item rather than by reaching into the template, so it
    // survives the markup being rearranged \u2014 see ConsoleCardViewModel.IsHighlighted.
    private void OnCardHighlight(object sender, PointerRoutedEventArgs e) => SetHighlight(sender, true);

    private void OnCardUnhighlight(object sender, PointerRoutedEventArgs e) => SetHighlight(sender, false);

    /// <summary>
    /// The pointer wash, and only the pointer. Focus is the container's ring - see the container style - and
    /// the two are deliberately different kinds of mark: one shared wash at two opacities leaves a pad user
    /// unable to tell where focus is.
    /// </summary>
    private static void SetHighlight(object sender, bool on)
    {
        if (sender is FrameworkElement { DataContext: ConsoleCardViewModel item })
        {
            item.IsHighlighted = on;

            // Reported twice, once for the card's wash and once for the wedge, so the two can be tuned apart.
            // Cleared on exit, which also clears any press left behind by a pointer that left the card mid-press.
            item.IsPointerOver = on;
        }

        // The whole press, not just its flag: clearing IsPressed alone left the card at its pressed scale.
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
    /// End the press in progress, from the page. Pressing a card lets its GridViewItem capture the pointer, and
    /// while it holds the capture the release, the capture-lost and the exit all go to that container, not the
    /// card's Border where the handlers sit. Pressing and dragging off the card before letting go would therefore
    /// leave it drawn pressed. The page sees every release and capture-lost, handled or not, so it ends the
    /// press whichever element got the event.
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
    /// Release, cancel, and capture-lost all end a press.
    ///
    /// <para>
    /// Capture-lost is the one that is easy to omit and the one that strands a card lit: a press that turns
    /// into a scroll or is interrupted by a flyout never raises Released, and the wedge would stay at its
    /// pressed strength until the pointer happened to leave.
    /// </para>
    /// </summary>
    private void OnCardUp(object sender, PointerRoutedEventArgs e) => EndPress();

    /// <summary>How far a pressed card settles. Small on purpose: felt rather than watched.</summary>
    private const double PressScaleFactor = 0.985;

    private static void SetPressed(object sender, bool down)
    {
        if (sender is not FrameworkElement { DataContext: ConsoleCardViewModel item } element)
        {
            return;
        }

        item.IsPressed = down;

        // The scale is the front end's alone - it is a WinUI transform, and the portable layer holds no UI
        // types. Skipped entirely when motion is off rather than run at zero duration, so a player who asked
        // Windows for less motion gets none rather than an instant jump.
        if (!AppMotion.Enabled || element.FindName("PressScale") is not ScaleTransform scale)
        {
            return;
        }

        double target = down ? PressScaleFactor : 1.0;
        scale.ScaleX = target;
        scale.ScaleY = target;
    }

    /// <summary>
    /// Wire each realized container, which is where focus actually lands.
    ///
    /// <para>
    /// <b>The container, not the card inside it.</b> A <see cref="GridView"/> focuses the
    /// <see cref="GridViewItem"/> that <em>wraps</em> the template, and routed events bubble upward, so the
    /// template's Border never learns that its ancestor was focused. Anything hung on the Border's focus fires
    /// only for the mouse, and a context menu attached there is invisible to a search that walks up from the
    /// focused element, so the pad's North button would find nothing.
    /// </para>
    ///
    /// <para>
    /// Containers are recycled, so both the flyout and the handlers are reassigned on every pass rather than
    /// set once, or a container arrives carrying the previous item's menu.
    /// </para>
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

        // No focus handlers: hover is a wash, focus is a ring. Lighting the wash on focus as well turns the
        // focused hero grey in light theme. The ring is the container's focus visual, and it is the only mark
        // focus makes. See ConsoleCardViewModel.IsHighlighted.
        container.ContextFlyout = BuildConsoleFlyout(item);

        // Open the window, press A, playing - the promise the one-console layout exists to keep.
        //
        // Done from here rather than from InitialFocus because at hero density the answer is a container that
        // does not exist yet when the shell asks: the GridView realises its items after the page's own Loaded,
        // so focusing the grid at that point lands on nothing and the first press goes nowhere. This fires as
        // the container is realised, which is the first moment there is something to focus.
        //
        // Only at hero density, and only the first card. In a dense grid the shell's own answer is correct -
        // focusing the GridView hands focus to whichever item it last had, which is what someone returning to
        // the page expects, and stealing that to the first card would undo it.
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
            await ShowErrorAsync(ConsoleCardCopy.RenameFailed, ex.Message);
        }
    }

    /// <summary>
    /// Link to your account (docs/console-flow.md, step 4, change 5): pick which of the account's consoles this
    /// card is. The data half of Link only; nothing is paired again. A refresh afterwards lets the card read
    /// Away when it is, and drops the suggestion the account entry was showing.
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
            await ShowErrorAsync(ConsoleCardCopy.LinkFailed, ex.Message);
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

        try
        {
            if (await ModalHost.ShowAsync(dialog) != ContentDialogResult.Primary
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
            await ShowErrorAsync(ConsoleCardCopy.LinkFailed, ex.Message);
        }
    }

    private async Task ShowDetailsAsync(ConsoleCardViewModel item)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };

        // Which rows exist is a decision about what the surface says - most of these facts are only known
        // for consoles paired since discovery started carrying them - so it is made in the presentation
        // layer and tested there. This loop is the whole of the page's part in it.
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
    /// Remove the console now, and offer Undo (docs/console-flow.md, "Removing is undoable"). No "Are you
    /// sure?": the player meant it, and a confirmation doesn't stop the mistake that matters. Undo puts back the
    /// whole record, credential and all, so nothing is lost by pressing it by mistake either.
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
            _ = ShowErrorAsync(ConsoleCardCopy.RemoveFailed, ex.Message);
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
            // Another dialog is already open; the original error is more important than reporting this.
        }
    }
}
