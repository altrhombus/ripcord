using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Ripcord.Presentation.Consoles;
using Ripcord_App.Accents;
using Ripcord_App.Services;

namespace Ripcord_App.Converters;

/// <summary>
/// The WinUI translation layer for the portable presentation tokens: role → brush, tone → brush, bool →
/// Visibility, glyph → which icon. Brushes are resolved by <c>ThemeResource</c> key; a missing key returns a
/// transparent brush instead of throwing.
/// </summary>
internal static class ThemeBrush
{
    public static Brush Lookup(string key)
        => Application.Current.Resources.TryGetValue(key, out object? value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>
    /// A numeric token, for the properties XAML cannot bind one to. <c>RowDefinition.Height</c> is the case: the
    /// token is an <c>x:Double</c>, the property is a <c>GridLength</c>, and XAML does not convert between them.
    /// It throws when the page loads, not at build. A missing token returns <paramref name="fallback"/>.
    /// </summary>
    public static double LookupDouble(string key, double fallback)
        => Application.Current.Resources.TryGetValue(key, out object? value) && value is double number
            ? number
            : fallback;
}

/// <summary>Vendor accent as a brush, for marks and strokes.</summary>
public sealed partial class AccentRoleToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => AccentResources.Brush(value is AccentRole role ? role : AccentRole.PlayStation);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>Vendor accent as a bare colour, for gradient stops.</summary>
public sealed partial class AccentRoleToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => AccentResources.Color(value is AccentRole role ? role : AccentRole.PlayStation);

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>
/// A status tone as a brush. The keys are the high-contrast-aware system tokens; do not use colour literals.
/// </summary>
public sealed partial class StatusToneToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => ThemeBrush.Lookup((value as StatusTone?) switch
        {
            StatusTone.Positive => "SystemFillColorSuccessBrush",
            StatusTone.Caution => "SystemFillColorCautionBrush",
            // Not a Critical fill: an offline console is a normal state, not an error. See StatusTone.Neutral.
            StatusTone.Neutral => "TextFillColorDisabledBrush",
            _ => "TextFillColorTertiaryBrush",
        });

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>true → Visible.</summary>
public sealed partial class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility.Visible;
}

/// <summary>true → Collapsed.</summary>
public sealed partial class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Visibility.Collapsed;
}

/// <summary>
/// Visible when the glyph matches the <c>ConverterParameter</c> ("Play" or "Wake"), so the two icons in the
/// action row can each bind the single <see cref="ActionGlyph"/> value.
/// </summary>
public sealed partial class ActionGlyphIsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is ActionGlyph glyph
           && Enum.TryParse(parameter as string, ignoreCase: true, out ActionGlyph wanted)
           && glyph == wanted
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>Inverts a bool.</summary>
public sealed partial class NotConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, string language) => value is not true;
}

/// <summary>
/// Full opacity when true, none when false, for an element that fades through its <c>OpacityTransition</c>.
/// </summary>
public sealed partial class ShownOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? 1.0 : 0.0;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
/// <summary>
/// Dims the primary action for a console that did not answer. Dimmed, not removed or disabled: one lost
/// datagram reads exactly like a console that is off.
/// </summary>
public sealed partial class ReachableOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is true ? 1.0 : 0.5;

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>
/// A card's <see cref="CardGeometry"/> as the values its template needs. The <c>ConverterParameter</c> names
/// which value is wanted: <c>Wedge</c>, <c>Margin</c>, <c>NameStyle</c>, <c>StatusStyle</c>,
/// <c>MarkHeight</c>, <c>MarkWidth</c>, <c>ActionLabelWidth</c>.
/// </summary>
public sealed partial class CardGeometryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        CardGeometry g = value is CardGeometry geometry ? geometry : CardMetrics.For(0, consoleCount: 2).Geometry;

        return (parameter as string) switch
        {
            "Wedge" => g.WedgeWidth,
            "Margin" => new Thickness(g.InsetLeft, g.InsetVertical, g.InsetRight, g.InsetVertical),
            "NameStyle" => Application.Current.Resources[g.NameStep switch
            {
                CardNameStep.TitleLarge => "TitleLargeTextBlockStyle",
                CardNameStep.Title => "TitleTextBlockStyle",
                _ => "SubtitleTextBlockStyle",
            }],
            "StatusStyle" => Application.Current.Resources[g.StatusIsBody ? "BodyTextBlockStyle" : "CaptionTextBlockStyle"],
            "MarkHeight" => g.MarkHeight,
            "MarkWidth" => Math.Round(g.MarkHeight * 9 / 16),

            // The action's name sits inside the wedge, clear of its slant, and wraps rather than crossing it.
            "ActionLabelWidth" => Math.Round(g.WedgeWidth * 0.65),

            _ => throw new ArgumentException(
                $"CardGeometryConverter has no answer named '{parameter}'.", nameof(parameter)),
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>
/// The card's density as the visibilities that vary with it. The <c>ConverterParameter</c> names which answer
/// is wanted: <c>ActionLabel</c>, <c>OneLine</c>, <c>Stacked</c>.
/// </summary>
public sealed partial class CardDensityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        CardDensity density = value is CardDensity d ? d : CardDensity.Grid;

        // Sizes, insets and type steps are CardGeometryConverter's.
        return (parameter as string) switch
        {
            // The action's name ("Wake & play" or "Play") shows only at hero density.
            "ActionLabel" => density == CardDensity.Hero ? Visibility.Visible : Visibility.Collapsed,

            // At hero density the status and the last-played caption share a line; below it they stack.
            "OneLine" => density == CardDensity.Hero ? Visibility.Visible : Visibility.Collapsed,
            "Stacked" => density == CardDensity.Hero ? Visibility.Collapsed : Visibility.Visible,

            _ => throw new ArgumentException(
                $"CardDensityConverter has no answer named '{parameter}'.", nameof(parameter)),
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}
