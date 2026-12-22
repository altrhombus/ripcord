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
    public PairedConsole Add(PairedConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);
        lock (WriteGate)
        {
            List<PairedConsole> list = LoadForUpdate();
            PairedConsole stored = AddInPlace(list, console);
            SaveUnlocked(list);
            return stored;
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
    /// <see cref="IPairedConsoleStore.Add"/> on a list: merges into the stored record of the same console, where
    /// it stands, or appends. Returns the record as stored.
    /// </summary>
    internal static PairedConsole AddInPlace(List<PairedConsole> list, PairedConsole console)
    {
        int index = list.FindIndex(c => IsSameConsole(c, console));
        if (index < 0)
        {
            list.Add(console);
            return console;
        }

        PairedConsole merged = Merge(list[index], console);
        list.RemoveAll(c => IsSameConsole(c, console));
        list.Insert(index, merged);
        return merged;
    }

    /// <summary>
    /// The stored record after the same console is added or paired again. What the player owns stays: the id
    /// other settings refer to, the nickname, when it was last played. What <paramref name="fresh"/> knows
    /// replaces the rest; what it lacks (an away add carries no credential, address or host id) is kept.
    /// </summary>
    private static PairedConsole Merge(PairedConsole stored, PairedConsole fresh)
    {
        bool paired = !string.IsNullOrEmpty(fresh.StoredBlob);
        return stored with
        {
            // An address is not an identity: a record keyed by one takes the id the console reports.
            Id = IsAddressKeyed(stored) ? fresh.Id : stored.Id,
            Name = fresh.Name,
            Platform = fresh.Platform,
            Host = string.IsNullOrEmpty(fresh.Host) ? stored.Host : fresh.Host,
            CredentialBlob = paired ? fresh.CredentialBlob : stored.CredentialBlob,
            LegacyCredentialBlobHex = paired ? fresh.LegacyCredentialBlobHex : stored.LegacyCredentialBlobHex,
            PairedUtc = paired ? fresh.PairedUtc : stored.PairedUtc,
            HostId = Known(fresh.HostId) ?? stored.HostId,
            CloudDeviceId = Known(fresh.CloudDeviceId) ?? stored.CloudDeviceId,
            ReportedName = Known(fresh.ReportedName) ?? stored.ReportedName,
            SystemVersion = Known(fresh.SystemVersion) ?? stored.SystemVersion,
        };
    }

    /// <summary>
    /// Whether two records are the same physical console. The one place this is decided. They are when they
    /// share an identifier: the <see cref="PairedConsole.Id"/>, the host-id the console reports on its network,
    /// or the account's id for it, compared across all three because a record's id is whichever of the others
    /// was known when it was made. Never by name: two consoles can share one. The address counts only for a
    /// record written before host-ids were stored, whose id is its address; counted for every record, a console
    /// moving onto an address another had held would delete the other's record.
    /// </summary>
    public static bool IsSameConsole(PairedConsole a, PairedConsole b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        foreach (string? mine in (ReadOnlySpan<string?>)[a.Id, a.HostId, a.CloudDeviceId])
        {
            if (string.IsNullOrEmpty(mine))
            {
                continue;
            }

            foreach (string? theirs in (ReadOnlySpan<string?>)[b.Id, b.HostId, b.CloudDeviceId])
            {
                if (string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return (IsAddressKeyed(a) || IsAddressKeyed(b))
            && !string.IsNullOrEmpty(a.Host)
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Known(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // A record from before host-ids were stored: its id is its address.
    private static bool IsAddressKeyed(PairedConsole c) => string.Equals(c.Id, c.Host, StringComparison.OrdinalIgnoreCase);
}
