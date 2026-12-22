using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Core.Platform;
using Ripcord.Core.Security;

namespace Ripcord.Core.Consoles;

/// <summary>
/// Local persistence for paired consoles: a JSON file in the platform config directory, with the credential
/// blob encrypted at rest via <see cref="ICredentialProtector"/> (DPAPI on Windows). Writes are atomic (temp
/// file + move). The location comes from <see cref="IPlatformPaths"/>, never a hardcoded path.
/// </summary>
public sealed partial class PairedConsoleStore : IPairedConsoleStore
{
    // Source-generated: reflection-based JSON does not survive trimming.
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(List<PairedConsole>))]
    private partial class PairedConsoleContext : JsonSerializerContext;

    private readonly string _path;
    private readonly ICredentialProtector _protector;

    // One read-modify-write at a time: the reachability monitor, account repair and pairing all write, and
    // unserialised they would lose each other's changes. Static, because the file is one per process.
    private static readonly Lock WriteGate = new();

    public PairedConsoleStore(IPlatformPaths? paths = null, ICredentialProtector? protector = null)
    {
        IPlatformPaths resolved = paths ?? new DefaultPlatformPaths();
        _path = Path.Combine(resolved.ConfigDirectory, "consoles.json");
        _protector = protector ?? CredentialProtection.ForCurrentPlatform();
    }

    /// <summary>How credentials are protected at rest, for the settings UI to report.</summary>
    public string ProtectionDescription => _protector.Description;

    /// <summary>True when the stored credentials are encrypted on this platform.</summary>
    public bool CredentialsEncrypted => _protector.IsRealProtection;

    public bool CanSaveCredentials => _protector is not UnavailableCredentialProtector;

    /// <summary>Encrypt a pairing record for storage.</summary>
    public string EncodeBlob(byte[] pairingRecord) => PairedConsoleBlob.Encode(pairingRecord, _protector);

    /// <summary>Decrypt a stored blob using this store's protector. Null means undecryptable.</summary>
    public byte[]? DecodeBlob(string stored) => PairedConsoleBlob.Decode(stored, _protector);

    public List<PairedConsole> Load()
    {
        try
        {
            return LoadForUpdate();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable store must not brick the app. Only for reading: an update reads with
            // LoadForUpdate, so a passing failure can't turn into a save of an empty list.
            return [];
        }
    }

    public void Save(List<PairedConsole> consoles)
    {
        lock (WriteGate)
        {
            SaveUnlocked(consoles);
        }
    }

    /// <summary>Add or replace a console and persist. A replaced console keeps its place in the list.</summary>
    public List<PairedConsole> Upsert(PairedConsole console)
    {
        lock (WriteGate)
        {
            List<PairedConsole> list = LoadForUpdate();
            ReplaceInPlace(list, console);
            SaveUnlocked(list);
            return list;
        }
    }

    /// <inheritdoc />
    public List<PairedConsole> Update(string id, Func<PairedConsole, PairedConsole> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (WriteGate)
        {
            List<PairedConsole> list = LoadForUpdate();
            if (ApplyUpdate(list, id, change))
            {
                SaveUnlocked(list);
            }

            return list;
        }
    }

    /// <summary>Replaces the console with <paramref name="id"/> by its change, in place; false when it isn't there.</summary>
    internal static bool ApplyUpdate(List<PairedConsole> list, string id, Func<PairedConsole, PairedConsole> change)
    {
        int index = list.FindIndex(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        list[index] = change(list[index]);
        return true;
    }

    /// <summary>Forget a console by its <see cref="PairedConsole.Id"/>.</summary>
    public List<PairedConsole> Remove(string id)
    {
        lock (WriteGate)
        {
            List<PairedConsole> list = LoadForUpdate();
            list.RemoveAll(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            SaveUnlocked(list);
            return list;
        }
    }

    /// <summary>
    /// The stored list for a read-modify-write. A file that can't be read right now throws instead of reading as
    /// empty, so the write after it cannot save over every pairing. A corrupt file reads as empty, as Load's does.
    /// </summary>
    private List<PairedConsole> LoadForUpdate()
    {
        if (!File.Exists(_path))
        {
            return [];
        }

        string json = ReadWithRetry(_path);
        try
        {
            return JsonSerializer.Deserialize(json, PairedConsoleContext.Default.ListPairedConsole) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A sharing violation is usually a moment long (an antivirus scan, a backup), so it is tried a few times.
    private static string ReadWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(50 * attempt);
            }
        }
    }

    private void SaveUnlocked(List<PairedConsole> consoles)
    {
        // Temp file + move, so an interrupted write cannot destroy the existing pairings. A temp name of its
        // own per write, so two writers can never interleave in one file.
        string tmp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(consoles, PairedConsoleContext.Default.ListPairedConsole));
            File.Move(tmp, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Replace <paramref name="console"/>'s record where it stands, or append it when it is new. In place, so a
    /// connect that stamps <see cref="PairedConsole.LastConnectedUtc"/> does not move the console in the list.
    /// Stale duplicates of the same console are dropped; the record takes the place of the first.
    /// </summary>
    internal static void ReplaceInPlace(List<PairedConsole> list, PairedConsole console)
    {
        int index = list.FindIndex(c => IsSameConsole(c, console));
        if (index < 0)
        {
            list.Add(console);
            return;
        }

        // Every match is at or after index, so removing them leaves index where it was.
        list.RemoveAll(c => IsSameConsole(c, console));
        list.Insert(index, console);
    }

    /// <summary>
    /// Whether two records are the same physical console: the same <see cref="PairedConsole.Id"/>, which is the
    /// console's own host-id once discovery has supplied one, so it follows the console to a new DHCP lease. The
    /// address counts only for a record written before host-ids were stored, whose id is its address. Counted for
    /// every record, a console moving onto an address another had held would delete the other's record.
    /// </summary>
    internal static bool IsSameConsole(PairedConsole a, PairedConsole b) =>
        string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase)
        || ((IsAddressKeyed(a) || IsAddressKeyed(b))
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase));

    // A record from before host-ids were stored: its id is its address.
    private static bool IsAddressKeyed(PairedConsole c) => string.Equals(c.Id, c.Host, StringComparison.OrdinalIgnoreCase);
}
