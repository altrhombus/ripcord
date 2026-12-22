using Ripcord.Core.Consoles;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>Which stored records are one console, and what adding it again keeps.</summary>
public class ConsoleIdentityTests
{
    private static PairedConsole Paired(string id, string host = "10.0.0.5", string? hostId = null, string? cloudId = null) =>
        new(Id: id, Name: "PlayStation 5", Host: host, Platform: "Ps5", CredentialBlob: "blob")
        {
            HostId = hostId,
            CloudDeviceId = cloudId,
        };

    // As NewPairing.FromAccount builds it: the account's id, no address, no credential.
    private static PairedConsole FromAway(string cloudId, string name = "Living room") =>
        new(Id: cloudId, Name: "PlayStation 5", Host: string.Empty, Platform: "Ps5", CredentialBlob: string.Empty)
        {
            CloudDeviceId = cloudId,
            ReportedName = name,
        };

    [Fact]
    public void TheSameId_IsTheSameConsole_WhateverTheCase()
        => Assert.True(PairedConsoleStore.IsSameConsole(Paired("HOST-1"), Paired("host-1", host: "10.0.0.9")));

    [Fact]
    public void ARecordKeyedByTheAccountsId_IsTheOneLinkedToIt()
        => Assert.True(PairedConsoleStore.IsSameConsole(
            Paired("host-1", hostId: "host-1", cloudId: "duid-1"), FromAway("duid-1")));

    [Fact]
    public void ARecordThatLearnedItsHostId_IsTheOneKeyedByIt()
        => Assert.True(PairedConsoleStore.IsSameConsole(
            FromAway("duid-1") with { HostId = "host-1" }, Paired("host-1", hostId: "host-1")));

    [Fact]
    public void NoSharedIdentifier_IsAnotherConsole_EvenAtTheSameAddressOrName()
    {
        PairedConsole one = Paired("host-1", hostId: "host-1") with { ReportedName = "PS5" };
        PairedConsole other = Paired("host-2", hostId: "host-2") with { ReportedName = "PS5" };

        Assert.False(PairedConsoleStore.IsSameConsole(one, other));
        Assert.False(PairedConsoleStore.IsSameConsole(one, FromAway("duid-9", "PS5")));
    }

    [Fact]
    public void AnAddressCountsOnlyForARecordKeyedByIt()
    {
        Assert.True(PairedConsoleStore.IsSameConsole(Paired("10.0.0.5"), Paired("host-1", hostId: "host-1")));
        Assert.False(PairedConsoleStore.IsSameConsole(FromAway("duid-1"), FromAway("duid-2")));
    }

    [Fact]
    public void AddingAStoredConsoleFromAway_KeepsItsCardAndCredential_AndLinksIt()
    {
        PairedConsole stored = Paired("host-1", hostId: "host-1", cloudId: "duid-1") with
        {
            Nickname = "Den",
            LastConnectedUtc = DateTimeOffset.UnixEpoch,
        };
        var store = new InMemoryPairedConsoleStore([Paired("host-0", host: "10.0.0.4"), stored]);

        PairedConsole result = store.Add(FromAway("duid-1"));

        Assert.Equal(stored with { ReportedName = "Living room" }, result);
        Assert.Equal(["host-0", "host-1"], store.Load().Select(c => c.Id));
        Assert.Equal(result, store.Load()[1]);
    }

    [Fact]
    public void PairingAStoredConsoleAgain_TakesTheNewCredentialAndAddress_AndKeepsWhatThePlayerSet()
    {
        var paired = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        PairedConsole stored = FromAway("duid-1") with { Nickname = "Den", LastConnectedUtc = DateTimeOffset.UnixEpoch };
        var store = new InMemoryPairedConsoleStore([stored]);
        PairedConsole fresh = Paired("host-1", host: "10.0.0.7", hostId: "host-1", cloudId: "duid-1") with
        {
            CredentialBlob = "new-blob",
            PairedUtc = paired,
            SystemVersion = "1.0",
        };

        PairedConsole result = store.Add(fresh);

        Assert.Equal(result, Assert.Single(store.Load()));
        Assert.Equal("duid-1", result.Id);
        Assert.Equal("Den", result.Nickname);
        Assert.Equal(DateTimeOffset.UnixEpoch, result.LastConnectedUtc);
        Assert.Equal("new-blob", result.StoredBlob);
        Assert.Equal("10.0.0.7", result.Host);
        Assert.Equal("host-1", result.HostId);
        Assert.Equal(paired, result.PairedUtc);
        Assert.Equal("1.0", result.SystemVersion);
        Assert.Equal("Living room", result.ReportedName);
    }

    [Fact]
    public void ARecordKeyedByItsAddress_TakesTheIdTheConsoleReports()
    {
        var store = new InMemoryPairedConsoleStore([Paired("10.0.0.5") with { Nickname = "Den" }]);

        PairedConsole result = store.Add(Paired("host-1", hostId: "host-1"));

        Assert.Equal("host-1", result.Id);
        Assert.Equal("Den", result.Nickname);
        Assert.Single(store.Load());
    }

    [Fact]
    public void AConsoleNotStored_IsAppendedAsGiven()
    {
        var store = new InMemoryPairedConsoleStore([Paired("host-1", hostId: "host-1")]);
        PairedConsole away = FromAway("duid-2");

        Assert.Equal(away, store.Add(away));
        Assert.Equal(2, store.Load().Count);
    }

    [Fact]
    public void Upsert_ReplacesEveryRecordOfTheSameConsole()
    {
        var store = new InMemoryPairedConsoleStore(
            [Paired("host-1", hostId: "host-1"), Paired("host-2", hostId: "host-2"), FromAway("duid-1")]);
        PairedConsole whole = Paired("host-1", hostId: "host-1", cloudId: "duid-1");

        store.Upsert(whole);

        Assert.Equal([whole, Paired("host-2", hostId: "host-2")], store.Load());
    }
}
