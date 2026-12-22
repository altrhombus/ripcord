using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;

namespace Ripcord_App.Input;

/// <summary>
/// Re-seeds focus whenever it goes missing, so something is always focused. It never moves focus that
/// already exists.
///
/// <para>
/// The check is queued at low priority, not run in the handler: <c>LostFocus</c> fires on every ordinary move,
/// before the new element reports focus.
/// </para>
/// </summary>
public sealed class FocusWatchdog(DispatcherQueue dispatcher, Func<bool> needsSeed, Action seed) : IDisposable
{
    private bool _checkQueued;
    private bool _running;

    public void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        FocusManager.LostFocus += OnLostFocus;
    }

    public void Dispose()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        FocusManager.LostFocus -= OnLostFocus;
    }

    private void OnLostFocus(object? sender, FocusManagerLostFocusEventArgs e)
    {
        // One queued check at a time: a single navigation can raise this more than once.
        if (_checkQueued)
        {
            return;
        }

        _checkQueued = true;

        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _checkQueued = false;

            // Disposed while queued (the window closed). Reading a closed window's content is a native access
            // violation, which the catch below cannot stop, so this check must come first.
            if (!_running)
            {
                return;
            }

            try
            {
                if (needsSeed())
                {
                    seed();
                }
            }
            catch (Exception ex)
            {
                // A focus check must never take the process down.
                System.Diagnostics.Debug.WriteLine($"Focus watchdog error: {ex}");
            }
        });
    }
}
