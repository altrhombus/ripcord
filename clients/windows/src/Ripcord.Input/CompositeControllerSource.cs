using Ripcord.Core.Input;
using Ripcord.Core.Reactive;
using Ripcord.Core.Threading;

namespace Ripcord.Input;

/// <summary>
/// Runs every input engine at once and merges their frames, so several controllers act as one pad.
///
/// <para>
/// Keeps one frame per engine, not per device: <see cref="GameInputControllerSource"/> merges its own pads
/// before they get here. Buttons are OR-ed and axes take whichever is further from centre, so the same
/// physical pad seen by two engines merges to a no-op.
/// </para>
/// </summary>
public sealed class CompositeControllerSource : IControllerSource, IDisposable
{
    private readonly IControllerSource[] _sources;
    private readonly SimpleObservable<ControllerStateFrame> _frames = new();
    private readonly SimpleObservable<ControllerConnectionEvent> _connections = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly EngineFrames _latest;

    // Every device currently reported connected, keyed by engine + id. The whole set is replayed to new
    // subscribers.
    private readonly Dictionary<string, ControllerConnectionEvent> _connected = [];
    // A SpinGate, not a lock: the UI thread enters it, and a contended lock there makes XAML fail fast.
    private readonly SpinGate _gate = new();

    public CompositeControllerSource(params IControllerSource[] sources)
    {
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));

        // The order given is the precedence for a press two engines both report (see EngineFrames).
        _latest = new EngineFrames([.. _sources.Select(s => s.SourceName)]);

        foreach (IControllerSource source in _sources)
        {
            IControllerSource captured = source;

            _subscriptions.Add(captured.StateChanges(string.Empty).Subscribe(
                new AnonymousObserver<ControllerStateFrame>(frame => OnFrame(captured.SourceName, frame))));

            // Connection events are re-published with the engine that saw the device.
            _subscriptions.Add(captured.Connections.Subscribe(
                new AnonymousObserver<ControllerConnectionEvent>(evt => OnConnectionEvent(captured.SourceName, evt))));
        }
    }

    /// <summary>Every engine that is running.</summary>
    public string SourceName => string.Join(" + ", _sources.Select(s => s.SourceName));

    /// <summary>
    /// Connection events, with every already-connected device replayed to a new subscriber.
    /// </summary>
    public IObservable<ControllerConnectionEvent> Connections => new ReplayingConnections(this);

    public IObservable<ControllerStateFrame> StateChanges(string controllerId) => _frames;

    /// <summary>
    /// Extended features (adaptive triggers, haptics, lightbar) from the first engine that offers them for
    /// <paramref name="controllerId"/>, or null when none does.
    /// </summary>
    public IHapticsAndExtendedFeatures? GetExtendedFeatures(string controllerId)
    {
        foreach (IControllerSource source in _sources)
        {
            if (source.GetExtendedFeatures(controllerId) is { } features)
            {
                return features;
            }
        }

        return null;
    }

    private void OnConnectionEvent(string sourceName, ControllerConnectionEvent evt)
    {
        ControllerConnectionEvent tagged = evt with { Source = sourceName };
        string key = $"{sourceName}|{tagged.ControllerId}";
        bool forgot = false;
        ControllerStateFrame merged = default;

        using (_gate.Enter())
        {
            if (tagged.Connected)
            {
                _connected[key] = tagged;
            }
            else
            {
                _connected.Remove(key);

                // The engine's last device went, so its last frame goes too, or whatever was held would stay held.
                string prefix = sourceName + "|";
                if (!_connected.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    forgot = _latest.Forget(sourceName, DateTime.UtcNow.Ticks, out merged);
                }
            }
        }

        _connections.Publish(tagged);

        if (forgot)
        {
            _frames.Publish(merged);
        }
    }

    /// <summary>Subscribes, then replays the connected set.</summary>
    private sealed class ReplayingConnections(CompositeControllerSource owner) : IObservable<ControllerConnectionEvent>
    {
        public IDisposable Subscribe(IObserver<ControllerConnectionEvent> observer)
        {
            // Subscribe first: taking the snapshot first would lose an event arriving in between.
            IDisposable subscription = owner._connections.Subscribe(observer);

            ControllerConnectionEvent[] snapshot;
            using (owner._gate.Enter())
            {
                snapshot = [.. owner._connected.Values];
            }

            foreach (ControllerConnectionEvent evt in snapshot)
            {
                observer.OnNext(evt);
            }

            return subscription;
        }
    }

    /// <summary>
    /// The engine in use changed: someone pressed something on a pad from a different engine than the last
    /// (<see cref="EngineFrames.Active"/>). Raised on that engine's reader thread, outside the gate.
    /// </summary>
    public event Action<string>? ActiveEngineChanged;

    private void OnFrame(string sourceName, ControllerStateFrame frame)
    {
        ControllerStateFrame merged;
        string? activeBefore;
        string? activeNow;
        using (_gate.Enter())
        {
            // Rebuilt from the latest of every engine, never accumulated, so a released button is released.
            activeBefore = _latest.Active;
            merged = _latest.Set(sourceName, frame);
            activeNow = _latest.Active;
        }

        if (activeNow is not null && activeNow != activeBefore)
        {
            ActiveEngineChanged?.Invoke(activeNow);
        }

        // Published outside the gate: a subscriber (the session send path) must not stall an input reader thread.
        _frames.Publish(merged);
    }

    public void Dispose()
    {
        foreach (IDisposable subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        foreach (IControllerSource source in _sources)
        {
            (source as IDisposable)?.Dispose();
        }
    }
}
