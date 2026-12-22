namespace Ripcord.Core.Consoles;

/// <summary>
/// Local persistence for the consoles this client has paired with. <see cref="InMemoryPairedConsoleStore"/> is
/// the substitute for tests.
/// </summary>
public interface IPairedConsoleStore
{
    /// <summary>How credentials are protected at rest, for the settings UI to report.</summary>
    string ProtectionDescription { get; }

    /// <summary>True when the stored credentials are encrypted on this platform.</summary>
    bool CredentialsEncrypted { get; }

    /// <summary>
    /// False when credentials cannot be saved at all, because this platform promises encryption and cannot
    /// provide it (Windows without DPAPI). Pairing then fails rather than storing a credential in the clear.
    /// </summary>
    bool CanSaveCredentials => true;

    /// <summary>Every paired console. Empty when nothing has been paired, or when the store is unreadable.</summary>
    List<PairedConsole> Load();

    /// <summary>Replace the stored set wholesale.</summary>
    void Save(List<PairedConsole> consoles);

    /// <summary>
    /// Add or replace one console and persist. Returns the resulting set. A replaced console keeps its place in
    /// the list.
    /// </summary>
    List<PairedConsole> Upsert(PairedConsole console);

    /// <summary>
    /// Store a console just added or paired, and return it as stored. When the same console is already stored
    /// (<see cref="PairedConsoleStore.IsSameConsole"/>), that record stays where it is and keeps its id, its
    /// nickname and when it was last played; it takes the new credential, address and identifiers, and keeps
    /// its own where the new record has none. Use this, not <see cref="Upsert"/>, for anything a pairing or an
    /// Add produced.
    /// </summary>
    PairedConsole Add(PairedConsole console);

    /// <summary>
    /// Change one stored console in place, under the store's write gate: <paramref name="change"/> is given the
    /// record as stored now and returns its replacement. Use this, not <see cref="Upsert"/>, for a one-field change
    /// made from a held copy, which written whole would put back anything changed since (such as a credential a
    /// session rolled forward). A console no longer stored is not added back. Returns the resulting set.
    /// </summary>
    List<PairedConsole> Update(string id, Func<PairedConsole, PairedConsole> change);

    /// <summary>Forget a console by its <see cref="PairedConsole.Id"/>. Returns the resulting set.</summary>
    List<PairedConsole> Remove(string id);

    /// <summary>Wrap a serialized pairing record for storage.</summary>
    string EncodeBlob(byte[] pairingRecord);

    /// <summary>Unwrap a stored blob. Null means undecryptable: treat as not paired.</summary>
    byte[]? DecodeBlob(string stored);
}
