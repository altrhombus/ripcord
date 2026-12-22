using Ripcord.Core.Consoles;

namespace Ripcord.Presentation.Accounts;

/// <summary>
/// Matches a paired console against the same console as the account service reports it. Shared by pairing and
/// by the backfill of stored consoles.
/// </summary>
public static class CloudConsoleMatch
{
    /// <summary>
    /// The account service's id for a console, matched by the name the console reports for itself, which is
    /// the only thing the cloud list and the local scan share. Null when there is no match or more than one.
    /// </summary>
    /// <param name="cloudConsoles">The account's consoles.</param>
    /// <param name="reportedName">What the console calls itself, never the user's nickname.</param>
    public static string? ResolveId(IReadOnlyList<CloudConsole> cloudConsoles, string? reportedName)
        => Resolve(cloudConsoles, reportedName)?.Id;

    /// <summary>
    /// The account service's whole record for a console, matched as <see cref="ResolveId"/> does. Null when
    /// there is no match or more than one.
    /// </summary>
    public static CloudConsole? Resolve(IReadOnlyList<CloudConsole> cloudConsoles, string? reportedName)
    {
        ArgumentNullException.ThrowIfNull(cloudConsoles);

        if (string.IsNullOrWhiteSpace(reportedName) || cloudConsoles.Count == 0)
        {
            return null;
        }

        CloudConsole? found = null;
        foreach (CloudConsole candidate in cloudConsoles)
        {
            if (!string.Equals(candidate.Name, reportedName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (found is not null)
            {
                return null; // ambiguous
            }

            found = candidate;
        }

        return found;
    }

    /// <summary>
    /// Fills in the cloud id on stored consoles that lack one and returns how many were repaired. Without the
    /// id, remote wake is never attempted. An id already stored is never overwritten.
    /// </summary>
    public static int Backfill(IPairedConsoleStore store, IReadOnlyList<CloudConsole> cloudConsoles)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(cloudConsoles);

        if (cloudConsoles.Count == 0)
        {
            return 0;
        }

        int repaired = 0;
        foreach (PairedConsole console in store.Load())
        {
            if (!string.IsNullOrWhiteSpace(console.CloudDeviceId))
            {
                continue;
            }

            // Records without a ReportedName hold the family label in Name, which matches nothing.
            string? id = ResolveId(cloudConsoles, console.ReportedName ?? console.Name);
            if (id is null)
            {
                continue;
            }

            // A store that can't be read right now refuses the write; the next pass tries again.
            try
            {
                store.Update(console.Id, stored => stored with { CloudDeviceId = id });
                repaired++;
            }
            catch (IOException)
            {
            }
        }

        return repaired;
    }
}
