namespace Ripcord.Presentation.Threading;

/// <summary>
/// The single marshalling seam between this layer and a front end's main loop. A view-model never marshals
/// at its call sites: it mutates through one central helper, the only place a post happens. Every field a
/// view-model owns is read and written on the dispatcher thread alone, and nothing in this layer takes a lock.
/// </summary>
public interface IUiDispatcher
{
    /// <summary>
    /// True when the caller is already on the front end's main/UI thread. Required for correctness: a mutation
    /// made on the UI thread must apply synchronously, so a handler reads the new state on its next line.
    /// </summary>
    bool IsOnUiThread { get; }

    /// <summary>
    /// Queue <paramref name="action"/> onto the main loop. Must not throw when the loop is already gone:
    /// work in flight during shutdown is expected.
    /// </summary>
    void Post(Action action);
}
