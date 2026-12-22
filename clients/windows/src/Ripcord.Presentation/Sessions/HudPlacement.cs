namespace Ripcord.Presentation.Sessions;

/// <summary>Where the full instrument panel sits, given how the video fits the window.</summary>
public enum DiagnosticsPlacement
{
    /// <summary>In the pillarbox beside the picture. Nothing is covered.</summary>
    Rail,

    /// <summary>In the letterbox bar beneath the picture. Nothing is covered.</summary>
    Sheet,

    /// <summary>Over the picture, when there is no bar large enough.</summary>
    Overlay,
}

/// <summary>The panel's placement and the dead space it has to work with.</summary>
/// <param name="Placement">Where it goes.</param>
/// <param name="PillarWidth">Width of one pillarbox bar, in the same units as the viewport.</param>
/// <param name="BarHeight">Height of one letterbox bar.</param>
public readonly record struct HudLayout(DiagnosticsPlacement Placement, double PillarWidth, double BarHeight);

/// <summary>
/// Decides where the full instrument panel goes: in a pillarbox or letterbox bar when one is large enough,
/// over the picture otherwise.
/// </summary>
public static class HudPlacement
{
    /// <summary>
    /// Narrowest pillar the rail will accept; below it the rail's labels would wrap. A 16:9 picture leaves
    /// 440 per side on 3440×1440 and 320 on 2560×1080.
    /// </summary>
    public const double RailMinimumWidth = 300;

    /// <summary>
    /// Shortest letterbox bar the sheet will accept: roughly what its four column groups need without
    /// scrolling. A 1280×800 handheld leaves 40 px at each end of a 16:9 picture, so it overlays.
    /// </summary>
    public const double SheetMinimumHeight = 200;

    /// <summary>
    /// Where the panel goes for a given viewport and video size. The picture is scaled uniformly to fit, so a
    /// window is pillarboxed or letterboxed, never both: the order of the two tests is not a preference.
    /// Returns <see cref="DiagnosticsPlacement.Overlay"/> with zero bars while there is no picture.
    /// </summary>
    /// <param name="viewportWidth">Width available to the stream layer.</param>
    /// <param name="viewportHeight">Height available to the stream layer.</param>
    /// <param name="videoWidth">Decoded picture width. Zero while no frame has arrived.</param>
    /// <param name="videoHeight">Decoded picture height.</param>
    public static HudLayout For(
        double viewportWidth, double viewportHeight, double videoWidth, double videoHeight)
    {
        // No picture yet, or a degenerate viewport.
        if (!IsPositive(viewportWidth) || !IsPositive(viewportHeight)
            || !IsPositive(videoWidth) || !IsPositive(videoHeight))
        {
            return new HudLayout(DiagnosticsPlacement.Overlay, 0, 0);
        }

        // Scaled to fit, preserving aspect: one axis fills the viewport, the other leaves an equal bar at each end.
        double scale = Math.Min(viewportWidth / videoWidth, viewportHeight / videoHeight);
        double shownWidth = videoWidth * scale;
        double shownHeight = videoHeight * scale;

        double pillar = Math.Max(0, (viewportWidth - shownWidth) / 2);
        double bar = Math.Max(0, (viewportHeight - shownHeight) / 2);

        DiagnosticsPlacement placement = pillar >= RailMinimumWidth
            ? DiagnosticsPlacement.Rail
            : bar >= SheetMinimumHeight
                ? DiagnosticsPlacement.Sheet
                : DiagnosticsPlacement.Overlay;

        return new HudLayout(placement, pillar, bar);
    }

    private static bool IsPositive(double value) => value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
}
