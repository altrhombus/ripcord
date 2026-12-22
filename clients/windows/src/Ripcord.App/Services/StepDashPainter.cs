using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI.ViewManagement;

namespace Ripcord_App.Services;

/// <summary>
/// Paints the three-dash step trail on Add a console and the first-run setup. In high contrast the accent-filled,
/// dimmed dashes would disappear, so a reached step is filled in the theme's highlight colour, a step to come
/// is an outline in its text colour, and nothing is translucent. Outside high contrast everything set here is
/// cleared and the dashes fall back to RipcordStepDashStyle.
/// </summary>
internal static class StepDashPainter
{
    /// <summary>How visible a step not yet reached is, outside high contrast.</summary>
    private const double Unreached = 0.2;

    public static void Paint(int reached, params Rectangle[] dashes)
    {
        bool contrast = AppEffects.HighContrast;
        UISettings? colours = contrast ? new UISettings() : null;

        for (int i = 0; i < dashes.Length; i++)
        {
            Rectangle dash = dashes[i];
            bool done = i + 1 <= reached;

            if (colours is null)
            {
                dash.ClearValue(Shape.FillProperty);
                dash.ClearValue(Shape.StrokeProperty);
                dash.ClearValue(Shape.StrokeThicknessProperty);
                dash.Opacity = done ? 1.0 : Unreached;
                continue;
            }

            var highlight = new SolidColorBrush(colours.UIElementColor(UIElementType.Highlight));
            var text = new SolidColorBrush(colours.UIElementColor(UIElementType.WindowText));

            dash.Opacity = 1.0;
            dash.Fill = done ? highlight : null;
            dash.Stroke = done ? highlight : text;
            dash.StrokeThickness = 1;
        }
    }
}
