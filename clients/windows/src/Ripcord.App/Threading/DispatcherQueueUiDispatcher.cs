using Microsoft.UI.Dispatching;
using Ripcord.Presentation.Threading;

namespace Ripcord_App.Threading;

/// <summary>
/// The WinUI implementation of the portable layer's marshalling seam. Construct once at startup with the UI
/// thread's queue.
/// </summary>
internal sealed class DispatcherQueueUiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue;

    public DispatcherQueueUiDispatcher(DispatcherQueue queue)
        => _queue = queue ?? throw new ArgumentNullException(nameof(queue));

    public bool IsOnUiThread => _queue.HasThreadAccess;

    /// <summary>
    /// Uses TryEnqueue, which returns false once the queue has shut down: posting after the loop is gone must
    /// not throw.
    /// </summary>
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _queue.TryEnqueue(() => action());
    }
}
