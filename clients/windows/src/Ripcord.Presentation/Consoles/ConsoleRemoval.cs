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

    /// <summary>Removes <paramref name="console"/> now, and holds it for <see cref="Undo"/>.</summary>
    public static ConsoleRemoval Remove(PairedConsole console, IPairedConsoleStore store, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(settings);

        store.Remove(console.Id);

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

        return new ConsoleRemoval(console, store);
    }

    /// <summary>
    /// Puts the console back as it was. Once only; false if it was already undone, or if a console with its id
    /// has been added since, which wins.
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
