namespace Ripcord.Core.Input;

/// <summary>One pad's reading from a poll: which device it came from, and its state.</summary>
/// <param name="DeviceId">
/// Stable while the device stays connected, and never reused within a process: a pad that is unplugged and
/// plugged back in comes back under a new id.
/// </param>
public readonly record struct GamepadReading(ulong DeviceId, ControllerStateFrame Frame);

/// <summary>What one poll changed: pads that appeared, pads that went, and the merged frame.</summary>
/// <param name="Merged">Every connected pad merged into one frame, or null when no pad is connected.</param>
public sealed record GamepadSetUpdate(
    IReadOnlyList<ulong> Connected,
    IReadOnlyList<ulong> Disconnected,
    ControllerStateFrame? Merged);

/// <summary>
/// Turns a poll of every connected gamepad into connection changes and one merged frame. An engine merges its
/// own pads because the layer above keeps the latest frame per engine, not per device. Pure and
/// single-threaded: the caller polls from one timer.
/// </summary>
public sealed class GamepadSet
{
    private readonly HashSet<ulong> _connected = [];

    /// <summary>The ids currently connected, as of the last <see cref="Update"/>.</summary>
    public IReadOnlyCollection<ulong> Connected => _connected;

    public GamepadSetUpdate Update(IReadOnlyList<GamepadReading> readings)
    {
        var seen = new HashSet<ulong>();
        var connected = new List<ulong>();
        ControllerStateFrame? merged = null;

        foreach (GamepadReading reading in readings)
        {
            if (!seen.Add(reading.DeviceId))
            {
                // The same device twice in one poll: merging it again would be a no-op, so it is skipped.
                continue;
            }

            if (_connected.Add(reading.DeviceId))
            {
                connected.Add(reading.DeviceId);
            }

            merged = merged is { } m ? ControllerInputMerger.Merge(m, reading.Frame) : reading.Frame;
        }

        var disconnected = _connected.Where(id => !seen.Contains(id)).ToList();
        foreach (ulong id in disconnected)
        {
            _connected.Remove(id);
        }

        return new GamepadSetUpdate(connected, disconnected, merged);
    }
}
