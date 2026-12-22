namespace Ripcord.Core.Reactive;

/// <summary>
/// Minimal IObserver adapter, so callers can subscribe with a plain delegate without a System.Reactive
/// dependency.
/// </summary>
/// <param name="onNext">Required.</param>
/// <param name="onError">
/// Optional. Omitting it swallows the error, which is wrong for anything that waits on the sequence.
/// </param>
/// <param name="onCompleted">Optional. Needed by callers that wait for a sequence to finish.</param>
public sealed class AnonymousObserver<T>(
    Action<T> onNext,
    Action<Exception>? onError = null,
    Action? onCompleted = null) : IObserver<T>
{
    public void OnNext(T value) => onNext(value);

    public void OnError(Exception error) => onError?.Invoke(error);

    public void OnCompleted() => onCompleted?.Invoke();
}
