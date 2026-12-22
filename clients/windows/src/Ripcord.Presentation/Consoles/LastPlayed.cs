using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Phrases when a console was last streamed to, for a caption under its name. The clock is passed in.
/// </summary>
public static class LastPlayed
{
    /// <summary>
    /// The caption for <paramref name="lastConnectedUtc"/>, or null when the console has never been played.
    /// </summary>
    public static string? Describe(DateTimeOffset? lastConnectedUtc, DateTimeOffset now)
    {
        if (lastConnectedUtc is not { } last)
        {
            return null;
        }

        TimeSpan ago = now - last;
        return ago switch
        {
            // A clock that has gone backwards reads as just now, never as a negative time.
            { TotalMinutes: < 2 } => Strings.LastPlayed_JustNow,
            { TotalMinutes: < 60 } => string.Format(Strings.LastPlayed_MinutesAgo, (int)ago.TotalMinutes),
            { TotalHours: < 24 } => Hours((int)ago.TotalHours),
            { TotalDays: < 7 } => Days((int)ago.TotalDays),
            _ => string.Format(Strings.LastPlayed_OnDate, last.ToLocalTime()),
        };
    }

    // Separate keys for singular and plural: pluralisation is not a suffix in most languages.
    private static string Hours(int n) =>
        n == 1 ? Strings.LastPlayed_OneHourAgo : string.Format(Strings.LastPlayed_HoursAgo, n);

    private static string Days(int n) =>
        n == 1 ? Strings.LastPlayed_OneDayAgo : string.Format(Strings.LastPlayed_DaysAgo, n);
}
