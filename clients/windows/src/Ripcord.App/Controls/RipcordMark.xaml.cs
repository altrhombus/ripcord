using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Ripcord_App.Services;

namespace Ripcord_App.Controls;

/// <summary>
/// The full Ripcord mark: the play wedge and its three trailing dashes, from
/// <c>brand/ripcord-mark-ondark.svg</c>. Distinct from <see cref="FamilyMark"/>.
/// </summary>
public sealed partial class RipcordMark : UserControl
{
    // The dashes' own brushes (the three vendors' accents), restored when a contrast theme goes off.
    private readonly Brush[] _trailAccents;

    public RipcordMark()
    {
        InitializeComponent();
        _trailAccents = [TrailOne.Fill, TrailTwo.Fill, TrailThree.Fill];

        Loaded += (_, _) =>
        {
            ApplyContrast();
            AppEffects.Changed += ApplyContrast;
        };
        Unloaded += (_, _) => AppEffects.Changed -= ApplyContrast;
    }

    /// <summary>
    /// In a contrast theme the dashes take the wedge's colour, since the brand accents have no contrast
    /// variant.
    /// </summary>
    private void ApplyContrast()
    {
        bool contrast = AppEffects.HighContrast;
        TrailOne.Fill = contrast ? WedgeFill : _trailAccents[0];
        TrailTwo.Fill = contrast ? WedgeFill : _trailAccents[1];
        TrailThree.Fill = contrast ? WedgeFill : _trailAccents[2];
    }

    /// <summary>
    /// The wedge's colour. No default: the caller supplies it in markup as a <c>ThemeResource</c> so it
    /// follows the theme (<c>brand/README.md</c>: white on dark grounds, near-black on light).
    /// </summary>
    public Brush WedgeFill
    {
        get => (Brush)GetValue(WedgeFillProperty);
        set => SetValue(WedgeFillProperty, value);
    }

    public static readonly DependencyProperty WedgeFillProperty = DependencyProperty.Register(
        nameof(WedgeFill),
        typeof(Brush),
        typeof(RipcordMark),
        new PropertyMetadata(null));

    /// <summary>
    /// Hides the parts ahead of an <see cref="Assemble"/> that waits for the page to load, so the finished
    /// mark does not paint first and flicker.
    /// </summary>
    public void HideUntilAssembled()
    {
        if (!AppMotion.Enabled)
        {
            return;
        }

        WedgePart.Opacity = 0;
        TrailOne.Opacity = 0;
        TrailTwo.Opacity = 0;
        TrailThree.Opacity = 0;
    }

    /// <summary>
    /// Animates the mark assembling: the wedge first, then the trail one dash at a time (design.md's
    /// celebration). Each part enters in RipcordDurationStateChange on RipcordEaseEnter, the dashes staggered
    /// by half that. Does nothing with Windows' animation effects off.
    /// </summary>
    public void Assemble()
    {
        if (!AppMotion.Enabled)
        {
            return;
        }

        TimeSpan step = AppMotion.Duration("RipcordDurationStateChange");
        KeySpline ease = AppMotion.Ease("RipcordEaseEnter");

        var board = new Storyboard();

        // The wedge comes in from a little behind where it lands; the dashes come out from under it.
        Enter(board, WedgePart, WedgeShift, from: -6, TimeSpan.Zero, step, ease);
        TimeSpan half = TimeSpan.FromTicks(step.Ticks / 2);
        Enter(board, TrailTwo, TrailTwoShift, from: 8, step, step, ease);
        Enter(board, TrailOne, TrailOneShift, from: 8, step + half, step, ease);
        Enter(board, TrailThree, TrailThreeShift, from: 8, step + half + half, step, ease);

        board.Begin();
    }

    /// <summary>
    /// One part entering: hidden until <paramref name="begin"/>, then fading in as it slides <paramref name="from"/>
    /// to its place. Shared with the card's arrival in ConsolesPage.
    /// </summary>
    internal static void Enter(
        Storyboard board, UIElement part, TranslateTransform shift, double from, TimeSpan begin, TimeSpan length, KeySpline ease)
    {
        // Hidden until its turn.
        part.Opacity = 0;

        board.Children.Add(Animate(part, "Opacity", 0, 1, begin, length, ease));
        board.Children.Add(Animate(shift, "X", from, 0, begin, length, ease));
    }

    private static DoubleAnimationUsingKeyFrames Animate(
        DependencyObject target, string property, double from, double to, TimeSpan begin, TimeSpan length, KeySpline ease)
    {
        var animation = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.Zero, FillBehavior = FillBehavior.HoldEnd };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(begin), Value = from });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(begin + length),
            Value = to,
            KeySpline = new KeySpline { ControlPoint1 = ease.ControlPoint1, ControlPoint2 = ease.ControlPoint2 },
        });

        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        return animation;
    }

}