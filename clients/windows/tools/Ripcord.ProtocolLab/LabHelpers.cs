using System.Text.Json;
using Ripcord.Core.Discovery;
using Ripcord.Core.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;

namespace Ripcord.ProtocolLab;

/// <summary>Minimal IObserver adapter for collecting observable emissions in the lab.</summary>
internal sealed class Observer<T>(Action<T> onNext, Action? onCompleted = null) : IObserver<T>
{
    public void OnNext(T value) => onNext(value);
    // An error ends the sequence too, so a caller waiting for the end is released.
    public void OnError(Exception error)
    {
        Console.Error.WriteLine($"observer error: {error.Message}");
        onCompleted?.Invoke();
    }
    public void OnCompleted() => onCompleted?.Invoke();
}
