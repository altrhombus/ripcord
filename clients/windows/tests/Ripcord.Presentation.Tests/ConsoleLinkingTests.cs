using Ripcord.Core.Consoles;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Resources;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>Link to your account, the data half (docs/console-flow.md, step 4, change 5).</summary>
public class ConsoleLinkingTests
{
    private static PairedConsole Stored(string id, string? cloudId = null, string platform = "Ps5") =>
        new(Id: id, Name: "PlayStation 5", Host: "10.0.0.5", Platform: platform, CredentialBlob: "blob")
        {
            ReportedName = "PS5-8A2F",
            CloudDeviceId = cloudId,
        };

    private static CloudConsole Listed(string id, string name, string? platform = "PS5") =>
        new(id, name, RemotePlayEnabled: true, CanWakeRemotely: true, Platform: platform);

    [Fact]
    public void OnlyAnUnlinkedCard_OffersLink()
    {
        Assert.True(ConsoleLinking.CanLink(Stored("host-1")));
        Assert.False(ConsoleLinking.CanLink(Stored("host-1", "duid-lr")));
    }

    [Fact]
    public void APs4_NeverOffersLink()
    {
        // A PS4 is woken through the account by online ID, carries no CloudDeviceId, and is never in the
        // (PS5-only) account list, so Link has no target. It must not appear even on an unlinked PS4 card.
        Assert.False(ConsoleLinking.CanLink(Stored("host-1", platform: "Ps4")));
        Assert.False(ConsoleLinking.CanLink(Stored("host-1", "duid-lr", platform: "Ps4")));
    }

    [Fact]
    public void Choices_AreTheAccountsConsolesOfItsFamily_ThatNoOtherCardHolds()
    {
        PairedConsole card = Stored("host-1");
        PairedConsole other = Stored("host-2", "duid-den");
        ConsoleLinkChoices offer = ConsoleLinking.Choices(
            card,
            [Listed("duid-lr", "Living room"), Listed("duid-den", "Den"), Listed("duid-old", "Old", "PS4"), Listed("duid-x", "Unknown", null)],
            [card, other]);

        Assert.Equal(["duid-lr", "duid-x"], offer.Choices.Select(c => c.Id));
        Assert.Null(offer.Problem);
    }

    [Fact]
    public void NothingToPick_SaysSo()
    {
        PairedConsole card = Stored("host-1");
        ConsoleLinkChoices offer = ConsoleLinking.Choices(card, [Listed("duid-old", "Old", "PS4")], [card]);

        Assert.Empty(offer.Choices);
        Assert.Equal(Strings.Console_LinkNone, offer.Problem);
    }

    [Fact]
    public void Link_SetsTheAccountLink_AndKeepsEverythingElse()
    {
        PairedConsole card = Stored("host-1") with { Nickname = "Den" };
        var store = new InMemoryPairedConsoleStore([card]);

        PairedConsole? linked = ConsoleLinking.Link(store, card, Listed("duid-lr", "Living room"));

        Assert.Equal(card with { CloudDeviceId = "duid-lr" }, linked);
        Assert.Equal(card with { CloudDeviceId = "duid-lr" }, Assert.Single(store.Load()));
        Assert.Equal(string.Format(Strings.Console_Linked, "Living room"), ConsoleLinking.Linked(Listed("duid-lr", "Living room")));
    }

    [Fact]
    public void Link_RefusesAnEntryAnotherCardTookMeanwhile()
    {
        PairedConsole card = Stored("host-1");
        PairedConsole other = Stored("host-2", "duid-lr");
        var store = new InMemoryPairedConsoleStore([card, other]);

        Assert.Null(ConsoleLinking.Link(store, card, Listed("duid-lr", "Living room")));
        Assert.Null(store.Load().Single(c => c.Id == "host-1").CloudDeviceId);
    }
}
