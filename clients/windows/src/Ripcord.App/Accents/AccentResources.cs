using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Ripcord.Presentation.Consoles;
using Ripcord_App.Services;

namespace Ripcord_App.Accents;

/// <summary>
/// Maps a portable <see cref="AccentRole"/> onto this front end's palette, by resource key from
/// <c>Styles/Ripcord.Tokens.xaml</c>: a <see cref="Brush"/> for fills and strokes, a bare <c>Color</c> for
/// gradient stops.
/// </summary>
internal static class AccentResources
{
    /// <summary>The brush-resource key for a role.</summary>
    public static string BrushKey(AccentRole role) => role switch
    {
        AccentRole.Xbox => "RipcordXboxAccentBrush",
        AccentRole.Nintendo => "RipcordNintendoAccentBrush",
        _ => "RipcordPlayStationAccentBrush",
    };

    /// <summary>The colour-resource key for a role.</summary>
    public static string ColorKey(AccentRole role) => role switch
    {
        AccentRole.Xbox => "RipcordXboxAccentColor",
        AccentRole.Nintendo => "RipcordNintendoAccentColor",
        _ => "RipcordPlayStationAccentColor",
    };

    /// <summary>The vendor accent as a brush. In high contrast this is a system brush instead.</summary>
    public static Brush Brush(AccentRole role) => AppEffects.HighContrast
        ? (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
        : (Brush)Application.Current.Resources[BrushKey(role)];

    /// <summary>
    /// The same accent as a bare colour, for gradient stops. High contrast is handled by the wash opacity going
    /// to zero, not here.
    /// </summary>
    public static Windows.UI.Color Color(AccentRole role)
        => (Windows.UI.Color)Application.Current.Resources[ColorKey(role)];
}
