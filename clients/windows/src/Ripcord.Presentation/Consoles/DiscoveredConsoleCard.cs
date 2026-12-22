using Ripcord.Core.Discovery;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// One console found on the network, as the add flow shows it, from the discovery reply (host-id, host-name,
/// host-type, system version). Immutable; build it with <see cref="From"/>.
/// </summary>
public sealed record DiscoveredConsoleCard(
    DiscoveredConsole Console,
    ConsoleFamily Family,
    string DisplayName,
    string Address,
    string Details,
    string StatusLabel,
    StatusTone StatusTone,
    AccentRole Accent,
    string AutomationName,
    bool OnAccount = false,
    Ripcord.Core.Consoles.PairedConsole? Added = null)
{
    /// <summary>
    /// Already one of the player's consoles. Picking it goes to its card instead of pairing it again
    /// (docs/console-flow.md, "The add page is one list").
    /// </summary>
    public bool IsAdded => Added is not null;

    /// <summary>Builds the card for a discovered console.</summary>
    /// <param name="console">The discovery result.</param>
    /// <param name="onAccount">The signed-in account lists it too, so the row says it is in both places.</param>
    /// <param name="added">The stored console it already is, if any.</param>
    public static DiscoveredConsoleCard From(
        DiscoveredConsole console, bool onAccount = false, Ripcord.Core.Consoles.PairedConsole? added = null)
    {
        ArgumentNullException.ThrowIfNull(console);

        ConsoleFamily family = ConsoleFamily.ForPlatform(console.Platform);
        string address = console.IpAddress.ToString();

        // The name the console broadcasts, falling back to its address if it broadcast nothing useful.
        string displayName = string.IsNullOrWhiteSpace(console.DisplayName) ? address : console.DisplayName;

        // Each row says where the console was found.
        string where = onAccount ? Strings.Discovered_HereAndOnAccount : Strings.Discovered_OnThisNetwork;
        string details = console.SystemVersion is { Length: > 0 } version
            ? $"{where} · {family.ShortName} · {address} · System {version}"
            : $"{where} · {family.ShortName} · {address}";

        // A resting console can be paired, but it must be awake to show a link code. An added one says only
        // that it is added.
        string statusLabel = added is not null
            ? Strings.Discovered_Added
            : console.IsAwake ? Strings.Discovered_Ready : Strings.Discovered_InRestMode;
        StatusTone tone = added is not null
            ? StatusTone.Neutral
            : console.IsAwake ? StatusTone.Positive : StatusTone.Caution;

        return new DiscoveredConsoleCard(
            Console: console,
            Family: family,
            DisplayName: displayName,
            Address: address,
            Details: details,
            StatusLabel: statusLabel,
            StatusTone: tone,
            Accent: family.Accent,

            // One phrase for a screen reader.
            AutomationName: $"{displayName}, {details}, {statusLabel}",
            OnAccount: onAccount,
            Added: added);
    }
}
