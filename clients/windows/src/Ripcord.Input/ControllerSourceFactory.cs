using System.Runtime.Versioning;

namespace Ripcord.Input;

/// <summary>
/// Builds the app's controller source: a composite of every input engine. The DualSense raw-HID engine
/// recovers the PS button, touchpad and real triggers that Windows.Gaming.Input hides; the GameInput engine
/// covers standard pads (Xbox, the ROG Ally X's built-in controller, 8BitDo in XInput mode) and a DualSense's
/// basics. A DualSense is read by both engines at once, and the composite's merge makes the duplicate a no-op.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ControllerSourceFactory
{
    /// <summary>
    /// Every engine, running together. DualSenseHidControllerSource is constructed without consulting
    /// IsPresent(): it polls for its device to appear, which gives hot-plug.
    /// </summary>
    public static IControllerSource Create()
        => new CompositeControllerSource(
            new DualSenseHidControllerSource(),
            new GameInputControllerSource());
}
