using Ripcord.Core.Discovery;

namespace Ripcord.Core.Consoles;

/// <summary>
/// Bridges paired-console persistence (<see cref="IPairedConsoleStore"/>, written by the pairing flow) to the
/// session layer's <see cref="IConsoleCredentialStore"/> seam. A session loads the credential blob (the serialized
/// pairing record) for the console it is connecting to; pairing writes it. A session writes it back in one case:
/// a v2 session rolls the pairing's session token forward, and the next session needs the new one.
/// </summary>
public sealed class PairedConsoleCredentialStore : IConsoleCredentialStore
{
    private readonly IPairedConsoleStore _store;

    public PairedConsoleCredentialStore(IPairedConsoleStore store)
        => _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<byte[]?> LoadAsync(string consoleId, CancellationToken cancellationToken)
    {
        // The session keys by ConsoleId (= the console host); paired consoles store both Id and Host as that host.
        PairedConsole? console = _store.Load().Find(c =>
            string.Equals(c.Id, consoleId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Host, consoleId, StringComparison.OrdinalIgnoreCase));

        // Decrypt through the store's protector; null (wrong user/machine, corrupt entry) surfaces as
        // "not paired", which the session reports cleanly instead of throwing mid-connect.
        // StoredBlob, not CredentialBlob: it falls back to the pre-encryption property name so an existing
        // consoles.json keeps working after the upgrade.
        byte[]? blob = string.IsNullOrEmpty(console?.StoredBlob)
            ? null
            : _store.DecodeBlob(console!.StoredBlob);
        return Task.FromResult(blob);
    }

    /// <summary>
    /// Replace the stored pairing record of a console already paired, matched as <see cref="LoadAsync"/> matches
    /// it. Only the credential changes, through <see cref="IPairedConsoleStore.Update"/>, so the rest of the record
    /// stays as stored. A console that isn't stored (forgotten mid-session) is not added back.
    /// </summary>
    public Task SaveAsync(string consoleId, byte[] registrationKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registrationKey);
        PairedConsole? console = _store.Load().Find(c =>
            string.Equals(c.Id, consoleId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Host, consoleId, StringComparison.OrdinalIgnoreCase));
        if (console is not null)
        {
            string blob = _store.EncodeBlob(registrationKey);
            _store.Update(console.Id, stored => stored with { CredentialBlob = blob, LegacyCredentialBlobHex = null });
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string consoleId, CancellationToken cancellationToken)
    {
        _store.Remove(consoleId); // the store keys removal by host
        return Task.CompletedTask;
    }
}
