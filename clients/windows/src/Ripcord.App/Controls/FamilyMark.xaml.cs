using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ripcord_App.Controls;

/// <summary>
/// The dash trail from the Ripcord mark, tinted to a console vendor's accent. brand/README.md has the
/// vendor-to-colour mapping.
/// </summary>
public sealed partial class FamilyMark : UserControl
{
    public FamilyMark()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The colour to draw the trail in, normally <c>AccentResources.Brush(family.Accent)</c>. No default: a
    /// caller with no family sets a <c>ThemeResource</c> in markup, which tracks the theme.
    /// </summary>
    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent),
        typeof(Brush),
        typeof(FamilyMark),
        new PropertyMetadata(null));
}
