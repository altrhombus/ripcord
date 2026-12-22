using Ripcord.Presentation.Consoles;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>The console grid's layout rule, across viewport sizes and console counts.</summary>
public class CardMetricsTests
{
    [Fact]
    public void OneConsole_IsTheHero_WhateverTheViewport()
    {
        foreach (double width in new double[] { 480, 800, 1280, 1920, 3440 })
        {
            CardLayout layout = CardMetrics.For(width, consoleCount: 1);

            Assert.Equal(CardDensity.Hero, layout.Density);
            Assert.Equal(1, layout.MaxColumns);
        }
    }

    /// <summary>The hero layout offers a link, not the add tile, so the tile is not in the collection.</summary>
    [Fact]
    public void TheHeroDoesNotCarryTheAddTile()
    {
        Assert.False(CardMetrics.For(1280, consoleCount: 1).ShowAddTile);
        Assert.True(CardMetrics.For(1280, consoleCount: 2).ShowAddTile);
    }

    /// <summary>With zero consoles the grid is not rendered, but the rule still returns a usable cell.</summary>
    [Fact]
    public void NoConsoles_StillYieldsAUsableCell()
    {
        CardLayout layout = CardMetrics.For(1280, consoleCount: 0);

        Assert.True(layout.CellWidth > 0);
        Assert.True(layout.CellHeight > 0);
        Assert.False(layout.ShowAddTile);
    }

    [Theory]
    [InlineData(480, 1)]
    [InlineData(639, 1)]
    [InlineData(640, 2)]
    [InlineData(1007, 2)]
    [InlineData(1008, int.MaxValue)]
    [InlineData(3440, int.MaxValue)]
    public void ColumnsAreCappedOnTheWindowsBreakpoints(double width, int expected)
        => Assert.Equal(expected, CardMetrics.For(width, consoleCount: 4).MaxColumns);

    /// <summary>The step up is at 1920, asserted on both sides of the boundary.</summary>
    [Fact]
    public void TheCellStepsUpAtTheWideBreakpoint()
    {
        Assert.Equal(CardDensity.Grid, CardMetrics.For(1919, consoleCount: 4).Density);
        Assert.Equal(CardMetrics.GridCellWidth, CardMetrics.For(1919, consoleCount: 4).CellWidth);

        Assert.Equal(CardDensity.Roomy, CardMetrics.For(1920, consoleCount: 4).Density);
        Assert.Equal(CardMetrics.RoomyCellWidth, CardMetrics.For(1920, consoleCount: 4).CellWidth);
    }

    /// <summary>The roomy cell is a real step up from the grid cell, not a rounding difference.</summary>
    [Fact]
    public void TheRoomyCellIsAMeaningfulStep()
    {
        Assert.True(CardMetrics.RoomyCellWidth >= CardMetrics.GridCellWidth * 1.2);
        Assert.True(CardMetrics.RoomyCellHeight >= CardMetrics.GridCellHeight * 1.2);
    }

    /// <summary>The wedge is a proportion of the card, not a fixed chip.</summary>
    [Fact]
    public void TheWedgeKeepsItsShareOfEachCard()
    {
        double dense = CardMetrics.WedgeWidth(CardDensity.Grid) / (CardMetrics.GridCellWidth - CardMetrics.Gutter);
        double roomy = CardMetrics.WedgeWidth(CardDensity.Roomy) / (CardMetrics.RoomyCellWidth - CardMetrics.Gutter);
        double hero = CardMetrics.WedgeWidth(CardDensity.Hero) / 520;

        Assert.InRange(dense, 0.24, 0.28);
        Assert.InRange(roomy, 0.30, 0.34);
        Assert.InRange(hero, 0.33, 0.37);
    }

    /// <summary>The visible card is the cell minus the container's gutter.</summary>
    [Fact]
    public void EveryCellLeavesRoomForTheGutter()
    {
        foreach (int count in new[] { 1, 2, 5 })
        {
            foreach (double width in new double[] { 800, 1280, 2560 })
            {
                CardLayout layout = CardMetrics.For(width, count);

                Assert.True(layout.CellWidth - CardMetrics.Gutter > 0);
                Assert.True(layout.CellHeight - CardMetrics.Gutter > 0);
            }
        }
    }

