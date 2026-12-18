using Ripcord.Core.Consoles;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Resources;

namespace Ripcord.Presentation.Consoles;

/// <summary>
/// A console just removed, and the way to put it back (docs/console-flow.md, "Removing is undoable").
///
/// <para>
/// Remove no longer asks "Are you sure?": the player meant it, and a confirmation doesn't stop the mistake that
/// matters, removing a console to fix it. So the console goes at once and the page offers <see cref="Undo"/> for
/// a while. The whole record is held here, credential included, so Undo restores it exactly: name, settings,
/// history and pairing. Once the page lets this go, the console is gone as before.
/// </para>
///
/// <para>
/// A console on the account comes back as a suggestion, so removing it forgets an earlier "Not now" for it: the
/// player may well have removed it meaning to add it again, which is how this note began.
/// </para>
/// </summary>
public sealed class ConsoleRemoval
{
    private readonly IPairedConsoleStore _store;
    private bool _undone;

    private ConsoleRemoval(PairedConsole console, IPairedConsoleStore store)
    {
        Console = console;
        _store = store;
        Message = console.CloudDeviceId is { Length: > 0 }
            ? string.Format(Strings.Console_RemovedOnAccount, console.DisplayName)
            : string.Format(Strings.Console_Removed, console.DisplayName);
    }

    /// <summary>The console as it was stored.</summary>
    public PairedConsole Console { get; }

    /// <summary>What to say: removed, and, for a console on the account, that it stays as a suggestion.</summary>
    public string Message { get; }

    public static string UndoLabel => Strings.Console_Undo;

    /// <summary>Remove <paramref name="console"/> now, and hold it for <see cref="Undo"/>.</summary>
    public static ConsoleRemoval Remove(PairedConsole console, IPairedConsoleStore store, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(settings);

        store.Remove(console.Id);

        // A removed console can be suggested again, whichever way it was: by the account's id for it, or by the
        // id it reports on this network (a suggestion from this network remembers that one).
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

        return new ConsoleRemoval(console, store);
    }

    /// <summary>
    /// Put the console back as it was. Once only; false if it was already undone, or if a console with its id
    /// has been added since (by a suggestion's Add, say), which is newer than this record and wins.
    /// </summary>
    public bool Undo()
    {
        if (_undone || _store.Load().Any(c => string.Equals(c.Id, Console.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        _undone = true;
        _store.Upsert(Console);
        return true;
    }
}
