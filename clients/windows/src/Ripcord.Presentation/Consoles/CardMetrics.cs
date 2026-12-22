namespace Ripcord.Presentation.Consoles;

/// <summary>How large a console card is drawn, and so how much it shows.</summary>
public enum CardDensity
{
    /// <summary>The grid card: several consoles.</summary>
    Grid,

    /// <summary>The grid card at a wide viewport: same content, larger card.</summary>
    Roomy,

    /// <summary>The one-console layout. The card names its own action and puts status and last-played on one line.</summary>
    Hero,
}

/// <summary>The cell size, column cap and density for the console grid.</summary>
/// <param name="Density">The card's density.</param>
/// <param name="CellWidth">
/// <c>ItemsWrapGrid.ItemWidth</c>. The cell includes the gutter, so the visible card is
/// <see cref="CardMetrics.Gutter"/> smaller in each axis.
/// </param>
/// <param name="CellHeight"><c>ItemsWrapGrid.ItemHeight</c>, on the same terms.</param>
/// <param name="MaxColumns"><c>ItemsWrapGrid.MaximumRowsOrColumns</c>.</param>
/// <param name="ShowAddTile">Whether the "add a console" tile is in the collection. False at <see cref="CardDensity.Hero"/>.</param>
/// <param name="Geometry">How the card inside the cell is drawn.</param>
public readonly record struct CardLayout(
    CardDensity Density,
    double CellWidth,
    double CellHeight,
    int MaxColumns,
    bool ShowAddTile,
    CardGeometry Geometry);

/// <summary>Which step of the platform's type ramp the console's name takes.</summary>
public enum CardNameStep
{
    Subtitle,
    Title,
    TitleLarge,
}

/// <summary>How a card is drawn at its size: the wedge, the insets and the type steps.</summary>
/// <param name="CardWidth">The visible card, without the gutter.</param>
/// <param name="WedgeWidth">The play wedge.</param>
/// <param name="InsetLeft">Space between the card's leading edge and its text.</param>
/// <param name="InsetRight">The text column's trailing inset, which clears the wedge.</param>
/// <param name="InsetVertical">Space above and below the text.</param>
/// <param name="NameStep">The console name's step on the type ramp.</param>
/// <param name="StatusIsBody">True when the status line is Body instead of Caption.</param>
/// <param name="MarkHeight">The family mark's height; its width follows the mark's 9 : 16.</param>
public readonly record struct CardGeometry(
    double CardWidth,
    double WedgeWidth,
    double InsetLeft,
    double InsetRight,
    double InsetVertical,
    CardNameStep NameStep,
    bool StatusIsBody,
    double MarkHeight);

/// <summary>
/// Lays out the console grid from the viewport and the number of consoles. The one-console hero is the same
/// card at a third density, not a separate panel. The type ramp is the platform's; only the card sizes change
/// here.
/// </summary>
public static class CardMetrics
{
    /// <summary>
    /// The gutter each container carries as <c>Margin="0,0,12,12"</c>. <c>ItemsWrapGrid</c> has no spacing of
    /// its own, so the gutter is inside the cell.
    /// </summary>
    public const double Gutter = 12;

    /// <summary>The dense cell: a 280×176 card inside a 292×188 cell.</summary>
    public const double GridCellWidth = 292;

    /// <summary>See <see cref="GridCellWidth"/>.</summary>
    public const double GridCellHeight = 188;

    /// <summary>
    /// The roomy cell: a 348×220 card inside a 360×232 cell. Sized so a two-line console name, the status
    /// row and the last-played caption all fit the text column.
    /// </summary>
    public const double RoomyCellWidth = 360;

    /// <summary>See <see cref="RoomyCellWidth"/>.</summary>
    public const double RoomyCellHeight = 232;

    /// <summary>
    /// The hero's share of the page width, clamped to <see cref="HeroMinCardWidth"/> and
    /// <see cref="HeroMaxCardWidth"/>.
    /// </summary>
    public const double HeroShare = 0.5;

    /// <summary>The smallest hero, which fits the 640 px window.</summary>
    public const double HeroMinCardWidth = 440;

    /// <summary>The largest hero.</summary>
    public const double HeroMaxCardWidth = 880;

    /// <summary>The hero's width to height, held as it grows.</summary>
    public const double HeroAspect = 520.0 / 176.0;

    /// <summary>The hero is never shorter than the grid card.</summary>
    public const double HeroMinCardHeight = 176;

    /// <summary>
    /// The hero width at which its text steps up the type ramp: the name from Title to Title Large, the status
    /// from Caption to Body.
    /// </summary>
    public const double HeroLargeTypeWidth = 720;

