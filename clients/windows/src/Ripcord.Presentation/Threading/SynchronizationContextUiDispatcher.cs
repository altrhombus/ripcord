namespace Ripcord.Presentation.Threading;

/// <summary>
/// Marshals onto a captured <see cref="SynchronizationContext"/>: the generic .NET front end's dispatcher
/// (Avalonia, GTK#, Uno, or a plain host with a message loop). No front end in this repository uses it; only
/// its tests do.
/// </summary>
public sealed class SynchronizationContextUiDispatcher : IUiDispatcher
{
    private readonly SynchronizationContext _context;

    /// <param name="context">
    /// The UI context. Defaults to whatever is current at construction, so construct this on the UI thread.
    /// Throws <see cref="InvalidOperationException"/> when there is none.
    /// </param>
    public SynchronizationContextUiDispatcher(SynchronizationContext? context = null)
        => _context = context
            ?? SynchronizationContext.Current
            ?? throw new InvalidOperationException(
                "No SynchronizationContext. Construct this on the UI thread, or pass the context explicitly.");

    public bool IsOnUiThread => ReferenceEquals(SynchronizationContext.Current, _context);

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _context.Post(static state => ((Action)state!)(), action);
    }
}
