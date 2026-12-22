using Ripcord.Core.Consoles;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>Removing a console at once, and Undo (docs/console-flow.md, "Removing is undoable").</summary>
public class ConsoleRemovalTests
{
    private static PairedConsole Stored(string id = "host-1", string? cloudId = null) =>
        new(Id: id, Name: "PlayStation 5", Host: "10.0.0.5", Platform: "Ps5", CredentialBlob: "secret-blob")
        {
            Nickname = "Den",
            CloudDeviceId = cloudId,
        };

    [Fact]
    public void Remove_TakesItOutAtOnce_AndUndoPutsBackTheWholeRecord()
    {
        PairedConsole console = Stored();
        var store = new InMemoryPairedConsoleStore([console]);

        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, new InMemorySettingsStore());

        Assert.Empty(store.Load());
        Assert.Equal(string.Format(Strings.Console_Removed, "Den"), removal.Message);

        Assert.True(removal.Undo());
        Assert.Equal(console, Assert.Single(store.Load()));
    }

    [Fact]
    public void Undo_WorksOnce()
    {
        PairedConsole console = Stored();
        var store = new InMemoryPairedConsoleStore([console]);
        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, new InMemorySettingsStore());

        Assert.True(removal.Undo());
        store.Remove(console.Id);

        Assert.False(removal.Undo());
        Assert.Empty(store.Load());
    }

    [Fact]
    public void Undo_NeverOverwritesAConsoleAddedSince()
    {
        // Removed, then added again through the account: that record is newer and wins.
        PairedConsole console = Stored(cloudId: "duid-1");
        var store = new InMemoryPairedConsoleStore([console]);
        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, new InMemorySettingsStore());
        PairedConsole readded = console with { CredentialBlob = "new-blob" };
        store.Upsert(readded);

        Assert.False(removal.Undo());
        Assert.Equal("new-blob", Assert.Single(store.Load()).CredentialBlob);
    }

    [Fact]
    public void RemovingAConsoleOnTheAccount_ForgetsNotNow_SoItComesBackAsASuggestion()
    {
        PairedConsole console = Stored(cloudId: "duid-1");
        var store = new InMemoryPairedConsoleStore([console]);
        var settings = new InMemorySettingsStore(
            new RipcordSettings { DismissedSuggestions = "duid-0 DUID-1" });

        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, settings);

        Assert.Equal(["duid-0"], settings.Current.DismissedSuggestionIds());
        Assert.Equal(string.Format(Strings.Console_RemovedOnAccount, "Den"), removal.Message);
    }

    [Fact]
    public void RemovingAConsoleSuggestedFromThisNetwork_ForgetsNotNowByTheIdItReports()
    {
        PairedConsole console = Stored() with { HostId = "host-ps4" };
        var store = new InMemoryPairedConsoleStore([console]);
        var settings = new InMemorySettingsStore(new RipcordSettings { DismissedSuggestions = "duid-0 host-ps4" });

        ConsoleRemoval.Remove(console, store, settings);

        Assert.Equal(["duid-0"], settings.Current.DismissedSuggestionIds());
    }

    [Fact]
    public void Undo_AfterTheConsoleWasAddedAgainFromAway_LeavesOneCard()
    {
        // The re-added record is keyed by the account's id, not the removed one's id.
        PairedConsole console = Stored(cloudId: "duid-1");
        var store = new InMemoryPairedConsoleStore([console]);
        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, new InMemorySettingsStore());
        store.Add(new PairedConsole("duid-1", "PlayStation 5", string.Empty, "Ps5", string.Empty) { CloudDeviceId = "duid-1" });

        Assert.False(removal.Undo());
        Assert.Equal("duid-1", Assert.Single(store.Load()).Id);
    }

    [Fact]
    public void Undo_AfterANeverLinkedConsoleWasAddedAgainFromAway_LeavesOneCard()
    {
        // No identifier in common: only the name the console reports says it is the same one.
        PairedConsole console = Stored() with { ReportedName = "Living room" };
        var store = new InMemoryPairedConsoleStore([console]);
        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, new InMemorySettingsStore());
        store.Add(new PairedConsole("duid-1", "PlayStation 5", string.Empty, "Ps5", string.Empty)
        {
            CloudDeviceId = "duid-1",
            ReportedName = "living room",
        });

        Assert.False(removal.Undo());
        Assert.Single(store.Load());
    }

    [Fact]
    public void Undo_PutsBackAConsole_WhoseNameAnotherStoredConsoleAlreadyHad()
    {
        PairedConsole console = Stored() with { ReportedName = "PS5" };
        PairedConsole twin = Stored("host-2") with { ReportedName = "PS5", Host = "10.0.0.6" };
        var store = new InMemoryPairedConsoleStore([console, twin]);
        ConsoleRemoval removal = ConsoleRemoval.Remove(console, store, new InMemorySettingsStore());

        Assert.True(removal.Undo());
        Assert.Equal(2, store.Load().Count);
    }
}
