namespace Ripcord.Presentation.Threading;

/// <summary>
/// Runs everything inline, on the calling thread. For tests, where it makes every view-model assertion
/// synchronous, and for any host that has no separate UI thread.
/// </summary>
public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    public bool IsOnUiThread => true;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }
}
