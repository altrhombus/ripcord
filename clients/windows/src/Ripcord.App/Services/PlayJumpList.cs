using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ripcord.Core.Consoles;
using Windows.UI.StartScreen;

namespace Ripcord_App.Services;

/// <summary>
/// Puts the paired consoles on the app's taskbar jump list. <c>JumpList.IsSupported()</c> is false without
/// package identity, so the zip gets no jump list. Every failure is swallowed.
/// </summary>
internal static class PlayJumpList
{
    /// <summary>Rebuilds the list from the consoles that are paired now. Never throws.</summary>
    public static async Task RefreshAsync(IReadOnlyList<PairedConsole> consoles)
    {
        try
        {
            if (consoles is null || !JumpList.IsSupported())
            {
                return;
            }

            JumpList list = await JumpList.LoadCurrentAsync();
            list.Items.Clear();
            list.SystemGroupKind = JumpListSystemGroupKind.None;

            // Most recently reached for first. The stamp is written on the attempt, not on a successful stream.
            foreach (PairedConsole console in consoles
                         .OrderByDescending(c => c.LastConnectedUtc ?? DateTimeOffset.MinValue)
                         .Take(5))
            {
                JumpListItem item = JumpListItem.CreateWithArguments(
                    $"--play \"{console.DisplayName}\"",
                    console.DisplayName);

                item.Description = $"Play {console.DisplayName}";
                list.Items.Add(item);
            }

            await list.SaveAsync();
        }
        catch (Exception)
        {
            // A jump list that failed to rebuild is not reported.
        }
    }
}
