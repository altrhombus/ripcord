using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Ripcord_App.Services;

namespace Ripcord_App.Controls;

/// <summary>
/// The play wedge: the slanted zone at a card's trailing edge that carries the primary action. The XAML has
/// the geometry and its source in <c>brand/*.svg</c>.
/// </summary>
public sealed partial class PlayWedge : UserControl
{
    /// <summary>
    /// The slant, as a fraction of the wedge's height: 28/176, the mark's own proportion. A ratio, so the
    /// angle is the same at every size.
    /// </summary>
    private const double SlantRatio = 28.0 / 176.0;

    /// <summary>The play mark's height, as a fraction of the wedge's.</summary>
    private const double MarkRatio = 36.0 / 176.0;

    public PlayWedge()
    {
        InitializeComponent();

        // The bleed depends on a system setting, so it is re-decided when that changes. AppEffects.Changed is
        // static: subscribe on Loaded and release on Unloaded, or a recycled card keeps the page alive.
        Loaded += (_, _) =>
        {
            AppEffects.Changed += UpdateRim;
            UpdateRim();
        };

        Unloaded += (_, _) => AppEffects.Changed -= UpdateRim;
    }

    /// <summary>
    /// Rebuilds the zone for the size given. Built in code because neither Viewbox stretch mode fits: Uniform
    /// letterboxes and Fill changes the slant with the aspect ratio.
    /// </summary>
    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = e.NewSize.Width;
        double h = e.NewSize.Height;

        if (w <= 0 || h <= 0)
        {
            return;
        }

        double slant = h * SlantRatio;

        // The plane: the closed quadrilateral.
        var plane = new PathFigure { StartPoint = new Point(slant, 0), IsClosed = true, IsFilled = true };
        plane.Segments.Add(new LineSegment { Point = new Point(w, 0) });
        plane.Segments.Add(new LineSegment { Point = new Point(w, h) });
        plane.Segments.Add(new LineSegment { Point = new Point(0, h) });

        var planeGeometry = new PathGeometry();
        planeGeometry.Figures.Add(plane);
        Zone.Data = planeGeometry;

        // The bleed takes the same plane, in its own geometry object, so the falloff stays behind the diagonal.
        var bleedPlane = new PathFigure { StartPoint = new Point(slant, 0), IsClosed = true, IsFilled = true };
        bleedPlane.Segments.Add(new LineSegment { Point = new Point(w, 0) });
        bleedPlane.Segments.Add(new LineSegment { Point = new Point(w, h) });
        bleedPlane.Segments.Add(new LineSegment { Point = new Point(0, h) });

        var bleedGeometry = new PathGeometry();
        bleedGeometry.Figures.Add(bleedPlane);
        Bleed.Data = bleedGeometry;

        // The rim: the leading diagonal alone, as an open figure. Stroking the plane would outline the three
        // straight sides too.
        var edge = new PathFigure { StartPoint = new Point(slant, 0), IsClosed = false };
        edge.Segments.Add(new LineSegment { Point = new Point(0, h) });

        var edgeGeometry = new PathGeometry();
        edgeGeometry.Figures.Add(edge);
        Rim.Data = edgeGeometry;