    /// <summary>The page's padding each side, which the hero must fit inside.</summary>
    public const double PagePadding = 24;

    /// <summary>The wedge's share of the hero's width.</summary>
    public const double WedgeShare = 0.35;

    /// <summary>
    /// The part of a card's height that is text at 100% text size; the cell grows by this times the extra text
    /// scale. Approximate.
    /// </summary>
    public const double TextHeight = 100;

    /// <summary>
    /// The viewport width at which the grid card steps up to <see cref="CardDensity.Roomy"/>: a maximised
    /// desktop window, or a 1080p television at 100% scale.
    /// </summary>
    public const double WideViewportWidth = 1920;

    /// <summary>Below this the grid takes one column.</summary>
    public const double SingleColumnWidth = 640;

    /// <summary>Below this the grid is capped at two columns. The standard Windows breakpoint.</summary>
    public const double TwoColumnWidth = 1008;

    /// <summary>Lays out the grid.</summary>
    /// <param name="viewportWidth">Width available to the page, in effective pixels.</param>
    /// <param name="consoleCount">
    /// Paired consoles, not counting the add tile. Zero or one returns the hero layout.
    /// </param>
    /// <param name="textScale">Windows' text size, 1.0 to 2.25. The cell's height grows with it.</param>
    /// <param name="columnWidth">The page column's width inside its padding, which caps the hero.</param>
    public static CardLayout For(
        double viewportWidth, int consoleCount, double textScale = 1.0, double columnWidth = double.PositiveInfinity)
    {
        double extra = TextHeight * (Math.Clamp(textScale, 1.0, 3.0) - 1.0);

        // One console is the hero at every viewport width.
        if (consoleCount <= 1)
        {
            return Hero(viewportWidth, columnWidth, extra);
        }

        bool roomy = viewportWidth >= WideViewportWidth;

        double cellWidth = roomy ? RoomyCellWidth : GridCellWidth;
        double cellHeight = (roomy ? RoomyCellHeight : GridCellHeight) + extra;

        // Capped for readability: ItemsWrapGrid would fit two columns below SingleColumnWidth.
        int maxColumns = viewportWidth switch
        {
            > 0 and < SingleColumnWidth => 1,
            >= SingleColumnWidth and < TwoColumnWidth => 2,
            _ => int.MaxValue,
        };

        CardDensity density = roomy ? CardDensity.Roomy : CardDensity.Grid;

        return new CardLayout(
            density,
            cellWidth,
            cellHeight,
            maxColumns,
            ShowAddTile: true,
            Geometry: roomy
                ? new CardGeometry(cellWidth - Gutter, WedgeWidth(density), 20, 124, 18, CardNameStep.Subtitle, false, 16)
                : new CardGeometry(cellWidth - Gutter, WedgeWidth(density), 16, 84, 14, CardNameStep.Subtitle, false, 16));
    }

    /// <summary>The one-console card, sized from the page.</summary>
    private static CardLayout Hero(double viewportWidth, double columnWidth, double extraTextHeight)
    {
        // Inside the page's padding and its column, and inside the cell's own gutter.
        double room = Math.Max(0, Math.Min(viewportWidth - (2 * PagePadding), columnWidth) - Gutter);
        double card = Math.Clamp(viewportWidth * HeroShare, HeroMinCardWidth, HeroMaxCardWidth);

        // Never wider than the room, and never below 75% of the minimum, even at a first measure of zero.
        card = Math.Round(Math.Max(Math.Min(card, room), HeroMinCardWidth * 0.75));

        double height = Math.Round(Math.Max(HeroMinCardHeight, card / HeroAspect));
        bool large = card >= HeroLargeTypeWidth;

        var geometry = new CardGeometry(
            CardWidth: card,
            WedgeWidth: Math.Round(card * WedgeShare),
            InsetLeft: large ? 36 : 28,
            InsetRight: Math.Round(card * WedgeShare) + 16,
            InsetVertical: large ? 32 : 24,
            NameStep: large ? CardNameStep.TitleLarge : CardNameStep.Title,
            StatusIsBody: large,
            MarkHeight: large ? 20 : 16);

        return new CardLayout(
            CardDensity.Hero,
            card + Gutter,
            height + Gutter + extraTextHeight,
            MaxColumns: 1,
            ShowAddTile: false,
            geometry);
    }

    /// <summary>
    /// The wedge's width for a density. The slant is a ratio of the wedge's height, so the diagonal's angle is
    /// the same at every size.
    /// </summary>
    public static double WedgeWidth(CardDensity density) => density switch
    {
        // The hero's width on a 520 card; For() scales it by WedgeShare.
        CardDensity.Hero => 184,
        CardDensity.Roomy => 112,
        _ => 72,
    };
}
