using Ripcord.Core;
using Ripcord.Presentation.Consoles;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// The console-family model: the boundary between the codename vocabulary Ripcord.Core speaks
/// (<see cref="ConsolePlatform.Halyard"/>) and the product names a user sees ("PlayStation 5"). A record that
/// fails to resolve does not error, it shows up as the wrong console.
/// </summary>
public class ConsoleFamilyTests
{
    [Fact]
    public void ForPlatformName_UnknownOrAbsent_IsPs5()
    {
        // Records written before consoles.json carried a platform are PS5s. Mirrors
        // HalyardDiscoveryProfile.ForPlatformName, so a console is not listed as one family and probed as another.
        Assert.Equal(ConsoleFamily.Ps5, ConsoleFamily.ForPlatformName(null));
        Assert.Equal(ConsoleFamily.Ps5, ConsoleFamily.ForPlatformName(""));
        Assert.Equal(ConsoleFamily.Ps5, ConsoleFamily.ForPlatformName("garbage"));
    }

    [Theory]
    [InlineData("Ps5")]
    [InlineData("Ps4")]
    [InlineData("Lanyard")]
    public void ForPlatformName_RoundTripsEveryKey(string key)
    {
        // Key is what gets persisted, so every family must be able to read back what it wrote.
        Assert.Equal(key, ConsoleFamily.ForPlatformName(key).Key);
    }

    [Theory]
    [InlineData("ps4")]
    [InlineData("PS4")]
    [InlineData("pS4")]
    public void ForPlatformName_IsCaseInsensitive(string key)
        => Assert.Equal(ConsoleFamily.Ps4, ConsoleFamily.ForPlatformName(key));

    [Fact]
    public void ForHostType_MatchesWhatTheConsoleCallsItself()
    {
        // host-type is a wire value the console reports over SRCH.
        Assert.Equal(ConsoleFamily.Ps5, ConsoleFamily.ForHostType("PS5"));
        Assert.Equal(ConsoleFamily.Ps4, ConsoleFamily.ForHostType("PS4"));
    }

    [Fact]
    public void ForHostType_UnknownIsNull_NotAGuess()
    {
        // No default here: an unrecognised host-type is an unsupported console, not a PS5.
        Assert.Null(ConsoleFamily.ForHostType("XSX"));
        Assert.Null(ConsoleFamily.ForHostType(null));
    }

    [Theory]
    [InlineData(ConsolePlatform.Halyard, "Ps5")]
    [InlineData(ConsolePlatform.HalyardLegacy, "Ps4")]
    [InlineData(ConsolePlatform.Lanyard, "Lanyard")]
    public void ForPlatform_MapsEveryCodenameToItsProductName(ConsolePlatform platform, string expectedKey)
        => Assert.Equal(expectedKey, ConsoleFamily.ForPlatform(platform).Key);

    [Fact]
    public void PlayStationFamilies_ShareOneAccent_AndAreDistinguishedByName()
    {
        // Colour identifies the vendor, the caption identifies the generation.
        Assert.Equal(AccentRole.PlayStation, ConsoleFamily.Ps5.Accent);
        Assert.Equal(AccentRole.PlayStation, ConsoleFamily.Ps4.Accent);
        Assert.NotEqual(ConsoleFamily.Ps5.ShortName, ConsoleFamily.Ps4.ShortName);
    }

    [Fact]
    public void EachVendorHasItsOwnAccent()
    {
        Assert.Equal(AccentRole.Xbox, ConsoleFamily.Xbox.Accent);
        Assert.NotEqual(ConsoleFamily.Ps5.Accent, ConsoleFamily.Xbox.Accent);
    }

    [Fact]
    public void FullSupport_CarriesNoCaveat()
    {
        Assert.Null(ConsoleFamily.Ps5.SupportNote);
        Assert.Null(ConsoleFamily.Ps5.SupportChip);
        Assert.Null(ConsoleFamily.Ps4.SupportNote);
    }

    [Fact]
    public void UnsupportedFamily_IsNotSelectable_AndSaysSo()
    {
        Assert.False(ConsoleFamily.Xbox.IsSelectable);
        Assert.NotNull(ConsoleFamily.Xbox.SupportNote);
        Assert.NotNull(ConsoleFamily.Xbox.SupportChip);
    }

    [Fact]
    public void Selectable_ExcludesWhatDoesNotWorkYet()
    {
        Assert.Contains(ConsoleFamily.Ps5, ConsoleFamily.Selectable);
        Assert.Contains(ConsoleFamily.Ps4, ConsoleFamily.Selectable);
        Assert.DoesNotContain(ConsoleFamily.Xbox, ConsoleFamily.Selectable);

        // Every selectable family must be paired-and-streamed reachable, or the picker offers a dead end.
        Assert.All(ConsoleFamily.Selectable, f => Assert.NotEqual(ConsoleFamilySupport.NotYetAvailable, f.Support));
    }

    [Fact]
    public void EveryFamilyKeyIsUnique()
    {
        // Keys are persisted identifiers, and ForPlatformName takes the first match.
        Assert.Equal(
            ConsoleFamily.All.Count,
            ConsoleFamily.All.Select(f => f.Key.ToLowerInvariant()).Distinct().Count());
    }
}
