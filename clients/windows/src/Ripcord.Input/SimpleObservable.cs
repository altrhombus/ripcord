using Ripcord.Core.Threading;

namespace Ripcord.Input;

/// <summary>
/// Minimal push-based IObservable, avoiding a System.Reactive dependency.
/// </summary>
/// <param name="replayLast">
/// When true, a new subscriber immediately receives the most recently published value. For state streams:
/// connection events are announced once, possibly before anything has subscribed. Frame streams must not
/// replay, since a stale input frame is worse than none.
/// </param>
internal sealed class SimpleObservable<T>(bool replayLast = false) : IObservable<T>
{
    private readonly List<IObserver<T>> _observers = [];
    // A SpinGate, not a lock: the UI thread enters it, and a contended lock there makes XAML fail fast.
    private readonly SpinGate _lock = new();

    private bool _hasLast;
    private T? _last;

    public IDisposable Subscribe(IObserver<T> observer)
    {
        bool replay;
        T? last;
        using (_lock.Enter())
        {
            _observers.Add(observer);
            replay = replayLast && _hasLast;
            last = _last;
        }

        // Outside the lock: an observer that publishes or subscribes in response must not deadlock.
        if (replay)
        {
            observer.OnNext(last!);
        }

        return new Unsubscriber(this, observer);
    }

    public void Publish(T value)
    {
        IObserver<T>[] snapshot;
        using (_lock.Enter())
        {
            _last = value;
            _hasLast = true;
            snapshot = [.. _observers];
        }

        foreach (var observer in snapshot)
        {
            observer.OnNext(value);
        }
    }

    private sealed class Unsubscriber(SimpleObservable<T> owner, IObserver<T> observer) : IDisposable
    {
        public void Dispose()
        {
            using (owner._lock.Enter())
            {
                owner._observers.Remove(observer);
            }
        }
    }
}
