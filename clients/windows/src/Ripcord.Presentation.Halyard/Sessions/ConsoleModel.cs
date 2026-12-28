using Ripcord.Core.Consoles;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// The model a console's server type names (docs/protocol/ps5-remoteplay-v1-spec.md §2.1). Only a PS4 Pro is
/// named: the type a PS4 that is not a Pro sends has been seen from one model, and may cover several.
/// </summary>
public static class ConsoleModel
{
    /// <summary>The server type a PS4 Pro sends.</summary>
    public const int Ps4ProServerType = 1;

    /// <summary>What a PS4 Pro's details show.</summary>
    public const string Ps4Pro = "PS4 Pro";

    /// <summary>Stores the model on the paired console when its server type names one.</summary>
    public static void Record(IPairedConsoleStore consoles, string consoleId, int serverType)
    {
        ArgumentNullException.ThrowIfNull(consoles);
        if (serverType != Ps4ProServerType)
        {
            return;
        }

        foreach (PairedConsole console in consoles.Load())
        {
            if (string.Equals(console.Id, consoleId, StringComparison.OrdinalIgnoreCase)
                && console.Platform.Equals("PS4", StringComparison.OrdinalIgnoreCase)
                && console.Model != Ps4Pro)
            {
                consoles.Update(console.Id, stored => stored with { Model = Ps4Pro });
            }
        }
    }
}
