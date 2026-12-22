using System.ComponentModel;
using Ripcord.Core.Reactive;
using Ripcord.Presentation.Threading;

namespace Ripcord.Presentation;

/// <summary>
/// Base for every view-model in this layer: one immutable state value, recomposed whole by
/// <see cref="Compose"/> and changed only through <see cref="Mutate"/>.
///
/// <para>
/// The state is published two ways with the same value: <see cref="INotifyPropertyChanged"/> on the single
/// <see cref="State"/> property, for XAML bindings, and <see cref="Changes"/>, for a non-XAML front end. A
/// change to any field re-evaluates every binding on the object.
/// </para>
/// </summary>
public abstract class ObservableState<TState> : INotifyPropertyChanged
    where TState : class
{
    // Allocated once: the event fires on every mutation.
    private static readonly PropertyChangedEventArgs StateChangedArgs = new(nameof(State));

    private readonly IUiDispatcher _dispatcher;
    private readonly Subject<TState> _changes = new();
    private TState? _state;

    protected ObservableState(IUiDispatcher dispatcher)
        => _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

    /// <summary>
    /// Everything this view-model currently shows, as one value. Composed lazily on first read, after the
    /// subclass constructor has run.
    /// </summary>
    /// <remarks>Read on the UI thread only.</remarks>
    public TState State => _state ??= Compose();

    /// <summary>The same values <see cref="PropertyChanged"/> announces, as a stream.</summary>
    public IObservable<TState> Changes => _changes;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Builds the current state from this view-model's fields. Called on the dispatcher thread only, so it
    /// needs no synchronisation. Must be a pure function of the fields: it runs after every mutation.
    /// </summary>
    protected abstract TState Compose();

    /// <summary>
    /// Applies a field change, recomposes and notifies. The only place in this layer that mutates and the only
    /// place that marshals: synchronous on the UI thread, posted otherwise. A subclass never calls the
    /// dispatcher itself.
    /// </summary>
    protected void Mutate(Action apply)
    {
        ArgumentNullException.ThrowIfNull(apply);

        // Synchronous on the UI thread, so a caller that mutates and then reads State sees its own write.
        if (_dispatcher.IsOnUiThread)
        {
            Apply(apply);
            return;
        }

        _dispatcher.Post(() => Apply(apply));
    }

    /// <summary>
    /// Forces a recompose without changing a field, for state that depends on something external such as a
    /// clock.
    /// </summary>
    protected void Refresh() => Mutate(static () => { });

    private void Apply(Action apply)
    {
        apply();

        TState next = Compose();

        // Record value equality: a mutation that changes nothing observable is silent.
        if (next.Equals(_state))
        {
            return;
        }

        _state = next;
        PropertyChanged?.Invoke(this, StateChangedArgs);
        _changes.OnNext(next);
    }
}
