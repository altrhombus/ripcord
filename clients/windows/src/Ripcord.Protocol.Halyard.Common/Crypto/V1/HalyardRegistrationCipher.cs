using System.Security.Cryptography;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The v1 registration body cipher. One transport key + one per-pairing material protect both directions
/// via the §2.1 field cipher (AES-128-CFB, IV = HMAC-SHA256(contextKey, material‖be64(counter)),
/// contextKey = the PS5 HMAC key, counter 0).
///
/// <para>
/// The request body is <c>[0x1e0-byte context][encrypted field]</c>. The context is random except that the
/// material travels inside it in wrapped form, scattered to two fixed offsets, so the console can unwrap it
/// and derive the same IV. The key is <see cref="HalyardRegistrationKdf.DeriveKey"/>; the field plaintext is
/// <c>Client-Type: …\r\nNp-AccountId: …\r\n</c>; the response is the pairing record.
/// </para>
/// </summary>
public sealed class HalyardRegistrationCipher : IHalyardRegistrationCipher
{
    /// <summary>The random request context length; the encrypted field begins here (0x1e0 = 480).</summary>
    public const int ContextLength = 0x1e0;

    /// <summary>Both directions use counter 0 (capture-confirmed).</summary>
    public const ulong FieldCounter = 0;

    private readonly HalyardRegistrationKdf _kdf;
    private readonly byte[] _contextKey; // the field-cipher HMAC key: PS5 = B_eq_1, PS4 = B_eq_0

    public HalyardRegistrationCipher(HalyardRegistrationKdf kdf, ReadOnlySpan<byte> contextKey)
    {
        _kdf = kdf ?? throw new ArgumentNullException(nameof(kdf));
        if (contextKey.Length != 16)
            throw new ArgumentException("Context key must be 16 bytes.", nameof(contextKey));
        _contextKey = contextKey.ToArray();
    }

    public bool IsAvailable => true;

    // ---- IHalyardRegistrationCipher ----

    public HalyardRegistrationExchange BuildRequest(string passcode, ReadOnlySpan<byte> fieldPlaintext)
    {
        uint pin = HalyardRegistrationKdf.ParsePasscode(passcode);
        byte[] context = RandomNumberGenerator.GetBytes(ContextLength);
        byte[] material = RandomNumberGenerator.GetBytes(16);

        byte[] wrapped = _kdf.WrapMaterial(material, context);
        HalyardRegistrationKdf.ScatterWrapped(wrapped, context);

        // The key is read from the context after the material is scattered into it.
        byte[] field = FieldCrypto(context, pin, material).EncryptField(FieldCounter, fieldPlaintext);

        byte[] body = new byte[ContextLength + field.Length];
        context.CopyTo(body, 0);
        field.CopyTo(body, ContextLength);

        return new HalyardRegistrationExchange
        {
            RequestBody = body,
            Context = context,
            Material = material,
            Passcode = passcode,
        };
    }

    public byte[] DecryptResponse(HalyardRegistrationExchange exchange, ReadOnlySpan<byte> responseBody)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        return AccountFieldCrypto(exchange).DecryptField(FieldCounter, responseBody);
    }

    /// <summary>
    /// Builds the account ("web"/no-PIN) registration request. As <see cref="BuildRequest"/>, except that the
    /// transport key is <c>seed XOR registrationTable[selector]</c> (no passcode fold) and the material uses
    /// the account wrap. The 16-byte <paramref name="seed"/> comes from
    /// <see cref="HalyardAccountSeedDelivery"/>.
    /// </summary>
    public HalyardRegistrationExchange BuildAccountRequest(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> fieldPlaintext)
    {
        if (seed.Length != 16) throw new ArgumentException("Seed must be 16 bytes.", nameof(seed));
        byte[] context = RandomNumberGenerator.GetBytes(ContextLength);
        byte[] material = RandomNumberGenerator.GetBytes(16);

        // The account route's wrap, not the PIN route's: same table, different transform.
        byte[] wrapped = _kdf.WrapAccountMaterial(material, context);
        HalyardRegistrationKdf.ScatterWrapped(wrapped, context);

        byte[] field = AccountFieldCrypto(context, seed, material).EncryptField(FieldCounter, fieldPlaintext);

        byte[] body = new byte[ContextLength + field.Length];
        context.CopyTo(body, 0);
        field.CopyTo(body, ContextLength);

        return new HalyardRegistrationExchange
        {
            RequestBody = body,
            Context = context,
            Material = material,
            Seed = seed.ToArray(),
        };
    }

    // ---- low-level helpers (used by tests / the console-side path) ----

    /// <summary>Recovers the material from the wrapped bytes in a PIN-route request context.</summary>
    public byte[] RecoverMaterial(ReadOnlySpan<byte> context)
        => _kdf.UnwrapMaterial(HalyardRegistrationKdf.GatherWrapped(context), context);

    /// <summary>The account route's counterpart of <see cref="RecoverMaterial"/>; the two wraps differ.</summary>
    public byte[] RecoverAccountMaterial(ReadOnlySpan<byte> context)
        => _kdf.UnwrapAccountMaterial(HalyardRegistrationKdf.GatherWrapped(context), context);

    /// <summary>Decrypts a body given the context, passcode and material explicitly.</summary>
    public byte[] DecryptWith(ReadOnlySpan<byte> context, uint passcode, ReadOnlySpan<byte> material, ReadOnlySpan<byte> body)
        => FieldCrypto(context, passcode, material).DecryptField(FieldCounter, body);

    /// <summary>The account-route counterpart of <see cref="DecryptWith"/>: decrypts a body with the
    /// transport key <c>seed XOR registrationTable[selector]</c>.</summary>
    public byte[] DecryptAccountField(ReadOnlySpan<byte> context, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> material, ReadOnlySpan<byte> body)
        => AccountFieldCrypto(context, seed, material).DecryptField(FieldCounter, body);

    private HalyardControlFieldCrypto FieldCrypto(ReadOnlySpan<byte> context, uint pin, ReadOnlySpan<byte> material)
        => new(_kdf.DeriveKey(context, pin), material, _contextKey);

    // Account route: key' = seed XOR registrationTable[selector]. DeriveKey(context, 0) is the raw table
    // entry, since folding a zero passcode is a no-op.
    private HalyardControlFieldCrypto AccountFieldCrypto(ReadOnlySpan<byte> context, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> material)
    {
        byte[] key = _kdf.DeriveKey(context, 0);
        for (int i = 0; i < key.Length; i++) key[i] ^= seed[i];
        return new HalyardControlFieldCrypto(key, material, _contextKey);
    }

    // The account key path when the exchange carries a seed, the PIN path otherwise.
    private HalyardControlFieldCrypto AccountFieldCrypto(HalyardRegistrationExchange exchange)
        => exchange.Seed.Length == 16
            ? AccountFieldCrypto(exchange.Context, exchange.Seed, exchange.Material)
            : FieldCrypto(exchange.Context, HalyardRegistrationKdf.ParsePasscode(exchange.Passcode), exchange.Material);
}
