using Ripcord.Core.Consoles;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// Which paired PS4 the account reaches. The account wakes one PS4 and names none
/// (docs/protocol/ps5-cloud-session-api.md), so nothing says which until a connect through it succeeds.
/// </summary>
public static class PrimaryPs4
{
    /// <summary>
    /// Records what a PS4's account-route connect showed. A success marks every other paired PS4 as one the
    /// account cannot wake. A failure clears the marks: the PS4 the account reaches may have changed.
    /// </summary>
    public static void Record(IPairedConsoleStore consoles, string consoleId, bool connected)
    {
        ArgumentNullException.ThrowIfNull(consoles);

        foreach (PairedConsole console in consoles.Load())
        {
            bool cannotWake = connected && !string.Equals(console.Id, consoleId, StringComparison.OrdinalIgnoreCase);
            if (console.Platform.Equals("PS4", StringComparison.OrdinalIgnoreCase) && console.AccountCannotWake != cannotWake)
            {
                consoles.Update(console.Id, stored => stored with { AccountCannotWake = cannotWake });
            }
        }
    }
}
