using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Presentation.Accounts;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Which consoles on the signed-in account to suggest adding: the ones not added yet, of a family Ripcord
/// knows, that the player hasn't said "Not now" to (docs/console-flow.md, "Your consoles appear without asking").
///
/// <para>
/// <b>Added means either link.</b> A paired console with the account's id for it is added, and so is one that
/// reports the same name as the listed one: the reachability monitor links such a pair the first time the
/// console is silent, and suggesting it in the meantime would offer to add a console the player already has.
/// Names are compared as <see cref="CloudConsoleMatch"/> compares them, ignoring case.
/// </para>
/// </summary>
public static class ConsoleSuggestions
{
    public static IReadOnlyList<CloudConsole> For(
        IReadOnlyList<PairedConsole> paired,
        IReadOnlyList<CloudConsole> listed,
        IReadOnlyCollection<string> dismissed)
    {
        ArgumentNullException.ThrowIfNull(paired);
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(dismissed);

        return
        [
            .. listed.Where(c =>
                ConsoleFamily.ForHostType(c.Platform) is { IsSelectable: true }
                && !dismissed.Contains(c.Id, StringComparer.OrdinalIgnoreCase)
                && !paired.Any(p => IsAdded(p, c))),
        ];
    }

    /// <summary>
    /// Which consoles that answered on this network to suggest adding: the ones not added, of a family Ripcord
    /// knows, not dismissed (by the id they report), and not on the account at all. A console the account lists is
    /// the account's suggestion to make, whose Add pairs here without a code; this is for the rest, a PS4 or a
    /// console on nobody's account, and its Add opens the add page at that console (docs/console-flow.md, step 1).
    /// </summary>
    public static IReadOnlyList<DiscoveredConsole> OnThisNetwork(
        IReadOnlyList<PairedConsole> paired,
        IReadOnlyCollection<DiscoveredConsole> found,
        IReadOnlyList<CloudConsole> listed,
        IReadOnlyCollection<string> dismissed)
    {
        ArgumentNullException.ThrowIfNull(paired);
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(dismissed);

        return
        [
            .. found
                .Where(d =>
                    d.Id is { Length: > 0 }
                    && ConsoleFamily.ForPlatform(d.Platform).IsSelectable
                    && !dismissed.Contains(d.Id, StringComparer.OrdinalIgnoreCase)
                    && !listed.Any(c => string.Equals(c.Name, d.DisplayName, StringComparison.OrdinalIgnoreCase))
                    && !paired.Any(p => IsAdded(p, d)))
                .DistinctBy(d => d.Id, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>
    /// Whether a stored console is this one that answered: by the id it reports, its address, or its name and
    /// family (a console added from the account's list has neither id nor address until discovery sees it).
    /// </summary>
    public static bool IsAdded(PairedConsole paired, DiscoveredConsole found)
    {
        ArgumentNullException.ThrowIfNull(paired);
        ArgumentNullException.ThrowIfNull(found);

        return (found.Id is { Length: > 0 } id
                && (string.Equals(paired.HostId, id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(paired.Id, id, StringComparison.OrdinalIgnoreCase)))
               || string.Equals(paired.Host, found.IpAddress.ToString(), StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrWhiteSpace(paired.ReportedName)
                   && string.Equals(paired.ReportedName, found.DisplayName, StringComparison.OrdinalIgnoreCase)
                   && ConsoleFamily.ForPlatform(found.Platform).Key == paired.Platform);
    }

    /// <summary>Whether a stored console is this listed one, by its link or by the name it reports.</summary>
    public static bool IsAdded(PairedConsole paired, CloudConsole listed)
    {
        ArgumentNullException.ThrowIfNull(paired);
        ArgumentNullException.ThrowIfNull(listed);

        return string.Equals(paired.CloudDeviceId, listed.Id, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrWhiteSpace(paired.ReportedName)
                   && string.Equals(paired.ReportedName, listed.Name, StringComparison.OrdinalIgnoreCase));
    }
}
