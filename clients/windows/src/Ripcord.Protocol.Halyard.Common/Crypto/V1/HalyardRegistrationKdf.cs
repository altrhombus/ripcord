using System.Buffers.Binary;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The v1 registration (PIN-pairing) transport-key derivation.
///
/// <para>
/// The client puts a fresh random context into the request body; a single 16-byte transport key <c>K</c>
/// protects both the request field (Client-Type / Np-AccountId) and the response (the pairing record):
/// </para>
/// <code>
/// K = registrationTable[ context[selectorOffset] &amp; 0x1f ]   // one of 32 static 16-byte table entries
/// K[12..16] ^= big-endian-uint32(passcode)                     // the PIN folds into the last 4 bytes
/// </code>
/// <para>
/// The console recomputes <c>K</c> from the transmitted context and the passcode it displayed, so the PIN
/// fold is the authentication. Validated end-to-end against captures. The table contents and the selector
/// offset are interop constants supplied via <see cref="HalyardRegistrationSecrets"/>; an instance serves
/// the PS5 or the PS4 variant.
/// </para>
/// </summary>
public sealed class HalyardRegistrationKdf
{
    /// <summary>The 16-byte transport-key length.</summary>
    public const int KeyLength = 16;

    private readonly HalyardRegistrationSecrets _secrets;
    private readonly bool _isPs4;

