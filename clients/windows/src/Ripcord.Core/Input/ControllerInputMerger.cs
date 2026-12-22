namespace Ripcord.Core.Input;

/// <summary>
/// Applies a gamepad remap, and merges a pad frame with a keyboard frame into the single frame the session
/// sends. Each frame is absolute state, not a delta, so the latest of each source is combined: forwarding
/// whichever spoke last would let a resting pad cancel a held key.
/// </summary>
public static class ControllerInputMerger
{
    /// <summary>
    /// Relabel buttons through <paramref name="remap"/>. Absent entries pass through, so a device only needs
    /// entries for the buttons it gets wrong.
    /// </summary>
    public static ControllerStateFrame ApplyRemap(
        ControllerStateFrame frame, IReadOnlyDictionary<ControllerButtons, ControllerButtons> remap)
    {
        if (remap.Count == 0)
        {
            return frame;
        }

        ControllerButtons remapped = ControllerButtons.None;
        for (int bit = 0; bit < 32; bit++)
        {
            var flag = (ControllerButtons)(1u << bit);
            if ((frame.Buttons & flag) == 0)
            {
                continue;
            }

            // Reads the original frame for every bit, so a swap (South->East, East->South) works.
            remapped |= remap.TryGetValue(flag, out ControllerButtons target) ? target : flag;
        }

        return frame with { Buttons = remapped };
    }

    /// <summary>
    /// Combine two frames. Buttons are OR-ed; axes take whichever source is further from centre. The timestamp is
    /// the later of the two.
    /// </summary>
    public static ControllerStateFrame Merge(ControllerStateFrame a, ControllerStateFrame b) => new(
        Math.Max(a.TimestampTicks, b.TimestampTicks),
        a.Buttons | b.Buttons,
        FurtherFromCentre(a.LeftStickX, b.LeftStickX),
        FurtherFromCentre(a.LeftStickY, b.LeftStickY),
        FurtherFromCentre(a.RightStickX, b.RightStickX),
        FurtherFromCentre(a.RightStickY, b.RightStickY),
        Math.Max(a.LeftTrigger, b.LeftTrigger),
        Math.Max(a.RightTrigger, b.RightTrigger),
        // Motion and touch come only from real hardware, so take whichever frame has them.
        a.Gyro ?? b.Gyro,
        a.Accel ?? b.Accel,
        a.Touchpad ?? b.Touchpad);

    /// <summary>Add on-screen ("virtual") buttons to a frame. Additive, never replacing.</summary>
    public static ControllerStateFrame WithVirtualButtons(ControllerStateFrame frame, ControllerButtons virtualButtons)
        => virtualButtons == ControllerButtons.None
            ? frame
            : frame with { Buttons = frame.Buttons | virtualButtons };

    private static float FurtherFromCentre(float a, float b) => MathF.Abs(a) >= MathF.Abs(b) ? a : b;
}
