using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Core.Discovery;
using Ripcord.Core.Platform;
using Ripcord.Core.Security;

namespace Ripcord.Protocol.Halyard.Session;

/// <summary>
/// A file-backed <see cref="IConsoleCredentialStore"/>: a JSON map of <c>consoleId → blob(hex)</c>, where the
/// blob is a serialized <see cref="Common.Crypto.HalyardPairingRecord"/> (registkey + companion + keytype).
///
/// <para>
/// The blob authenticates this client to the console, so it is encrypted at rest through
/// <see cref="ICredentialProtector"/> (DPAPI on Windows). A plaintext-hex entry is still readable by
/// <see cref="LoadAsync"/>, and the next save rewrites it protected. <see cref="ForCurrentUser"/> is the app
/// default (<c>credentials.json</c> under <see cref="IPlatformPaths.ConfigDirectory"/>).
/// </para>
/// </summary>
public sealed partial class HalyardPairingCredentialStore : IConsoleCredentialStore
{
    private readonly string _path;
    private readonly ICredentialProtector _protector;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Source-generated: a trimmed build that could not read the store would present the install as unpaired.
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    private partial class CredentialMapContext : JsonSerializerContext;

    /// <summary>Marks an entry as ciphertext, as opposed to a legacy plaintext-hex entry.</summary>
    private const string ProtectedPrefix = "dpapi:";

    public HalyardPairingCredentialStore(string path, ICredentialProtector? protector = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _protector = protector ?? CredentialProtection.ForCurrentPlatform();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    /// <summary>How the credentials are protected at rest, for display.</summary>
    public string ProtectionDescription => _protector.Description;

    /// <summary>The per-user default store (<c>credentials.json</c> in the platform config directory).</summary>
    public static HalyardPairingCredentialStore ForCurrentUser(
        IPlatformPaths? paths = null, ICredentialProtector? protector = null)
    {
        IPlatformPaths resolved = paths ?? new DefaultPlatformPaths();
        return new HalyardPairingCredentialStore(Path.Combine(resolved.ConfigDirectory, "credentials.json"), protector);
    }

    public async Task SaveAsync(string consoleId, byte[] registrationKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        ArgumentNullException.ThrowIfNull(registrationKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Dictionary<string, string> map = await ReadAsync(cancellationToken).ConfigureAwait(false);
            map[consoleId] = ProtectedPrefix + Convert.ToBase64String(_protector.Protect(registrationKey));
            await WriteAsync(map, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<byte[]?> LoadAsync(string consoleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Dictionary<string, string> map = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return map.TryGetValue(consoleId, out string? stored) && stored is not null
                ? Decode(stored)
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string consoleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Dictionary<string, string> map = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (map.Remove(consoleId))
                await WriteAsync(map, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Decodes a stored entry. Protected entries carry a prefix; anything else is read as a legacy plaintext
    /// hex blob. A protected entry that will not decrypt (different user or machine, corrupt file) returns
    /// null, which the caller treats as not paired.
    /// </summary>
    private byte[]? Decode(string stored)
    {
        try
        {
            if (stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                return _protector.Unprotect(Convert.FromBase64String(stored[ProtectedPrefix.Length..]));
            }

            return Convert.FromHexString(stored);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async Task<Dictionary<string, string>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return new(StringComparer.Ordinal);
        try
        {
            await using FileStream fs = File.OpenRead(_path);
            var map = await JsonSerializer.DeserializeAsync(fs, CredentialMapContext.Default.DictionaryStringString, cancellationToken).ConfigureAwait(false);
            return map ?? new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            // A corrupt file reads as empty; the next save rewrites it.
            return new(StringComparer.Ordinal);
        }
    }

    private async Task WriteAsync(Dictionary<string, string> map, CancellationToken cancellationToken)
    {
        // Write to a temp file and move it into place, so a crash mid-write cannot corrupt the store.
        string tmp = _path + ".tmp";
        await using (FileStream fs = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(fs, map, CredentialMapContext.Default.DictionaryStringString, cancellationToken).ConfigureAwait(false);
        }
        File.Move(tmp, _path, overwrite: true);
    }
}
