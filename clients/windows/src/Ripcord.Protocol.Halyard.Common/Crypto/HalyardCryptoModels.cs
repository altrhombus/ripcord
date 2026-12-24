namespace Ripcord.Protocol.Halyard.Common.Crypto;

/// <summary>Input to first-time registration (obtaining a registration key for this client+console+account).</summary>
/// <param name="ConsoleId">Discovery identity of the console being paired.</param>
/// <param name="ConsoleHost">The console's address (registration is HTTP/1.1 over TCP 9295, spec §2.0).</param>
/// <param name="AccountId">The PSN account id (obtained via cloud sign-in) that owns the pairing.</param>
/// <param name="Passcode">The 8-digit passcode the user reads off the console (Settings → Remote Play →
/// link device). The top 4 digits key the registration auth (a %04d-formatted vendor registration tag, spec §2.0).</param>
/// <param name="ClientDeviceId">This client's 16-byte device id (RP-Did material).</param>
/// <param name="Platform">Selects the registration endpoint (<c>/sie/ps5/…</c> vs <c>/sie/ps4/…</c>).</param>
public sealed record HalyardRegistrationRequest(
    string ConsoleId,
    string ConsoleHost,
    string AccountId,
    string Passcode,
    ReadOnlyMemory<byte> ClientDeviceId,
    HalyardConsolePlatform Platform = HalyardConsolePlatform.Ps5)
{
    /// <summary>
    /// The account ("web"/no-PIN) route's 16-byte registration seed, recovered from the console-delivered
    /// <c>customData1</c> via <see cref="Crypto.V1.HalyardAccountSeedDelivery"/>. When set, registration takes
    /// the account path (transport key = <c>seed XOR registrationTable[selector]</c>) and
    /// <see cref="Passcode"/> is ignored; empty means the PIN route.
    /// </summary>
    public ReadOnlyMemory<byte> AccountSeed { get; init; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// The v2 PIN-registration <c>RP-Hmac</c> header value (base64 of <c>HMAC-SHA256(K16_reg, PIN u32 LE)</c>)
    /// for a v2-capable PS5 PIN pairing; <see langword="null"/> otherwise (v1, PS4, the account route). With
    /// it the console pairs the client as v2-capable.
    /// </summary>
    public string? RegistrationHmacBase64 { get; init; }
}

/// <summary>Which console family is being paired - picks the registration endpoint path (spec §2.0).</summary>
public enum HalyardConsolePlatform
{
    Ps5,
    Ps4,
}

/// <summary>
/// Result of first-time registration. On success <see cref="Record"/> is the full pairing record (registkey
/// + companion + keytype) that every later session depends on.
/// </summary>
public sealed record HalyardRegistrationResult(bool Succeeded, string? FailureReason, HalyardPairingRecord? Record);
