using Ripcord.Core;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// The console maker a family belongs to. Colour identifies the vendor (see brand/README.md); the short name
/// identifies the generation, so PS4 and PS5 share an accent.
/// </summary>
public enum ConsoleVendor
{
    PlayStation,
    Xbox,
    Nintendo,
}

/// <summary>
/// How much of a family works. Decides whether it can be selected and which caveat it carries.
/// </summary>
public enum ConsoleFamilySupport
{
    /// <summary>Verified end to end against real hardware.</summary>
    Full,

    /// <summary>Every layer is implemented and wire-confirmed, but the whole path has never been driven.</summary>
    Early,

    /// <summary>Named so the family can be shown; no backend is behind it, and it cannot be selected.</summary>
    NotYetAvailable,
}

/// <summary>
/// The presentation model for a console family: what to call it, which accent it carries, and how far its
/// support goes. Product names live here; <see cref="ConsolePlatform"/> in Core uses codenames only.
/// </summary>
/// <param name="Key">
/// The value persisted in <c>consoles.json</c>, matching <c>HalyardConsolePlatform.ToString()</c> for the
/// families that have one ("Ps5"/"Ps4"). Xbox uses the <see cref="ConsolePlatform.Lanyard"/> codename.
/// </param>
/// <param name="ShortName">The card caption, which is what distinguishes two families of one vendor.</param>
/// <param name="LongName">The full product name, for the family picker.</param>
/// <param name="Vendor">The console maker.</param>
/// <param name="Support">How much of the family works.</param>
public sealed record ConsoleFamily(
    string Key,
    string ShortName,
    string LongName,
    ConsoleVendor Vendor,
    ConsoleFamilySupport Support)
{
    /// <summary>PS5.</summary>
    public static readonly ConsoleFamily Ps5 =
        new("Ps5", "PS5", "PlayStation 5", ConsoleVendor.PlayStation, ConsoleFamilySupport.Full);

    /// <summary>
    /// PS4. The support value decides the caveat the user sees (<see cref="SupportNote"/>), so it must match
    /// what the backend does.
    /// </summary>
    public static readonly ConsoleFamily Ps4 =
        new("Ps4", "PS4", "PlayStation 4", ConsoleVendor.PlayStation, ConsoleFamilySupport.Full);

    /// <summary>
    /// Xbox. Shown but not selectable: it has no protocol project, discovery service or session factory
    /// behind it.
    /// </summary>
    public static readonly ConsoleFamily Xbox =
        new(nameof(ConsolePlatform.Lanyard), "Xbox", "Xbox", ConsoleVendor.Xbox, ConsoleFamilySupport.NotYetAvailable);

    /// <summary>Every family the app knows about, in the order a picker would offer them.</summary>
    public static readonly IReadOnlyList<ConsoleFamily> All = [Ps5, Ps4, Xbox];

    /// <summary>The families that can be paired and streamed.</summary>
    public static IReadOnlyList<ConsoleFamily> Selectable { get; } = [.. All.Where(f => f.IsSelectable)];

    /// <summary>True when this family can be paired and streamed.</summary>
    public bool IsSelectable => Support != ConsoleFamilySupport.NotYetAvailable;

    /// <summary>The accent slot this family draws in. Vendor identity, not generation.</summary>
    public AccentRole Accent => Vendor switch
    {
        ConsoleVendor.Xbox => AccentRole.Xbox,
        ConsoleVendor.Nintendo => AccentRole.Nintendo,
        _ => AccentRole.PlayStation,
    };

    /// <summary>
    /// The short note shown beside a family that is not fully proven. Null for
    /// <see cref="ConsoleFamilySupport.Full"/>.
    /// </summary>
    public string? SupportNote => Support switch
    {
        ConsoleFamilySupport.Early => Strings.Family_EarlySupportNote,
        ConsoleFamilySupport.NotYetAvailable => Strings.Family_NotYetAvailableNote,
        _ => null,
    };

    /// <summary>The chip caption beside the family name. Null for <see cref="ConsoleFamilySupport.Full"/>.</summary>
    public string? SupportChip => Support switch
    {
        ConsoleFamilySupport.Early => Strings.Family_EarlySupportChip,
        ConsoleFamilySupport.NotYetAvailable => Strings.Family_NotYetAvailableChip,
        _ => null,
    };

    /// <summary>
    /// Resolves a persisted platform string to its family. An absent or unrecognised platform is PS5, as in
    /// <c>HalyardDiscoveryProfile.ForPlatformName</c>.
    /// </summary>
    public static ConsoleFamily ForPlatformName(string? platform) =>
        All.FirstOrDefault(f => string.Equals(f.Key, platform, StringComparison.OrdinalIgnoreCase)) ?? Ps5;

    /// <summary>
    /// Resolves the <c>host-type</c> a console reports over SRCH ("PS5"/"PS4") to a family, or null when it
    /// names none. A wire value, not a display string.
    /// </summary>
    public static ConsoleFamily? ForHostType(string? hostType) =>
        All.FirstOrDefault(f => string.Equals(f.ShortName, hostType, StringComparison.OrdinalIgnoreCase));

    /// <summary>Resolves Core's platform codename to a family.</summary>
    public static ConsoleFamily ForPlatform(ConsolePlatform platform) => platform switch
    {
        ConsolePlatform.HalyardLegacy => Ps4,
        ConsolePlatform.Lanyard => Xbox,
        _ => Ps5,
    };
}
