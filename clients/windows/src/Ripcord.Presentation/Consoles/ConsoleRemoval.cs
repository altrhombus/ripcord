using Ripcord.Core.Consoles;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// A console just removed, and the way to put it back (docs/console-flow.md, "Removing is undoable"). Removal
/// is immediate, with no confirmation. The whole record is held here, credential included, so
/// <see cref="Undo"/> restores it exactly; once the page lets this go, the console is gone. Removing also
/// forgets an earlier "Not now" for the console, so it can be suggested again.
/// </summary>
public sealed class ConsoleRemoval
{
    private readonly IPairedConsoleStore _store;
    private readonly HashSet<string> _storedAtRemoval;
    private bool _undone;

    private ConsoleRemoval(PairedConsole console, IPairedConsoleStore store, IEnumerable<PairedConsole> left)
    {
        Console = console;
        _store = store;
        _storedAtRemoval = new HashSet<string>(left.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        Message = console.CloudDeviceId is { Length: > 0 }
            ? string.Format(Strings.Console_RemovedOnAccount, console.DisplayName)
            : string.Format(Strings.Console_Removed, console.DisplayName);
    }

    /// <summary>The console as it was stored.</summary>
    public PairedConsole Console { get; }

    /// <summary>What to say: removed, and, for a console on the account, that it stays as a suggestion.</summary>
    public string Message { get; }

    public static string UndoLabel => Strings.Console_Undo;

    /// <summary>Removes <paramref name="console"/> now, and holds it for <see cref="Undo"/>.</summary>
    public static ConsoleRemoval Remove(PairedConsole console, IPairedConsoleStore store, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(settings);

        List<PairedConsole> left = store.Remove(console.Id);

        // A removed console can be suggested again, by the account's id for it or by the id it reports on
        // this network.
        RipcordSettings current = settings.Current;
        RipcordSettings next = current;
        foreach (string? id in new[] { console.CloudDeviceId, console.HostId, console.Id })
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                next = next.WithoutDismissedSuggestion(id);
            }
        }

        if (!ReferenceEquals(next, current))
        {
            settings.Save(next);
        }

        return new ConsoleRemoval(console, store, left);
    }

    /// <summary>
    /// Puts the console back as it was. Once only; false if it was already undone, or if the same console has
    /// been added since, which wins.
    /// </summary>
    public bool Undo()
    {
        if (_undone || _store.Load().Any(AddedSince))
        {
            return false;
        }

        _undone = true;
        _store.Upsert(Console);
        return true;
    }

    /// <summary>
    /// Whether a stored record is the removed console, added again: by the store's match, or, for a record that
    /// wasn't there at the removal, by the name it reports and its family. The name counts because a console
    /// re-added from the account's list shares no identifier with a record that was never linked; it can't
    /// count for a record that was there all along, which is another console of that name.
    /// </summary>
    private bool AddedSince(PairedConsole stored)
        => PairedConsoleStore.IsSameConsole(stored, Console)
           || (!_storedAtRemoval.Contains(stored.Id)
               && !string.IsNullOrWhiteSpace(Console.ReportedName)
               && string.Equals(stored.ReportedName, Console.ReportedName, StringComparison.OrdinalIgnoreCase)
               && string.Equals(stored.Platform, Console.Platform, StringComparison.OrdinalIgnoreCase));
}
