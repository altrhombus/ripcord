using System.Text.Json.Serialization;

namespace Ripcord.Core.Consoles;

/// <summary>A console this client has paired with, plus its pairing-record credential.</summary>
/// <param name="CredentialBlob">
/// The serialized pairing record as stored on disk, encrypted at rest (see <see cref="PairedConsoleBlob"/>).
/// Never log or display it.
/// </param>
public sealed record PairedConsole(string Id, string Name, string Host, string Platform, string CredentialBlob)
{
    /// <summary>
    /// The JSON name a plaintext-hex credential is stored under in a <c>consoles.json</c> written before
    /// credentials were encrypted at rest. Read so that such a file still deserializes; never written back out.
    /// </summary>
    [JsonPropertyName("CredentialBlobHex")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyCredentialBlobHex { get; init; }

    // Optional display fields. Keep them init properties and never required: a consoles.json written without
    // them must still deserialize, or every already-paired console disappears from the list on upgrade.

    /// <summary>What the user chose to call this console. Wins over what the console calls itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Nickname { get; init; }

    /// <summary>The <c>host-name</c> the console broadcast over SRCH when it was paired.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportedName { get; init; }

    /// <summary>
    /// The console's own <c>host-id</c>. Stable across a DHCP lease change, unlike <see cref="Host"/>, so
    /// <see cref="Id"/> is set from this when discovery supplies it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostId { get; init; }

    /// <summary>The system version reported at pairing time. Shown in the details flyout; never acted on.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemVersion { get; init; }

    /// <summary>
    /// When this console was paired. A console can refuse a connect for a few seconds after a pairing (its
    /// <c>/sess/init</c> answers 403), so a connect soon after this retries a refusal once. Absent in older
    /// records.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PairedUtc { get; init; }

    /// <summary>When a stream was last started to this console, for the "played 2 hours ago" line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastConnectedUtc { get; init; }

    /// <summary>
    /// The console's device id as the account service knows it. Learned only by being signed in while this
    /// console appeared in the account's list. Distinct from <see cref="HostId"/>, which the console broadcasts
    /// on the local network; neither can be derived from the other. A remote wake is addressed by this one.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CloudDeviceId { get; init; }

    /// <summary>
    /// The account reaches a different console of this family and only ever one, so this one is played on its
    /// own network. Set and cleared by what the account route's connects show.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AccountCannotWake { get; init; }

    /// <summary>
    /// The console ended a session that asked for more than 720p, so it is asked for no more. Never cleared:
    /// it is the console's hardware.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamsNoHigherThan720p { get; init; }

    /// <summary>The console's model, when a session learned one more exact than its platform. Shown in its details.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    /// <summary>
    /// What to show as this console's name: the nickname, else what the console calls itself, else
    /// <see cref="Name"/> (the family label in older records).
    /// </summary>
    [JsonIgnore]
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Nickname) ? Nickname!
        : !string.IsNullOrWhiteSpace(ReportedName) ? ReportedName!
        : Name;

    /// <summary>
    /// The stored blob, preferring the current property and falling back to the pre-encryption one. Read this,
    /// not <see cref="CredentialBlob"/>.
    /// </summary>
    [JsonIgnore]
    public string StoredBlob =>
        !string.IsNullOrEmpty(CredentialBlob) ? CredentialBlob : LegacyCredentialBlobHex ?? string.Empty;
}
