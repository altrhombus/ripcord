using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Ripcord_App.Controls;

/// <summary>
/// The Ripcord wordmark, as outlines, from <c>brand/ripcord-wordmark.svg</c>. Never shown without the mark.
/// </summary>
public sealed partial class RipcordWordmark : UserControl
{
    public RipcordWordmark()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The word's colour. No default: the caller supplies it in markup as a <c>ThemeResource</c> so it follows
    /// the theme (<c>brand/README.md</c>: graphite on light grounds, white on dark). Named <c>Ink</c> because
    /// a <see cref="UserControl"/>'s own <c>Foreground</c> inherits from the parent.
    /// </summary>
    public Brush Ink
    {
        get => (Brush)GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        nameof(Ink),
        typeof(Brush),
        typeof(RipcordWordmark),
        new PropertyMetadata(null));
}
