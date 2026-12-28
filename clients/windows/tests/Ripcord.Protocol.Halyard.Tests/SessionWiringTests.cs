using Ripcord.Core.Discovery;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The connect-path wiring: the file credential store (<see cref="HalyardPairingCredentialStore"/>), the
/// control-secrets loader and the session factory.
/// </summary>
public class SessionWiringTests
{
    private static string TempPath()
        => Path.Combine(Path.GetTempPath(), "ripcord-tests", Guid.NewGuid().ToString("N"), "credentials.json");

    [Fact]
    public async Task CredentialStore_RoundTripsAPairingRecordBlob()
    {
        var store = new HalyardPairingCredentialStore(TempPath());
        // Synthetic credentials. These must never be real: a registration key and companion together are the
        // pairing credential for a specific console.
        var record = new HalyardPairingRecord(
            RegistrationKey: "1a2b3c4d"u8.ToArray(),
            Companion: Convert.FromHexString("000102030405060708090a0b0c0d0e0f"),
            KeyType: 2);

        await store.SaveAsync("console-A", record.Serialize(), CancellationToken.None);
        byte[]? blob = await store.LoadAsync("console-A", CancellationToken.None);

        Assert.NotNull(blob);
        Assert.True(HalyardPairingRecord.TryDeserialize(blob, out var back));
        Assert.Equal(record.RegistrationKey, back!.RegistrationKey);
        Assert.Equal(record.Companion, back.Companion);
        Assert.Equal(record.KeyType, back.KeyType);
    }

    [Fact]
    public async Task CredentialStore_MissingIdReturnsNull_AndRemoveWorks()
    {
        var store = new HalyardPairingCredentialStore(TempPath());
        Assert.Null(await store.LoadAsync("nope", CancellationToken.None));

        await store.SaveAsync("c1", [1, 2, 3], CancellationToken.None);
        await store.SaveAsync("c2", [4, 5, 6], CancellationToken.None);   // second entry persists alongside
        Assert.Equal(new byte[] { 1, 2, 3 }, await store.LoadAsync("c1", CancellationToken.None));

        await store.RemoveAsync("c1", CancellationToken.None);
        Assert.Null(await store.LoadAsync("c1", CancellationToken.None));
        Assert.Equal(new byte[] { 4, 5, 6 }, await store.LoadAsync("c2", CancellationToken.None)); // c2 untouched
    }

    [Fact]
    public async Task CredentialStore_OverwritesSameId()
    {
        var store = new HalyardPairingCredentialStore(TempPath());
        await store.SaveAsync("c", [0xAA], CancellationToken.None);
        await store.SaveAsync("c", [0xBB, 0xCC], CancellationToken.None);
        Assert.Equal(new byte[] { 0xBB, 0xCC }, await store.LoadAsync("c", CancellationToken.None));
    }

    [Fact]
    public async Task CredentialStore_ToleratesCorruptFile()
    {
        string path = TempPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{ this is not valid json ");
        var store = new HalyardPairingCredentialStore(path);

        Assert.Null(await store.LoadAsync("c", CancellationToken.None));   // does not throw
        await store.SaveAsync("c", [7], CancellationToken.None);           // recovers by rewriting
        Assert.Equal(new byte[] { 7 }, await store.LoadAsync("c", CancellationToken.None));
    }
}
