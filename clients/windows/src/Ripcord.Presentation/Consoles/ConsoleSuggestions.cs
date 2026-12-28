using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Presentation.Accounts;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Which consoles to suggest adding (docs/console-flow.md, "Your consoles appear without asking").
/// </summary>
public static class ConsoleSuggestions
{
    /// <summary>
    /// Which consoles on the signed-in account to suggest adding: the ones not added yet
    /// (<see cref="IsAdded(PairedConsole, CloudConsole)"/>), of a family Ripcord knows, that the player hasn't
    /// said "Not now" to.
    /// </summary>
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
    /// knows, not dismissed (by the id they report), and not on the account, whose consoles
    /// <see cref="For"/> suggests. Its Add opens the add page at that console (docs/console-flow.md, step 1).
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
    /// Why a console that answered is not suggested, or null when it is. For the diagnostic trace: it names
    /// the rule, never the console.
    /// </summary>
    public static string? WhyNotSuggested(
        DiscoveredConsole found,
        IReadOnlyList<PairedConsole> paired,
        IReadOnlyList<CloudConsole> listed,
        IReadOnlyCollection<string> dismissed)
    {
        ArgumentNullException.ThrowIfNull(found);

        // Added first: it is the usual reason, and an added console can also be dismissed or on the account.
        if (paired.FirstOrDefault(p => IsAdded(p, found)) is { } added)
        {
            return string.Equals(added.HostId, found.Id, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(added.Id, found.Id, StringComparison.OrdinalIgnoreCase)
                ? "it is added already (same id)"
                : string.Equals(added.Host, found.IpAddress.ToString(), StringComparison.OrdinalIgnoreCase)
                    ? "an added console has its address"
                    : "an added console of its family has its name";
        }

        if (found.Id is not { Length: > 0 })
        {
            return "it reported no id";
        }

        if (!ConsoleFamily.ForPlatform(found.Platform).IsSelectable)
        {
            return "its family is not one Ripcord adds";
        }

        if (dismissed.Contains(found.Id, StringComparer.OrdinalIgnoreCase))
        {
            return "it was dismissed with Not now";
        }

        if (listed.Any(c => string.Equals(c.Name, found.DisplayName, StringComparison.OrdinalIgnoreCase)))
        {
            return "a console on the account has its name, so the account's suggestion stands for it";
        }

        return null;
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

    /// <summary>
    /// Whether a stored console is this listed one, by its link or by the name it reports, ignoring case as
    /// <see cref="CloudConsoleMatch"/> does.
    /// </summary>
    public static bool IsAdded(PairedConsole paired, CloudConsole listed)
    {
        ArgumentNullException.ThrowIfNull(paired);
        ArgumentNullException.ThrowIfNull(listed);

        return string.Equals(paired.CloudDeviceId, listed.Id, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrWhiteSpace(paired.ReportedName)
                   && string.Equals(paired.ReportedName, listed.Name, StringComparison.OrdinalIgnoreCase));
    }
}
