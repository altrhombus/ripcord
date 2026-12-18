using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Presentation.Consoles;

namespace Ripcord.Presentation.Pairing;

/// <summary>
/// The stored record for a console that has just paired, one way for every surface that pairs: the add flow,
/// and a suggestion's Add on the console list. Two copies would drift in what they remember about a console,
/// and each field here is something a later feature reads.
/// </summary>
public static class NewPairing
{
    /// <param name="found">The console as discovery reported it, or null for an address typed by hand.</param>
    /// <param name="encodedCredential">The pairing record, already encoded by the store.</param>
    /// <param name="cloudDeviceId">The account's id for it, when known: the link the account route needs.</param>
    public static PairedConsole Record(
        DiscoveredConsole? found,
        string host,
        ConsoleFamily family,
        string encodedCredential,
        string? cloudDeviceId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(family);

        // The console's own host-id is a better identity than its current address, which a DHCP lease can move
        // out from under us. Falls back to the address for a console typed in by hand.
        string? hostId = found?.Id;

        return new PairedConsole(
            Id: string.IsNullOrEmpty(hostId) ? host : hostId,
            Name: family.LongName,
            Host: host,
            Platform: family.Key,
            CredentialBlob: encodedCredential)
        {
            HostId = hostId,
            ReportedName = found?.DisplayName,
            SystemVersion = found?.SystemVersion,
            CloudDeviceId = cloudDeviceId,
            PairedUtc = now,
        };
    }

    /// <summary>
    /// The record for a console paired through the account without discovery having seen it: from another
    /// network (docs/console-flow.md, step 4). Its id is the account's id for it, its host the address it gave
    /// for itself at home (empty when it gave none), and its host id is learned the first time discovery sees it
    /// by name (<see cref="Consoles.ConsoleReachabilityMonitor"/>).
    /// </summary>
    /// <param name="consoleLocalAddress">The console's LOCAL candidate from its OFFER, when it offered one.</param>
    public static PairedConsole FromAccount(
        Accounts.CloudConsole listed,
        string? consoleLocalAddress,
        ConsoleFamily family,
        string encodedCredential,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(family);

        return new PairedConsole(
            Id: listed.Id,
            Name: family.LongName,
            Host: consoleLocalAddress ?? string.Empty,
            Platform: family.Key,
            CredentialBlob: encodedCredential)
        {
            ReportedName = listed.Name,
            CloudDeviceId = listed.Id,
            PairedUtc = now,
        };
    }
}
