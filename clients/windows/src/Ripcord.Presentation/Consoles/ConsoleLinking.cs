using Ripcord.Core.Consoles;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>What a card's Link can offer: the account's consoles to pick from, or why there are none.</summary>
/// <param name="Problem">One sentence when there is nothing to pick; null when <paramref name="Choices"/> has some.</param>
public sealed record ConsoleLinkChoices(IReadOnlyList<CloudConsole> Choices, string? Problem);

/// <summary>
/// Linking a stored console to the account's entry for it by hand, when matching by name couldn't
/// (docs/console-flow.md, step 4, change 5): two consoles of one name, or a console renamed since it was paired.
/// The link is the data half of Link; nothing is paired again.
///
/// <para>
/// <b>One account entry, one card.</b> An entry another card already holds is never offered, and never taken:
/// a link is what the account route wakes and connects through, and two cards on one entry would send one
/// card's wake to the other's console.
/// </para>
/// </summary>
public static class ConsoleLinking
{
    /// <summary>
    /// Whether a card offers Link at all: it has no account link yet, and its family can use one.
    ///
    /// <para>
    /// A PS4 cannot. The account route wakes a PS4 by the account's online ID, not by a per-console cloud id,
    /// and the account's console list is asked only for PS5s, so a PS4 is never in it. There is nothing to
    /// link a PS4 to and no need — it is already reachable through the account the moment it is paired — so
    /// offering Link only to land on "nothing to link to" (<see cref="Choices"/> would find none) is noise.
    /// </para>
    /// </summary>
    public static bool CanLink(PairedConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);
        return ConsoleFamily.ForPlatformName(console.Platform) != ConsoleFamily.Ps4
            && string.IsNullOrWhiteSpace(console.CloudDeviceId);
    }

    /// <summary>
    /// The account's consoles <paramref name="console"/> could be: of its family (or of no family the account
    /// named), and held by no other stored console.
    /// </summary>
    public static ConsoleLinkChoices Choices(
        PairedConsole console, IReadOnlyList<CloudConsole> listed, IReadOnlyList<PairedConsole> stored)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(stored);

        IReadOnlyList<CloudConsole> choices =
        [
            .. listed.Where(c =>
                (ConsoleFamily.ForHostType(c.Platform) is not { } family
                    || string.Equals(family.Key, console.Platform, StringComparison.OrdinalIgnoreCase))
                && HeldBy(c.Id, stored, except: console) is null),
        ];

        return new ConsoleLinkChoices(choices, choices.Count == 0 ? Strings.Console_LinkNone : null);
    }

    /// <summary>
    /// Link <paramref name="console"/> to <paramref name="chosen"/> and save it. Null, and nothing saved, when
    /// another stored console holds that entry by now.
    /// </summary>
    public static PairedConsole? Link(IPairedConsoleStore store, PairedConsole console, CloudConsole chosen)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(chosen);

        if (HeldBy(chosen.Id, store.Load(), except: console) is not null)
        {
            return null;
        }

        store.Update(console.Id, stored => stored with { CloudDeviceId = chosen.Id });
        return console with { CloudDeviceId = chosen.Id };
    }

    /// <summary>The message once linked.</summary>
    public static string Linked(CloudConsole chosen)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        return string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Console_Linked, chosen.Name);
    }

    private static PairedConsole? HeldBy(string id, IReadOnlyList<PairedConsole> stored, PairedConsole except)
        => stored.FirstOrDefault(p =>
            !string.Equals(p.Id, except.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.CloudDeviceId, id, StringComparison.OrdinalIgnoreCase));
}
