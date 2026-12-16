using Ripcord.Core.Input;
using Ripcord.Core.Sessions;
using Ripcord.Engine.Native;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// The native session's <see cref="ISessionInputSink"/>: holds the latest pad state for the engine to poll. The input
/// thread swaps a new snapshot in, and the session thread reads whatever is newest each time the engine asks; nothing
/// queues, and nothing takes a lock. Until a frame arrives the engine is told no controller is attached, and sends
/// nothing, as the managed session sends nothing before its first frame.
///
/// <para>
/// The values match the managed writer's (<c>HalyardInputPacketWriter</c>): sticks to ±32767 with up negative on the
/// wire, triggers to 0..255 as levels, motion as u16 around 0x7fff. The engine builds the packets from them.
/// </para>
/// </summary>
internal sealed unsafe class NativeInputSink : ISessionInputSink
{
    /// <summary>Resting value of a motion field, as the managed writer sends it.</summary>
    private const ushort SensorRest = 0x7fff;

    private Snapshot? _latest;

    public void SubmitControllerState(ControllerStateFrame frame)
        => Volatile.Write(ref _latest, new Snapshot(ToWire(frame)));

    /// <summary>The newest state into <paramref name="state"/>; false when no frame has arrived.</summary>
    internal bool TryRead(RipcordInputState* state)
    {
        if (Volatile.Read(ref _latest) is not { } latest)
        {
            return false;
        }

        *state = latest.State;
        return true;
    }

    private sealed record Snapshot(RipcordInputState State);

    /// <summary>A neutral frame as the engine's pad state.</summary>
    internal static RipcordInputState ToWire(ControllerStateFrame frame)
    {
        var state = new RipcordInputState
        {
            buttons = Buttons(frame.Buttons),
            left_x = ToAxis(frame.LeftStickX),
            left_y = ToAxis(-frame.LeftStickY),
            right_x = ToAxis(frame.RightStickX),
            right_y = ToAxis(-frame.RightStickY),
            left_trigger = ToLevel(frame.LeftTrigger),
            right_trigger = ToLevel(frame.RightTrigger),
            has_motion = frame.Gyro is not null || frame.Accel is not null,
        };

        state.motion[0] = ToSensor(frame.Gyro?.X);
        state.motion[1] = ToSensor(frame.Gyro?.Y);
        state.motion[2] = ToSensor(frame.Gyro?.Z);
        state.motion[3] = ToSensor(frame.Accel?.X);
        state.motion[4] = ToSensor(frame.Accel?.Y);
        state.motion[5] = ToSensor(frame.Accel?.Z);
        return state;
    }

    /// <summary>
    /// The neutral buttons as <c>RIPCORD_PAD_*</c> bits (ripcord-ffi's client.rs). L2 and R2 are left clear: the
    /// triggers go as levels, and those bits only stand in for a pad with digital shoulders.
    /// </summary>
    internal static uint Buttons(ControllerButtons buttons)
    {
        uint bits = 0;
        foreach ((ControllerButtons neutral, uint pad) in Map)
        {
            if ((buttons & neutral) != 0)
            {
                bits |= pad;
            }
        }

        return bits;
    }

    /// <summary>The neutral button, then its <c>RIPCORD_PAD_*</c> bit.</summary>
    internal static readonly (ControllerButtons Neutral, uint Pad)[] Map =
    [
        (ControllerButtons.South, 1u << 0),          // cross
        (ControllerButtons.East, 1u << 1),           // circle
        (ControllerButtons.West, 1u << 2),           // square
        (ControllerButtons.North, 1u << 3),          // triangle
        (ControllerButtons.DPadUp, 1u << 4),
        (ControllerButtons.DPadDown, 1u << 5),
        (ControllerButtons.DPadLeft, 1u << 6),
        (ControllerButtons.DPadRight, 1u << 7),
        (ControllerButtons.LeftShoulder, 1u << 8),   // L1
        (ControllerButtons.RightShoulder, 1u << 9),  // R1
        (ControllerButtons.Start, 1u << 12),         // options
        (ControllerButtons.Select, 1u << 13),        // create
        (ControllerButtons.Guide, 1u << 14),         // PS
        (ControllerButtons.LeftStick, 1u << 15),     // L3
        (ControllerButtons.RightStick, 1u << 16),    // R3
        (ControllerButtons.TouchpadClick, 1u << 17), // touchpad
    ];

    private static short ToAxis(float axis)
        => (short)Math.Clamp((int)MathF.Round(Math.Clamp(axis, -1f, 1f) * 32767f), short.MinValue, short.MaxValue);

    private static byte ToLevel(float value)
        => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);

    /// <summary>A [-1,1] fraction of full scale around the resting value; full scale is [X], as in the managed writer.</summary>
    private static ushort ToSensor(float? normalized)
        => normalized is null
            ? SensorRest
            : (ushort)Math.Clamp(
                SensorRest + (int)MathF.Round(Math.Clamp(normalized.Value, -1f, 1f) * SensorRest),
                ushort.MinValue,
                ushort.MaxValue);
}
