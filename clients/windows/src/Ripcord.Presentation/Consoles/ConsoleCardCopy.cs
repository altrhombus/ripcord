namespace Ripcord.Presentation.Consoles;

using Ripcord.Presentation.Resources;

/// <summary>One row of the console details dialog.</summary>
/// <param name="Label">What the row is, already localized.</param>
/// <param name="Value">The console's answer, as the card would show it.</param>
public sealed record ConsoleDetail(string Label, string Value);

/// <summary>
/// Everything the card's overflow menu and its dialogs say.
///
/// <para>
/// <b>Why this is a type and not markup.</b> These surfaces are built in code — a <c>MenuFlyout</c> and three
/// <c>ContentDialog</c>s — so they can carry no <c>x:Uid</c>, and the app's resource guard deliberately
/// refuses entries that no markup references. Holding the strings here keeps them translatable and testable.
/// </para>
///
/// <para>
/// Which rows appear is decided here too: a stored console's record may lack any of these facts, so each is
/// shown only when there is something to show.
/// </para>
/// </summary>
public static class ConsoleCardCopy
{
    public static string MenuRename => Strings.Console_MenuRename;

    public static string MenuDetails => Strings.Console_MenuDetails;

    public static string MenuRemove => Strings.Console_MenuRemove;

    /// <summary>Write a desktop shortcut that launches straight into this console.</summary>
    public static string MenuShortcut => Strings.Console_MenuShortcut;

    /// <summary>Link an unlinked card to the account's entry for its console (<see cref="ConsoleLinking"/>).</summary>
    public static string MenuLink => Strings.Console_MenuLink;

    public static string LinkTitle => Strings.Console_LinkTitle;

    public static string LinkExplanation => Strings.Console_LinkExplanation;

    public static string LinkSave => Strings.Console_LinkSave;

    public static string LinkTaken => Strings.Console_LinkTaken;

    public static string LinkFailed => Strings.Console_LinkFailed;

    public static string ShortcutMade => Strings.Console_ShortcutMade;

    public static string ShortcutFailed => Strings.Console_ShortcutFailed;

    public static string DetailsClose => Strings.Console_DetailsClose;

    public static string RenameTitle => Strings.Console_RenameTitle;

    public static string RenameExplanation => Strings.Console_RenameExplanation;

    public static string RenameHint => Strings.Console_RenameHint;

    public static string RenameSave => Strings.Console_RenameSave;

    public static string Cancel => Strings.Console_Cancel;

    public static string Ok => Strings.Console_Ok;

    public static string RenameFailed => Strings.Console_RenameFailed;

    public static string RemoveFailed => Strings.Console_RemoveFailed;

    /// <summary>
    /// The card menu's accessible name. Named for the console, for the same reason as the remove prompt: a menu
    /// that can open from any card should say whose it is.
    /// </summary>
    public static string MenuName(string displayName)
        => string.Format(Strings.Console_MenuName, displayName);

    /// <summary>
    /// The details rows, in display order, omitting anything this console does not know about itself.
    /// </summary>
    public static IReadOnlyList<ConsoleDetail> Details(ConsoleCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);

        List<ConsoleDetail> rows =
        [
            new(Strings.Console_DetailName, card.State.DisplayName),
            new(Strings.Console_DetailConsole, card.Family.LongName),
            new(Strings.Console_DetailAddress, card.Console.Host),
            new(Strings.Console_DetailStatus, card.State.StatusLabel),
        ];

        // Only when it differs: a "reported name" row repeating the name three lines above it is noise that
        // makes the rows that do differ harder to spot.
        if (card.Console.ReportedName is { Length: > 0 } reported && reported != card.State.DisplayName)
        {
            rows.Add(new ConsoleDetail(Strings.Console_DetailReportedName, reported));
        }

        if (card.Console.HostId is { Length: > 0 } hostId)
        {
            rows.Add(new ConsoleDetail(Strings.Console_DetailHostId, hostId));
        }

        if (card.Console.SystemVersion is { Length: > 0 } version)
        {
            rows.Add(new ConsoleDetail(Strings.Console_DetailSystemVersion, version));
        }

        if (card.State.LastConnectedLabel is { } played)
        {
            rows.Add(new ConsoleDetail(Strings.Console_DetailLastPlayed, played));
        }

        return rows;
    }
}
