namespace Ripcord.Core.Reactive;

/// <summary>
/// Several streams as one, for searches that run one source per family and show the results together.
/// Tolerant: a source that fails counts as finished and its error is never forwarded. The merged stream
/// completes when the last source ends, not the first.
/// </summary>
public static class TolerantMerge
{
    public static IObservable<T> Create<T>(IReadOnlyList<IObservable<T>> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return new Merged<T>(sources);
    }

    private sealed class Merged<T>(IReadOnlyList<IObservable<T>> sources) : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);

            var subscriptions = new List<IDisposable>();
            int outstanding = sources.Count;
            var gate = new Lock();

            void OneSourceDone()
            {
                bool last;
                lock (gate)
                {
                    last = --outstanding == 0;
                }

                if (last)
                {
                    observer.OnCompleted();
                }
            }

            if (outstanding == 0)
            {
                observer.OnCompleted();
            }

            foreach (IObservable<T> source in sources)
            {
                subscriptions.Add(source.Subscribe(new AnonymousObserver<T>(
                    onNext: value =>
                    {
                        // Sources report from their own threads; the observer hears one at a time.
                        lock (gate)
                        {
                            observer.OnNext(value);
                        }
                    },
                    onError: _ => OneSourceDone(),
                    onCompleted: OneSourceDone)));
            }

            return new Composite(subscriptions);
        }
    }

    private sealed class Composite(List<IDisposable> subscriptions) : IDisposable
    {
        public void Dispose()
        {
            foreach (IDisposable subscription in subscriptions)
            {
                subscription.Dispose();
            }

            subscriptions.Clear();
        }
    }
}