    /// <summary>The hero follows the window: half the page, between the smallest and largest hero.</summary>
    [Theory]
    [InlineData(640, CardMetrics.HeroMinCardWidth)]
    [InlineData(1280, 640)]
    [InlineData(1600, 800)]
    [InlineData(3440, CardMetrics.HeroMaxCardWidth)]
    public void TheHero_IsHalfThePage_BetweenItsBounds(double viewport, double card)
    {
        CardLayout layout = CardMetrics.For(viewport, consoleCount: 1);

        Assert.Equal(card, layout.Geometry.CardWidth);
        Assert.Equal(card + CardMetrics.Gutter, layout.CellWidth);
    }

    /// <summary>The hero keeps growing with the window until it meets the page column.</summary>
    [Theory]
    [InlineData(1280, 640)]
    [InlineData(1920, 808)]
    [InlineData(3440, 808)]
    public void TheHero_StopsAtThePageColumn(double viewport, double card)
    {
        CardLayout layout = CardMetrics.For(viewport, consoleCount: 1, columnWidth: 820);

        Assert.Equal(card, layout.Geometry.CardWidth);
        Assert.True(layout.CellWidth <= 820);
        Assert.Equal(card >= CardMetrics.HeroLargeTypeWidth ? CardNameStep.TitleLarge : CardNameStep.Title,
            layout.Geometry.NameStep);
    }

    /// <summary>The smallest window the app allows still holds the whole card, padding and gutter included.</summary>
    [Fact]
    public void TheHero_FitsTheMinimumWindow()
    {
        const double window = 640;
        CardLayout layout = CardMetrics.For(window, consoleCount: 1);

        Assert.True(layout.CellWidth <= window - (2 * CardMetrics.PagePadding));
    }

    /// <summary>The proportion and the wedge's share hold at every size; only the size changes.</summary>
    [Theory]
    [InlineData(640)]
    [InlineData(1280)]
    [InlineData(3440)]
    public void TheHero_KeepsItsProportionAndItsWedge(double viewport)
    {
        CardGeometry g = CardMetrics.For(viewport, consoleCount: 1).Geometry;
        double height = CardMetrics.For(viewport, consoleCount: 1).CellHeight - CardMetrics.Gutter;

        Assert.InRange(g.WedgeWidth / g.CardWidth, 0.34, 0.36);
        Assert.True(height >= CardMetrics.HeroMinCardHeight);
        Assert.True(g.InsetRight > g.WedgeWidth);
    }

    /// <summary>Text steps up the platform's ramp once, at a breakpoint, and does not scale with the card.</summary>
    [Fact]
    public void TheHerosText_StepsUpTheRampAtTheBreakpoint()
    {
        CardGeometry below = CardMetrics.For(1436, consoleCount: 1).Geometry;
        CardGeometry above = CardMetrics.For(1440, consoleCount: 1).Geometry;

        Assert.Equal(CardNameStep.Title, below.NameStep);
        Assert.False(below.StatusIsBody);
        Assert.Equal(CardNameStep.TitleLarge, above.NameStep);
        Assert.True(above.StatusIsBody);
    }

    /// <summary>The grid cards keep subtitle names, caption status and their insets.</summary>
    [Fact]
    public void GridCards_KeepTheirOwnGeometry()
    {
        CardGeometry g = CardMetrics.For(1280, consoleCount: 4).Geometry;

        Assert.Equal(CardNameStep.Subtitle, g.NameStep);
        Assert.Equal(CardMetrics.WedgeWidth(CardDensity.Grid), g.WedgeWidth);
        Assert.Equal(CardMetrics.GridCellWidth - CardMetrics.Gutter, g.CardWidth);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void LargerText_MakesTheCardTallerAndNothingElse(int consoles)
    {
        // At 225% text a fixed cell clips the status line and cuts the caption at the wedge.
        CardLayout normal = CardMetrics.For(1280, consoles);
        CardLayout large = CardMetrics.For(1280, consoles, textScale: 2.25);

        Assert.Equal(normal.CellHeight + (CardMetrics.TextHeight * 1.25), large.CellHeight);
        Assert.Equal(normal.CellWidth, large.CellWidth);
        Assert.Equal(normal.Density, large.Density);
    }

    [Fact]
    public void TextScale_BelowOne_IsTreatedAsOne()
        => Assert.Equal(CardMetrics.For(1280, 1).CellHeight, CardMetrics.For(1280, 1, textScale: 0.5).CellHeight);
}