        // Centre the mark in the parallel part of the zone, past the slant.
        MarkBox.Height = h * MarkRatio;
        MarkBox.Margin = new Thickness(slant, 0, 0, 0);
    }

    /// <summary>
    /// The family accent the zone is drawn in when the console can be reached. No default, as with
    /// <see cref="FamilyMark.Accent"/>: the caller supplies it in markup.
    /// </summary>
    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent),
        typeof(Brush),
        typeof(PlayWedge),
        new PropertyMetadata(null, OnFillInputChanged));

    /// <summary>The neutral used when <see cref="Muted"/>. Set by the caller in markup so it tracks the theme.</summary>
    public Brush MutedAccent
    {
        get => (Brush)GetValue(MutedAccentProperty);
        set => SetValue(MutedAccentProperty, value);
    }

    public static readonly DependencyProperty MutedAccentProperty = DependencyProperty.Register(
        nameof(MutedAccent),
        typeof(Brush),
        typeof(PlayWedge),
        new PropertyMetadata(null, OnFillInputChanged));

    /// <summary>The colour of the play triangle, normally the card's fill.</summary>
    public Brush MarkFill
    {
        get => (Brush)GetValue(MarkFillProperty);
        set => SetValue(MarkFillProperty, value);
    }

    public static readonly DependencyProperty MarkFillProperty = DependencyProperty.Register(
        nameof(MarkFill),
        typeof(Brush),
        typeof(PlayWedge),
        new PropertyMetadata(null));

    /// <summary>
    /// True when the console did not answer. The wedge is drawn muted, never removed: the action stays
    /// available (<c>docs/design.md</c>).
    /// </summary>
    public bool Muted
    {
        get => (bool)GetValue(MutedProperty);
        set => SetValue(MutedProperty, value);
    }

    public static readonly DependencyProperty MutedProperty = DependencyProperty.Register(
        nameof(Muted),
        typeof(bool),
        typeof(PlayWedge),
        new PropertyMetadata(false, OnFillInputChanged));

    /// <summary>The plane's brush. Supplied by the caller in markup so it tracks the theme.</summary>
    public Brush FacetFill
    {
        get => (Brush)GetValue(FacetFillProperty);
        set => SetValue(FacetFillProperty, value);
    }

    public static readonly DependencyProperty FacetFillProperty = DependencyProperty.Register(
        nameof(FacetFill),
        typeof(Brush),
        typeof(PlayWedge),
        new PropertyMetadata(null));

    /// <summary>
    /// The brush the rim is stroked with: <see cref="MutedAccent"/> when <see cref="Muted"/>, otherwise
    /// <see cref="Accent"/>. Read-only.
    /// </summary>
    public Brush? RimBrush
    {
        get => (Brush?)GetValue(RimBrushProperty);
        private set => SetValue(RimBrushProperty, value);
    }

    public static readonly DependencyProperty RimBrushProperty = DependencyProperty.Register(
        nameof(RimBrush),
        typeof(Brush),
        typeof(PlayWedge),
        new PropertyMetadata(null));

    /// <summary>
    /// The family accent as a bare colour, for the bleed's gradient stops, which take a
    /// <see cref="Windows.UI.Color"/> and not a <see cref="Brush"/>.
    /// </summary>
    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
        nameof(AccentColor),
        typeof(Color),
        typeof(PlayWedge),
        new PropertyMetadata(default(Color), OnFillInputChanged));

    /// <summary>How far the bleed reaches into the plane, as a fraction of the wedge's width.</summary>
    private const double BleedFraction = 0.55;

    /// <summary>
    /// The accent's opacity where it meets the rim: at rest, under the pointer and pressed. It falls to
    /// nothing across the bleed in every case.
    /// </summary>
    private const byte BleedAlphaRest = 0x24;

    private const byte BleedAlphaHot = 0x3A;

    private const byte BleedAlphaDown = 0x60;

    /// <summary>The pointer is over the card this wedge belongs to.</summary>
    public bool IsHot
    {
        get => (bool)GetValue(IsHotProperty);
        set => SetValue(IsHotProperty, value);
    }

    public static readonly DependencyProperty IsHotProperty = DependencyProperty.Register(
        nameof(IsHot),
        typeof(bool),
        typeof(PlayWedge),
        new PropertyMetadata(false, OnFillInputChanged));

    /// <summary>
    /// The card is being pressed. Do not clear it before the connect animation runs, or the card snaps back
    /// to rest a frame before it lifts.
    /// </summary>
    public bool IsDown
    {
        get => (bool)GetValue(IsDownProperty);
        set => SetValue(IsDownProperty, value);
    }

    public static readonly DependencyProperty IsDownProperty = DependencyProperty.Register(
        nameof(IsDown),
        typeof(bool),
        typeof(PlayWedge),
        new PropertyMetadata(false, OnFillInputChanged));

    private static void OnFillInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((PlayWedge)d).UpdateRim();

    private void UpdateRim()
    {
        RimBrush = Muted ? MutedAccent : Accent;

        // No bleed on a muted wedge, and none in high contrast. The rim's brush already resolves to a system
        // brush there, but the bleed takes a bare Color, so it is suppressed here through AccentWashOpacity.
        if (Muted || AppEffects.AccentWashOpacity(1.0) == 0)
        {
            Bleed.Fill = null;
            return;
        }

        // Horizontal, not perpendicular to the rim: the slant is about nine degrees off vertical.
        var bleed = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(BleedFraction, 0),
        };

        bleed.GradientStops.Add(new GradientStop
        {
            Offset = 0,
            Color = Color.FromArgb(Alpha(), AccentColor.R, AccentColor.G, AccentColor.B),
        });
        bleed.GradientStops.Add(new GradientStop
        {
            Offset = 1,
            Color = Color.FromArgb(0, AccentColor.R, AccentColor.G, AccentColor.B),
        });

        Bleed.Fill = bleed;
    }

    /// <summary>
    /// How strongly the bleed shows for the card's state. Press outranks hover; focus does not change it.
    /// </summary>
    private byte Alpha() => IsDown ? BleedAlphaDown : IsHot ? BleedAlphaHot : BleedAlphaRest;
}