    /// <summary>
    /// <paramref name="versionSelector"/> picks the console-family variant (0 = PS4, anything else = PS5).
    /// The variants differ only in their key/wrap tables and the wrap bias. The PS4 variant requires
    /// <see cref="HalyardRegistrationSecrets.HasPs4Tables"/> on <paramref name="secrets"/> and throws
    /// without it.
    /// </summary>
    public HalyardRegistrationKdf(HalyardRegistrationSecrets secrets, int versionSelector = 1)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _isPs4 = versionSelector == 0;
        if (_isPs4 && !_secrets.HasPs4Tables)
            throw new InvalidOperationException("PS4 registration tables are not loaded (this build/fixture omits them).");
    }

    /// <summary>
    /// Derives the 16-byte registration transport key from the request <paramref name="context"/> (the
    /// request body's leading random bytes) and the 8-digit <paramref name="passcode"/>.
    /// </summary>
    public byte[] DeriveKey(ReadOnlySpan<byte> context, uint passcode)
    {
        int offset = _secrets.SelectorOffset;
        if (context.Length <= offset)
            throw new ArgumentException($"Context must be at least {offset + 1} bytes.", nameof(context));

        int index = context[offset] & 0x1f;
        byte[] key = (_isPs4 ? _secrets.Ps4TableEntry(index) : _secrets.TableEntry(index)).ToArray();

        Span<byte> fold = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(fold, passcode);
        for (int i = 0; i < fold.Length; i++)
            key[KeyLength - fold.Length + i] ^= fold[i];

        return key;
    }

    /// <summary>Parses an 8-digit passcode string to the <see cref="uint"/> folded into the key.</summary>
    public static uint ParsePasscode(string passcode)
    {
        ArgumentException.ThrowIfNullOrEmpty(passcode);
        if (!uint.TryParse(passcode, out uint value))
            throw new ArgumentException("Passcode must be a decimal number.", nameof(passcode));
        return value;
    }

    // ---- material transport (the wrapped material) ----
    //
    // The 16-byte per-pairing material is client-random and travels in the request context in wrapped form:
    // a per-byte transform through a second table selected by context[0]>>3, scattered to two fixed
    // offsets. The console unwraps it to derive the field IV. Validated end-to-end against a capture.

    /// <summary>Context byte whose top 5 bits select the wrap-table entry (<c>context[0] &gt;&gt; 3</c>).</summary>
    public const int MaterialSelectorOffset = 0;

    /// <summary>Context offset holding wrapped-material bytes [0..8).</summary>
    public const int WrappedOffsetLow = 0x191;

    /// <summary>Context offset holding wrapped-material bytes [8..16).</summary>
    public const int WrappedOffsetHigh = 0xc7;

    // The per-byte additive bias in the wrap transform, by family. Both variants compute
    // w[i] = ((material[i] ^ table[i]) + bias + i) & 0xff; PS5 subtracts 0x2d (bias = -0x2d), PS4 adds 0x29.
    private const int Ps5WrapBiasAdd = -0x2d;
    private const int Ps4WrapBiasAdd = 0x29;
    private int WrapBiasAdd => _isPs4 ? Ps4WrapBiasAdd : Ps5WrapBiasAdd;
    private ReadOnlySpan<byte> WrapEntry(int index)
        => _isPs4 ? _secrets.Ps4WrapTableEntry(index) : _secrets.WrapTableEntry(index);

    /// <summary>The account route's additive constant. See <see cref="WrapAccountMaterial"/>.</summary>
    private const int AccountWrapBias = 0x2b;

    /// <summary>
    /// Wraps the material for the account ("web"/no-PIN) route:
    /// <c>w[i] = (((material[i] - i) + 0x2b) &amp; 0xff) ^ table[i]</c>.
    ///
    /// <para>
    /// Same table as the PIN route, different transform: the PIN route XORs first and then does the
    /// arithmetic; this one does the arithmetic first and XORs last, with <c>0x2b</c> where the PIN route has
    /// <c>0x2d</c>. Using the PIN transform here corrupts the field IV and the console answers
    /// <c>403 / 80108b09</c>. Confirmed against captured sessions.
    /// </para>
    /// </summary>
    public byte[] WrapAccountMaterial(ReadOnlySpan<byte> material, ReadOnlySpan<byte> context)
    {
        if (material.Length != KeyLength)
        {
            throw new ArgumentException("Material must be 16 bytes.", nameof(material));
        }

        ReadOnlySpan<byte> table = WrapEntry(context[MaterialSelectorOffset] >> 3);
        var wrapped = new byte[KeyLength];
        for (int i = 0; i < KeyLength; i++)
        {
            wrapped[i] = (byte)((byte)(material[i] - i + AccountWrapBias) ^ table[i]);
        }

        return wrapped;
    }

    /// <summary>The inverse of <see cref="WrapAccountMaterial"/>.</summary>
    public byte[] UnwrapAccountMaterial(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        if (wrapped.Length != KeyLength)
        {
            throw new ArgumentException("Wrapped material must be 16 bytes.", nameof(wrapped));
        }

        ReadOnlySpan<byte> table = WrapEntry(context[MaterialSelectorOffset] >> 3);
        var material = new byte[KeyLength];
        for (int i = 0; i < KeyLength; i++)
        {
            material[i] = (byte)((wrapped[i] ^ table[i]) - AccountWrapBias + i);
        }

        return material;
    }

    /// <summary>
    /// Wraps the 16-byte <paramref name="material"/> for the PIN route, using the table entry selected by
    /// <paramref name="context"/>: <c>w[i] = ((material[i] ^ table[i]) + bias + i) &amp; 0xff</c> (PS5 bias
    /// -0x2d, PS4 bias +0x29).
    /// </summary>
    public byte[] WrapMaterial(ReadOnlySpan<byte> material, ReadOnlySpan<byte> context)
    {
        if (material.Length != KeyLength)
            throw new ArgumentException("Material must be 16 bytes.", nameof(material));
        ReadOnlySpan<byte> table = WrapEntry(context[MaterialSelectorOffset] >> 3);
        int bias = WrapBiasAdd;
        var wrapped = new byte[KeyLength];
        for (int i = 0; i < KeyLength; i++)
            wrapped[i] = (byte)((material[i] ^ table[i]) + bias + i);
        return wrapped;
    }

    /// <summary>The inverse of <see cref="WrapMaterial"/>.</summary>
    public byte[] UnwrapMaterial(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        if (wrapped.Length != KeyLength)
            throw new ArgumentException("Wrapped material must be 16 bytes.", nameof(wrapped));
        ReadOnlySpan<byte> table = WrapEntry(context[MaterialSelectorOffset] >> 3);
        int bias = WrapBiasAdd;
        var material = new byte[KeyLength];
        for (int i = 0; i < KeyLength; i++)
            material[i] = (byte)(((wrapped[i] - i - bias) & 0xff) ^ table[i]);
        return material;
    }

    /// <summary>Scatters 16 bytes of wrapped material into the request context at the two fixed offsets.</summary>
    public static void ScatterWrapped(ReadOnlySpan<byte> wrapped, Span<byte> context)
    {
        wrapped[..8].CopyTo(context[WrappedOffsetLow..]);
        wrapped[8..].CopyTo(context[WrappedOffsetHigh..]);
    }

    /// <summary>Gathers the 16 wrapped-material bytes back out of the request context.</summary>
    public static byte[] GatherWrapped(ReadOnlySpan<byte> context)
    {
        var wrapped = new byte[KeyLength];
        context.Slice(WrappedOffsetLow, 8).CopyTo(wrapped);
        context.Slice(WrappedOffsetHigh, 8).CopyTo(wrapped.AsSpan(8));
        return wrapped;
    }
}
