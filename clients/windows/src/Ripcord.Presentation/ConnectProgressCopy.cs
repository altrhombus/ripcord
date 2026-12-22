using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation;

/// <summary>
/// Plain words for the progress a connect reports while it runs. Picks the account route's milestones out of
/// its progress lines by marker, as <see cref="FailureCopy"/> does for failures; every other line maps to null.
/// </summary>
public static class ConnectProgressCopy
{
    // In the order a connect reaches them. Markers are the account route's own lines (HalyardAccountPairing,
    // HalyardAccountConsoleSession). Each line names the wait that follows it.
    private static readonly (string Marker, Func<string> Line)[] Rules =
    [
        ("connect command sent", () => Strings.ConnectProgress_Asked),
        ("console joined the session", () => Strings.ConnectProgress_Answered),
        ("the console never joined the session", () => Strings.ConnectProgress_NoAnswer),
        ("negotiation answered", () => Strings.ConnectProgress_Securing),
        ("registered on the session's association", () => Strings.ConnectProgress_ConsoleGettingReady),
        ("media connection negotiated", () => Strings.ConnectProgress_StartingStream),
    ];

    // Lines already written for a person, shown as they are.
    private static readonly Func<string>[] AlreadyPlain =
    [
        () => Strings.Session_FinishingPairing,
    ];

    /// <summary>The line a player should see for <paramref name="progress"/>, or null to show nothing new.</summary>
    public static string? ForPlayer(string progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        foreach (Func<string> plain in AlreadyPlain)
        {
            if (string.Equals(progress, plain(), StringComparison.Ordinal))
            {
                return progress;
            }
        }

        foreach ((string marker, Func<string> line) in Rules)
        {
            if (progress.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return line();
            }
        }

        return null;
    }
}
