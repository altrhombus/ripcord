using Ripcord.Core.Discovery;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// One console found on the network, as the add flow shows it. Everything here comes off the discovery reply
/// (host-id, host-name, host-type, system version), so the list answers "which of these is yours?" with more
/// than an address.
///
/// <para>
/// A plain record rather than an <see cref="ObservableState{T}"/> view-model, because it has no mutable state:
/// a console that changes is a new result rather than an edit to this one. Built through <see cref="From"/> so
/// the derived strings are computed once instead of on every binding read.
/// </para>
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
    /// Already one of the player's consoles. Picking it goes to its card rather than pairing it a second time
    /// (docs/console-flow.md, "The add page is one list").
    /// </summary>
    public bool IsAdded => Added is not null;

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

        // Where first: the one list holds consoles from the network and from the account, and each row says
        // which, so nobody has to know there are two sources.
        string where = onAccount ? Strings.Discovered_HereAndOnAccount : Strings.Discovered_OnThisNetwork;
        string details = console.SystemVersion is { Length: > 0 } version
            ? $"{where} · {family.ShortName} · {address} · System {version}"
            : $"{where} · {family.ShortName} · {address}";

        // A resting console is a perfectly good thing to pair with, so this is a statement of fact rather than a
        // warning — but it is worth saying, because the console has to be awake to show a link code. An added
        // one says only that: its power state is the card's business.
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

            // Composed so a screen reader announces the whole card as one phrase, not four fragments.
            AutomationName: $"{displayName}, {details}, {statusLabel}",
            OnAccount: onAccount,
            Added: added);
    }
}
