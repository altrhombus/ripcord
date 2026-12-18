using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation;

/// <summary>
/// Plain words for the progress a connect reports while it runs, where there are any.
///
/// <para>
/// <b>Why.</b> The connect page shows a route's progress lines only at the Full diagnostics setting, because they
/// are the protocol narrating itself. A LAN connect is quick and its stages say enough, but a connect through the
/// account takes 20 s to a minute, and at any other setting it showed one unchanging line for all of it
/// (hardware, 2026-12-17). The account route's milestones are worth saying to a player: the console was asked,
/// it answered, the connection is being secured, the stream is starting. This picks those out, as
/// <see cref="FailureCopy"/> does for failures, by markers in the lines the route writes; everything else is
/// null and stays off the screen.
/// </para>
/// </summary>
public static class ConnectProgressCopy
{
    // In the order a connect reaches them. Markers are the account route's own lines (HalyardAccountPairing,
    // HalyardAccountConsoleSession). Each says what the wait that follows is for, so the line on screen matches
    // where the time goes (timings from hardware, 2026-12-17): securing is the registration, about 6 s; then the
    // console prepares its side of the session, 5 to 12 s, which a player knows as their console getting ready;
    // then the stream starts, about 13 s. Opening the association is a fraction of a second, too quick to say.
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
