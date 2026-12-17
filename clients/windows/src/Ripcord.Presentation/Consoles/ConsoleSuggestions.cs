using Ripcord.Core.Consoles;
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
