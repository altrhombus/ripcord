using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Ripcord_App.Services;

namespace Ripcord_App.Controls;

/// <summary>
/// The Ripcord mark used as a connect indicator: the wedge lit throughout, and one dash lighting per phase
/// reached.
/// </summary>
public sealed partial class ConnectMark : UserControl
{
    /// <summary>The opacity of an unreached dash.</summary>
    private const double Unlit = 0.22;

    public ConnectMark()
    {
        InitializeComponent();

        // Stop the breath on unload, or the running storyboard keeps the mark alive.
        Unloaded += (_, _) => Breathe(null);
    }

    /// <summary>The console's accent, for the trail. The caller resolves it for high contrast.</summary>
    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent),
        typeof(Brush),
        typeof(ConnectMark),
        new PropertyMetadata(null, OnVisualChanged));

    /// <summary>The wedge's colour: the app's own, not a vendor's.</summary>
    public Brush WedgeFill
    {
        get => (Brush)GetValue(WedgeFillProperty);
        set => SetValue(WedgeFillProperty, value);
    }

    public static readonly DependencyProperty WedgeFillProperty = DependencyProperty.Register(
        nameof(WedgeFill),
        typeof(Brush),
        typeof(ConnectMark),
        new PropertyMetadata(null, OnVisualChanged));

    /// <summary>
    /// How many dashes are lit: 0 before the sequence starts, 3 when it is through. Out-of-range values are
    /// clamped, never rejected.
    /// </summary>
    public int Reached
    {
        get => (int)GetValue(ReachedProperty);
        set => SetValue(ReachedProperty, value);
    }

    public static readonly DependencyProperty ReachedProperty = DependencyProperty.Register(
        nameof(Reached),
        typeof(int),
        typeof(ConnectMark),
        new PropertyMetadata(0, OnVisualChanged));

    /// <summary>
    /// Whether the dash for the phase in progress breathes (a slow fade down and back), to show a long wait
    /// has not stalled. With Windows' animation effects off the dash is simply lit.
    /// </summary>
    public bool Breathing
    {
        get => (bool)GetValue(BreathingProperty);
        set => SetValue(BreathingProperty, value);
    }

    public static readonly DependencyProperty BreathingProperty = DependencyProperty.Register(
        nameof(Breathing),
        typeof(bool),
        typeof(ConnectMark),
        new PropertyMetadata(false, OnVisualChanged));

    /// <summary>How low the breathing dash fades. Kept well above <see cref="Unlit"/>.</summary>
    private const double BreathLow = 0.45;


    private Storyboard? _breath;
    private Rectangle? _breathing;

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ConnectMark)d).Paint();

    private void Paint()
    {
        Wedge.Fill = WedgeFill;

        DashOne.Fill = Accent;
        DashTwo.Fill = Accent;
        DashThree.Fill = Accent;

        DashOne.Opacity = Reached >= 1 ? 1.0 : Unlit;
        DashTwo.Opacity = Reached >= 2 ? 1.0 : Unlit;
        DashThree.Opacity = Reached >= 3 ? 1.0 : Unlit;

        Breathe(Breathing && AppMotion.Enabled ? CurrentDash() : null);
    }

    private Rectangle? CurrentDash() => Math.Clamp(Reached, 0, 3) switch
    {
        1 => DashOne,
        2 => DashTwo,
        3 => DashThree,
        _ => null,
    };

    /// <summary>
    /// Starts breathing on <paramref name="dash"/>, or stops on null. A dash already breathing is left alone.
    /// </summary>
    private void Breathe(Rectangle? dash)
    {
        if (ReferenceEquals(dash, _breathing))
        {
            return;
        }

        _breath?.Stop();
        _breath = null;
        _breathing = dash;

        if (dash is null)
        {
            return;
        }

        var fade = new DoubleAnimation
        {
            From = 1.0,
            To = BreathLow,
            // Half a breath (RipcordDurationBreath); a full cycle is about 1.2 s.
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };

        Storyboard.SetTarget(fade, dash);
        Storyboard.SetTargetProperty(fade, "Opacity");

        _breath = new Storyboard();
        _breath.Children.Add(fade);
        _breath.Begin();
    }
}
