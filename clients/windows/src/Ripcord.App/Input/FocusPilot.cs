using Windows.Foundation;
using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Ripcord.Core.Input;
using Ripcord_App.Services;

namespace Ripcord_App.Input;

/// <summary>
/// Drives focus from navigation intents: where focus goes, what activating does, what the right stick
/// scrolls, and what North opens. It works on a visual tree, not a window, so it can be pointed at a dialog.
///
/// <para>
/// WinUI 3 desktop delivers no gamepad keys to <c>KeyDown</c>, so the pad is read elsewhere and both pad and
/// keyboard call WinUI's XY-focus engine with the same options. Never synthesize key events: they would
/// reach the console stream and text boxes.
/// </para>
/// </summary>
public sealed class FocusPilot(
    Func<FrameworkElement?> contentRoot,
    Action seedFocus,
    Func<Control, bool>? openTextEntry = null)
{
    public void MoveFocus(NavDirection direction)
    {
        var winrtDirection = direction switch
        {
            NavDirection.Up => FocusNavigationDirection.Up,
            NavDirection.Down => FocusNavigationDirection.Down,
            NavDirection.Left => FocusNavigationDirection.Left,
            NavDirection.Right => FocusNavigationDirection.Right,
            _ => FocusNavigationDirection.None,
        };

        if (winrtDirection == FocusNavigationDirection.None || DirectionalRoot() is not { } searchRoot)
        {
            return;
        }

        // Left/Right on a range control adjusts it, as the arrow keys do. Up/Down still moves focus.
        if ((direction == NavDirection.Left || direction == NavDirection.Right)
            && TryAdjustRange(searchRoot.XamlRoot, increase: direction == NavDirection.Right))
        {
            return;
        }

        // TryMoveFocus(direction) without a SearchRoot throws COMException 0x8000FFFF in a WinUI desktop app.
        var options = new FindNextElementOptions { SearchRoot = searchRoot };

        // WinUI's search first, ours only when it finds nothing. The engine can return nothing for an enabled,
        // focusable control directly in line; why it drops it is [X]. The fallback looks only in a straight
        // line, so pressing against the end of a row leaves focus where it is.
        //
        // A container is rejected too: under RectilinearDistance the engine returns the enclosing ScrollViewer,
        // which draws no focus visual.
        UIElement? engine = FocusManager.FindNextElement(winrtDirection, options) as UIElement;

        if (engine is not null && !IsStop(engine, FocusManager.GetFocusedElement(searchRoot.XamlRoot)))
        {
            engine = null;
        }

        // Up and Down go one row at a time. The engine ranks by alignment and can pass over a nearer row whose
        // controls sit at the other end; its answer stands only when it is in the nearest row. While the page
        // has a row in that direction, focus stays in the page, even when that row is scrolled out of sight.
        if (direction is NavDirection.Up or NavDirection.Down
            && NearestRowCandidate(searchRoot, direction) is { } row
            && (engine is null
                || RowGap(searchRoot, engine, direction) > row.Gap + RowTolerance
                || (row.InPage && !InFocusedPage(searchRoot, engine))))
        {
            engine = row.Control;
        }

        // Left and Right stay in the row while the row has something that way.
        if (direction is NavDirection.Left or NavDirection.Right
            && StraightLineCandidate(searchRoot, direction) is { } inRow
            && (engine is null || !SharesRow(searchRoot, engine)))
        {
            engine = inRow;
        }

        if ((engine ??StraightLineCandidate(searchRoot, direction)) is UIElement candidate)
        {
            // FocusState.Keyboard, never Programmatic: Programmatic draws no focus visual.
            candidate.Focus(FocusState.Keyboard);

            // Windows plays its focus sound only for its own navigation. Silent unless a pad is in use; see
            // MainWindow.UseNavigationSounds.
            ElementSoundPlayer.Play(ElementSoundKind.Focus);

            candidate.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = AppMotion.Enabled });
            RevealPageEdge(candidate);
            return;
        }

        // Nothing in that direction: focus stays put. With nothing focused at all, seed.
        object? focused = FocusManager.GetFocusedElement(searchRoot.XamlRoot);

        if (focused is null)
        {
            seedFocus();
            return;
        }

        if (FocusManager.GetFocusedElement(searchRoot.XamlRoot) is null)
        {
            seedFocus();
        }
    }

    /// <summary>
    /// The nearest focusable control in a straight line from the focused element: wholly beyond it in
    /// <paramref name="direction"/> and overlapping it across that axis. Null when there is none.
    /// </summary>
    private static UIElement? StraightLineCandidate(UIElement searchRoot, NavDirection direction)
    {
        if (FocusManager.GetFocusedElement(searchRoot.XamlRoot) is not UIElement focused
            || BoundsIn(focused, searchRoot) is not { } from)
        {
            return null;
        }

        UIElement? best = null;
        double bestDistance = double.MaxValue;

        foreach (Control control in FocusableControls(searchRoot))
        {
            if (control == focused || IsWithin(control, focused) || IsWithin(focused, control)
                || BoundsIn(control, searchRoot) is not { } to)
            {
                continue;
            }

            double distance = direction switch
            {
                NavDirection.Down when to.Top >= from.Bottom && Overlaps(from.Left, from.Right, to.Left, to.Right)
                    => to.Top - from.Bottom,
                NavDirection.Up when to.Bottom <= from.Top && Overlaps(from.Left, from.Right, to.Left, to.Right)
                    => from.Top - to.Bottom,
                NavDirection.Right when to.Left >= from.Right && Overlaps(from.Top, from.Bottom, to.Top, to.Bottom)
                    => to.Left - from.Right,
                NavDirection.Left when to.Right <= from.Left && Overlaps(from.Top, from.Bottom, to.Top, to.Bottom)
                    => from.Left - to.Right,
                _ => double.MaxValue,
            };

            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = control;
            }
        }

        return best;
    }

    private static bool Overlaps(double a0, double a1, double b0, double b1) => a0 < b1 && b0 < a1;

    /// <summary>Whether <paramref name="candidate"/> overlaps the focused element vertically: beside it, not above or below.</summary>
    private static bool SharesRow(UIElement searchRoot, UIElement candidate)
        => FocusManager.GetFocusedElement(searchRoot.XamlRoot) is UIElement focused
            && BoundsIn(focused, searchRoot) is { } from
            && BoundsIn(candidate, searchRoot) is { } to
            && Overlaps(from.Top, from.Bottom, to.Top, to.Bottom);

    /// <summary>How far apart two controls can sit vertically and still be one row.</summary>
    private const double RowTolerance = 12;

    /// <summary>
    /// The closest control wholly above or below the focused one, by vertical gap; within a row, the one nearest
    /// across. Unlike <see cref="StraightLineCandidate"/> it does not need the two to overlap.
    /// </summary>
    private static (Control Control, double Gap, bool InPage)? NearestRowCandidate(
        UIElement searchRoot, NavDirection direction)
    {
        if (FocusManager.GetFocusedElement(searchRoot.XamlRoot) is not UIElement focused
            || BoundsIn(focused, searchRoot) is not { } from)
        {
            return null;
        }

        // The page the focus is in first, and the rest of the window only when the page has nothing that way.
        if (NearestScrollViewer(focused) is { } page
            && NearestRow(searchRoot, page, focused, from, direction) is { } inPage)
        {
            return (inPage.Control, inPage.Gap, true);
        }

        return NearestRow(searchRoot, searchRoot, focused, from, direction) is { } anywhere
            ? (anywhere.Control, anywhere.Gap, false)
            : null;
    }

    /// <summary>Whether <paramref name="candidate"/> is in the same scrolling page as the focused element.</summary>
    private static bool InFocusedPage(UIElement searchRoot, UIElement candidate)
        => FocusManager.GetFocusedElement(searchRoot.XamlRoot) is UIElement focused
            && NearestScrollViewer(focused) is { } page
            && IsWithin(candidate, page);

    private static (Control Control, double Gap)? NearestRow(
        UIElement searchRoot, DependencyObject scope, UIElement focused, Rect from, NavDirection direction)
    {
        List<(Control Control, double Gap, double Across)> beyond = [];
        double nearest = double.MaxValue;

        foreach (Control control in FocusableControls(scope))
        {
            if (control == focused || IsWithin(control, focused) || IsWithin(focused, control)
                || BoundsIn(control, searchRoot) is not { } to
                || Gap(from, to, direction) is not { } gap)
            {
                continue;
            }

            double across = Math.Abs((to.Left + to.Right) / 2 - (from.Left + from.Right) / 2);
            beyond.Add((control, gap, across));
            nearest = Math.Min(nearest, gap);
        }

        (Control Control, double Gap)? best = null;
        double bestAcross = double.MaxValue;

        foreach ((Control control, double gap, double across) in beyond)
        {
            if (gap <= nearest + RowTolerance && across < bestAcross)
            {
                bestAcross = across;
                best = (control, gap);
            }
        }

        return best;
    }

    /// <summary>The vertical gap from the focused element to <paramref name="candidate"/>, for comparing rows.</summary>
    private static double RowGap(UIElement searchRoot, UIElement candidate, NavDirection direction)
        => FocusManager.GetFocusedElement(searchRoot.XamlRoot) is UIElement focused
            && BoundsIn(focused, searchRoot) is { } from
            && BoundsIn(candidate, searchRoot) is { } to
            && Gap(from, to, direction) is { } gap
                ? gap
                : double.MaxValue;

    /// <summary>
    /// How far <paramref name="to"/> lies beyond <paramref name="from"/> going up or down, or null when it is not
    /// beyond it. Two pixels of overlap still count.
    /// </summary>
    private static double? Gap(Rect from, Rect to, NavDirection direction) => direction switch
    {
        NavDirection.Down when to.Top >= from.Bottom - 2 => Math.Max(0, to.Top - from.Bottom),
        NavDirection.Up when to.Bottom <= from.Top + 2 => Math.Max(0, from.Top - to.Bottom),
        _ => null,
    };

    /// <summary>
    /// Whether <paramref name="candidate"/> is a visible stop: a tab-stop control that is not a container and
    /// does not enclose the element focus is leaving.
    /// </summary>
    private static bool IsStop(UIElement candidate, object? focused)
        => candidate is Control control && IsVisibleStop(control)
            && !(focused is DependencyObject from && IsWithin(from, candidate));

    /// <summary>
    /// A control that draws focus when it has it. A ScrollViewer and a plain <see cref="ItemsControl"/> take
    /// focus but draw no focus visual, and a distance-ranked search prefers them to the items inside, so both
    /// are excluded. A <see cref="Selector"/> (ListView, ComboBox) is a real stop.
    /// </summary>
    private static bool IsVisibleStop(Control control)
        => control is { IsEnabled: true, IsTabStop: true }
            and not ScrollViewer
            && control is not ItemsControl or Selector;

    private static Rect? BoundsIn(UIElement element, UIElement root)
    {
        if (element.ActualSize.X <= 0 || element.ActualSize.Y <= 0)
        {
            return null;
        }

        try
        {
            return element.TransformToVisual(root).TransformBounds(
                new Rect(0, 0, element.ActualSize.X, element.ActualSize.Y));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsWithin(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Every enabled, visible tab stop under <paramref name="root"/>, skipping collapsed subtrees.</summary>
    private static IEnumerable<Control> FocusableControls(DependencyObject root)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            DependencyObject node = pending.Pop();
            if (node is UIElement { Visibility: Visibility.Collapsed })
            {
                continue;
            }

            if (node is Control control && IsVisibleStop(control))
            {
                yield return control;
            }

            int children = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < children; i++)
            {
                pending.Push(VisualTreeHelper.GetChild(node, i));
            }
        }
    }

    /// <summary>
    /// Nudges the focused range control (a Slider) one step. Returns false when focus is not on one.
    /// </summary>
    private static bool TryAdjustRange(XamlRoot? xamlRoot, bool increase)
    {
        if (xamlRoot is null || FocusManager.GetFocusedElement(xamlRoot) is not FrameworkElement focused)
        {
            return false;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(focused)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(focused);

        if (peer?.GetPattern(PatternInterface.RangeValue) is not IRangeValueProvider range || range.IsReadOnly)
        {
            return false;
        }

        // SmallChange is the Slider's StepFrequency, so a pad step matches an arrow-key step.
        double step = range.SmallChange > 0 ? range.SmallChange : 1;
        double target = Math.Clamp(range.Value + (increase ? step : -step), range.Minimum, range.Maximum);

        if (Math.Abs(target - range.Value) > double.Epsilon)
        {
            range.SetValue(target);
        }

        return true;
    }


    /// <summary>
    /// The visual tree directional focus should search: the topmost open popup if there is one, otherwise the
    /// window content. A <see cref="ContentDialog"/>, a <c>MenuFlyout</c> and a <c>ComboBox</c> dropdown render
    /// in the XamlRoot's popup root, which is not a descendant of <c>Window.Content</c>.
    /// </summary>
    public FrameworkElement? DirectionalRoot()
    {
        if (contentRoot() is not { } content)
        {
            return null;
        }

        if (content.XamlRoot is not { } xamlRoot)
        {
            return content;
        }

        IReadOnlyList<Popup> popups = NavigablePopups(xamlRoot);
        if (popups.Count == 0)
        {
            return content;
        }

        // "Topmost is last" is not documented, so prefer the popup that holds focus (which also keeps a soft
        // keyboard over a dialog working), then scan from the end.
        if (FocusManager.GetFocusedElement(xamlRoot) is DependencyObject focused)
        {
            for (int i = popups.Count - 1; i >= 0; i--)
            {
                if (popups[i] is { IsOpen: true, Child: FrameworkElement child } && IsInSubtree(child, focused))
                {
                    return child;
                }
            }
        }

        for (int i = popups.Count - 1; i >= 0; i--)
        {
            if (popups[i] is { IsOpen: true, Child: FrameworkElement child })
            {
                return child;
            }
        }

        return content;
    }


    private static bool IsInSubtree(DependencyObject root, DependencyObject candidate)
    {
        for (DependencyObject? node = candidate; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, root))
            {
                return true;
            }
        }

        return false;
    }


    public void ActivateFocusedElement()
    {
        XamlRoot? xamlRoot = contentRoot()?.XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        if (FocusManager.GetFocusedElement(xamlRoot) is not FrameworkElement focused)
        {
            return;
        }

        // A text field first: a TextBox exposes no Invoke pattern. The host owns the keyboard overlay.
        if (focused is Control control && IsTextEntry(control) && openTextEntry?.Invoke(control) == true)
        {
            return;
        }

        var peer = FrameworkElementAutomationPeer.FromElement(focused)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(focused);

        // Activation through the automation peer is silent, so play the sound here. A dialog it opens is
        // silent itself (ModalHost).
        ElementSoundPlayer.Play(ElementSoundKind.Invoke);

        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invokeProvider)
        {
            invokeProvider.Invoke();
        }
        else if (peer?.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider selectionProvider)
        {
            selectionProvider.Select();

            // Selecting through the peer raises no Click, so run the choice's command as a click would.
            if (focused is ButtonBase { Command: { } command } button && command.CanExecute(button.CommandParameter))
            {
                command.Execute(button.CommandParameter);
            }
        }
        else if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider toggleProvider)
        {
            toggleProvider.Toggle();
        }
        // A ComboBox exposes ExpandCollapse and no Invoke. Once open, its dropdown is the topmost popup, so
        // DirectionalRoot() lets focus move inside it.
        else if (peer?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider expandProvider)
        {
            if (expandProvider.ExpandCollapseState == ExpandCollapseState.Expanded)
            {
                expandProvider.Collapse();
            }
            else
            {
                expandProvider.Expand();
            }
        }
    }

    /// <summary>
    /// Scrolls the nearest scrollable ancestor of the focused element at a rate the stick sets. It moves the
    /// viewport, as a mouse wheel does, and does not move focus.
    /// </summary>
    /// <param name="deflection">-1..1, positive meaning up, already past the deadzone.</param>
    public void Scroll(float deflection)
    {
        if (deflection == 0 || DirectionalRoot()?.XamlRoot is not { } xamlRoot)
        {
            return;
        }

        if (FocusManager.GetFocusedElement(xamlRoot) is not DependencyObject focused
            || NearestScrollViewer(focused) is not { } scroller)
        {
            return;
        }

        // A rate, squared so a small deflection nudges and a full push travels.
        double rate = deflection * Math.Abs(deflection) * MaxScrollPixelsPerFrame;

        // Negated: positive deflection is up, and vertical offset grows downward.
        scroller.ChangeView(null, scroller.VerticalOffset - rate, null, disableAnimation: true);
    }

    /// <summary>
    /// Opens the focused element's context menu, the pad's stand-in for right-click and the menu key.
    /// </summary>
    public void OpenContextMenu()
    {
        if (DirectionalRoot()?.XamlRoot is not { } xamlRoot
            || FocusManager.GetFocusedElement(xamlRoot) is not UIElement focused)
        {
            return;
        }

        // The nearest ancestor carrying a ContextFlyout, the same menu right-click opens. WinUI cannot raise
        // ContextRequested programmatically, so the flyout is shown directly.
        for (DependencyObject? node = focused; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { ContextFlyout: { } flyout } anchor)
            {
                anchor.StartBringIntoView();

                // Seed focus onto the first item once the menu is up. Otherwise the first Down is measured from
                // the card underneath and lands on the second item.
                void SeedFirstItem(object? sender, object args)
                {
                    flyout.Opened -= SeedFirstItem;

                    if (flyout is MenuFlyout { Items: { Count: > 0 } items })
                    {
                        foreach (MenuFlyoutItemBase item in items)
                        {
                            if (item is Control { IsTabStop: true, IsEnabled: true } control)
                            {
                                control.Focus(FocusState.Keyboard);
                                return;
                            }
                        }
                    }
                }

                flyout.Opened += SeedFirstItem;
                flyout.ShowAt(anchor);
                ElementSoundPlayer.Play(ElementSoundKind.Show);
                return;
            }
        }
    }

    /// <summary>How far a full stick push scrolls per frame, at the ~60 Hz poll.</summary>
    private const double MaxScrollPixelsPerFrame = 26;

    /// <summary>
    /// When focus reaches the first or last row a page can focus, scrolls the page all the way to that end, so
    /// content with nothing to press above or below it stays reachable with a pad.
    /// </summary>
    private static void RevealPageEdge(UIElement focused)
    {
        if (NearestScrollViewer(focused) is not { Content: DependencyObject content } scroller)
        {
            return;
        }

        bool animate = AppMotion.Enabled;

        // The first or last row, not only the first or last control.
        if (InSameRow(focused, FocusManager.FindFirstFocusableElement(content) as UIElement, scroller))
        {
            scroller.ChangeView(null, 0, null, disableAnimation: !animate);
        }
        else if (InSameRow(focused, FocusManager.FindLastFocusableElement(content) as UIElement, scroller))
        {
            scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: !animate);
        }
    }

    private static bool InSameRow(UIElement focused, UIElement? edge, UIElement root)
        => edge is not null
            && (ReferenceEquals(focused, edge)
                || (BoundsIn(focused, root) is { } a && BoundsIn(edge, root) is { } b
                    && Math.Abs(a.Top - b.Top) <= RowTolerance));

    /// <summary>The closest ancestor that can scroll vertically.</summary>
    private static ScrollViewer? NearestScrollViewer(DependencyObject from)
    {
        for (DependencyObject? node = from; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollViewer { ScrollableHeight: > 0 } scroller)
            {
                return scroller;
            }
        }

        return null;
    }

    /// <summary>
    /// Closes the topmost open popup, if there is one. Returns true when it handled the press, so the caller
    /// does not navigate back.
    /// </summary>
    public bool TryDismissPopup()
    {
        if (contentRoot()?.XamlRoot is not { } xamlRoot)
        {
            return false;
        }

        IReadOnlyList<Popup> popups = NavigablePopups(xamlRoot);

        // The topmost popup only: one press dismisses one layer.
        if (popups.Count == 0)
        {
            return false;
        }

        Popup top = popups[^1];

        // Close a dialog with Hide(), never by shutting its popup: ShowAsync would never complete, the smoke
        // layer would stay up and ModalHost's Modal scope would never pop, leaving the app unresponsive.
        ElementSoundPlayer.Play(ElementSoundKind.Hide);

        if (FindDialog(top.Child) is { } dialog)
        {
            dialog.Hide();
            return true;
        }

        top.IsOpen = false;
        return true;
    }

    /// <summary>
    /// The <see cref="ContentDialog"/> a popup hosts, if any, searched to a shallow depth.
    /// </summary>
    private static ContentDialog? FindDialog(DependencyObject? root, int depth = 3)
    {
        if (root is ContentDialog dialog)
        {
            return dialog;
        }

        if (root is null || depth == 0)
        {
            return null;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindDialog(VisualTreeHelper.GetChild(root, i), depth - 1) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// A control for typing. Named types, because a ComboBox also exposes a writable Value pattern.
    /// </summary>
    private static bool IsTextEntry(Control control)
        => control is TextBox or PasswordBox or RichEditBox;

    /// <summary>
    /// The open popups that hold something focusable. A tooltip and a ContentDialog's smoke layer are popups
    /// too, often the topmost, and must not become the search root or the thing Back closes.
    /// </summary>
    private static IReadOnlyList<Popup> NavigablePopups(XamlRoot xamlRoot)
    {
        List<Popup> navigable = [];

        foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (popup is { IsOpen: true, Child: DependencyObject child }
                && FocusManager.FindFirstFocusableElement(child) is not null)
            {
                navigable.Add(popup);
            }
        }

        return navigable;
    }


    /// <summary>
    /// Whether focus is nowhere a pad can navigate from: nothing focused, or a container (a ScrollViewer, a
    /// panel, the page), from which directional search finds nothing.
    /// </summary>
    public bool NeedsFocusSeed()
    {
        if (contentRoot()?.XamlRoot is not { } xamlRoot)
        {
            return false;
        }

        object? focused = FocusManager.GetFocusedElement(xamlRoot);

        return focused switch
        {
            null => true,
            ScrollViewer => true,
            Control { IsTabStop: false } => true,
            not Control => true,
            _ => false,
        };
    }
}