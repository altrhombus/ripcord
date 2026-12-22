using System;
using System.Collections.Specialized;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Ripcord_App.Input;

/// <summary>
/// Keeps focus on the same item, not the same position, in a list that reorders under the user. The
/// discovery list inserts sorted, so a late arrival can slide a different console under the focused container.
///
/// <para>
/// Re-focus the container of the item that had focus, never the index, and never move focus onto a newly
/// arrived item. The anchor is non-null only while focus is inside the list; without one it does nothing.
/// </para>
/// </summary>
public sealed class FocusAnchor : IDisposable
{
    private readonly ItemsControl _list;
    private readonly DispatcherQueue _dispatcher;

    private INotifyCollectionChanged? _observed;
    private object? _anchoredItem;

    public FocusAnchor(ItemsControl list, DispatcherQueue dispatcher)
    {
        _list = list ?? throw new ArgumentNullException(nameof(list));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _list.GotFocus += OnListGotFocus;
        _list.LostFocus += OnListLostFocus;
    }

    /// <summary>Watches a collection, replacing any watched before. Null stops watching.</summary>
    public void Watch(INotifyCollectionChanged? items)
    {
        if (_observed is not null)
        {
            _observed.CollectionChanged -= OnCollectionChanged;
        }

        _observed = items;

        if (_observed is not null)
        {
            _observed.CollectionChanged += OnCollectionChanged;
        }
    }

    public void Dispose()
    {
        _list.GotFocus -= OnListGotFocus;
        _list.LostFocus -= OnListLostFocus;
        Watch(null);
        _anchoredItem = null;
    }

    private void OnListGotFocus(object sender, RoutedEventArgs e)
        => _anchoredItem = ItemOf(e.OriginalSource as DependencyObject);

    private void OnListLostFocus(object sender, RoutedEventArgs e)
    {
        // LostFocus also bubbles for a move within the list, before the new element reports focus. Check once
        // the move has settled, and drop the anchor only if focus has left the list.
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_list.XamlRoot is null)
            {
                return;
            }

            object? focused = FocusManager.GetFocusedElement(_list.XamlRoot);

            if (focused is not DependencyObject element || ItemOf(element) is null)
            {
                _anchoredItem = null;
            }
        });
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_anchoredItem is null)
        {
            return;
        }

        // A reset (a rescan) removes the anchored item, so there is nothing to restore.
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _anchoredItem = null;
            return;
        }

        object item = _anchoredItem;

        // Containers are generated after the change, so wait for layout.
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            // Focus left the list while this was queued: do not pull it back.
            if (!ReferenceEquals(_anchoredItem, item) || _list.XamlRoot is null)
            {
                return;
            }

            if (Focusable(_list.ContainerFromItem(item)) is not Control target)
            {
                return;
            }

            // Already focused: the common case.
            if (ReferenceEquals(FocusManager.GetFocusedElement(_list.XamlRoot), target))
            {
                return;
            }

            target.Focus(FocusState.Keyboard);
        });
    }

    /// <summary>The list item a focused element belongs to, or null when the element is not an item of this list.</summary>
    private object? ItemOf(DependencyObject? element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualParent(node))
        {
            if (_list.ItemFromContainer(node) is { } item)
            {
                return item;
            }

            if (ReferenceEquals(node, _list))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// The control focus can land on for a container. A plain <c>ItemsControl</c> wraps each item in a
    /// <c>ContentPresenter</c>, which is not focusable; the control the template puts inside it is.
    /// </summary>
    private static Control? Focusable(DependencyObject? container)
        => container switch
        {
            null => null,
            Control { IsTabStop: true } control => control,
            _ => FocusManager.FindFirstFocusableElement(container) as Control,
        };

    private static DependencyObject? VisualParent(DependencyObject node)
        => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
}
