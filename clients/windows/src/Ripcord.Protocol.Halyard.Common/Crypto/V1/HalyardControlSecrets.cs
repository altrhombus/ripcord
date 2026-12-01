namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The extracted, on-the-wire interoperability constants the v1 control-plane crypto needs. They are
/// values the console itself computes against, so they cannot be changed without breaking
/// interoperability, but they are data the client reads from its own binary — not authored code — and so
/// this assembly holds none of them: an instance is built by its caller and passed in. See
/// docs/protocol/README.md and docs/protocol/IMPLEMENTATION.md ("Two inputs the spec withholds").
///
/// <para>
/// Contents:
/// <list type="bullet">
///   <item><description><see cref="KdfTable1"/>/<see cref="KdfTable2"/>: the two session-KDF lookup
///   tables (32 entries of 16 bytes each) indexed by nonce bytes — see <see cref="HalyardControlKdf"/>.</description></item>
///   <item><description><see cref="ContextKeys"/>: the four per-field-IV context keys and their
///   selection rule — see <see cref="HalyardFieldContextKeys"/>.</description></item>
/// </list>
/// </para>
/// <c>HalyardControlSecretsLoader</c> (Ripcord.Protocol.Halyard) populates this type. It takes the first
/// source that exists: the file named by <c>RIPCORD_CONTROL_FIXTURE</c>, then
/// <c>control_crypto_vectors.json</c> in the platform config directory, then the same file in a dev tree's
/// captures folder, and last the constants bundled with the build
/// (<c>clients/windows/src/Ripcord.Protocol.Halyard/Data/halyard-v1-constants.json</c>, embedded as a resource and read by
/// <c>HalyardInteropConstants</c>; <c>NOTICE</c> describes them).
/// </summary>
public sealed class HalyardControlSecrets
{
    public const int KdfTableEntryCount = 32;
    public const int KdfTableEntrySize = 16;
    public const int KdfTableLength = KdfTableEntryCount * KdfTableEntrySize; // 512

    public HalyardControlSecrets(
        ReadOnlyMemory<byte> kdfTable1,
        ReadOnlyMemory<byte> kdfTable2,
        HalyardFieldContextKeys contextKeys,
        ReadOnlyMemory<byte> ps4KdfTable1 = default,
        ReadOnlyMemory<byte> ps4KdfTable2 = default)
    {
        if (kdfTable1.Length != KdfTableLength)
            throw new ArgumentException($"KDF table 1 must be {KdfTableLength} bytes.", nameof(kdfTable1));
        if (kdfTable2.Length != KdfTableLength)
            throw new ArgumentException($"KDF table 2 must be {KdfTableLength} bytes.", nameof(kdfTable2));

        // PS4 tables are optional — a build/fixture may carry only the PS5 pair. When present they must be
        // the same full 32 x 16-byte shape, and they come as a pair (either both or neither).
        if (ps4KdfTable1.Length != ps4KdfTable2.Length)
            throw new ArgumentException("PS4 KDF tables must be supplied as a pair (both or neither).");
        if (!ps4KdfTable1.IsEmpty && ps4KdfTable1.Length != KdfTableLength)
            throw new ArgumentException($"PS4 KDF table 1 must be {KdfTableLength} bytes.", nameof(ps4KdfTable1));
        if (!ps4KdfTable2.IsEmpty && ps4KdfTable2.Length != KdfTableLength)
            throw new ArgumentException($"PS4 KDF table 2 must be {KdfTableLength} bytes.", nameof(ps4KdfTable2));

        KdfTable1 = kdfTable1;
        KdfTable2 = kdfTable2;
        Ps4KdfTable1 = ps4KdfTable1;
        Ps4KdfTable2 = ps4KdfTable2;
        ContextKeys = contextKeys ?? throw new ArgumentNullException(nameof(contextKeys));
    }

    /// <summary>Table selected by <c>nonce[7] &gt;&gt; 3</c> (32 entries of 16 bytes). PS5 (mode 1) variant.</summary>
    public ReadOnlyMemory<byte> KdfTable1 { get; }

    /// <summary>Table selected by <c>nonce[0] &gt;&gt; 3</c> (32 entries of 16 bytes). PS5 (mode 1) variant.</summary>
    public ReadOnlyMemory<byte> KdfTable2 { get; }

    /// <summary>The PS4 (mode 0) counterpart of <see cref="KdfTable1"/>; empty when this build omits it.</summary>
    public ReadOnlyMemory<byte> Ps4KdfTable1 { get; }

    /// <summary>The PS4 (mode 0) counterpart of <see cref="KdfTable2"/>; empty when this build omits it.</summary>
    public ReadOnlyMemory<byte> Ps4KdfTable2 { get; }

    /// <summary>Whether the PS4 (mode 0) KDF tables are present, so a PS4 session can key its control crypto.</summary>
    public bool HasPs4Tables => !Ps4KdfTable1.IsEmpty && !Ps4KdfTable2.IsEmpty;

    public HalyardFieldContextKeys ContextKeys { get; }

    /// <summary>The 16-byte entry at <paramref name="index"/> (0..31) of the given table.</summary>
    public ReadOnlySpan<byte> KdfTable1Entry(int index) => Entry(KdfTable1.Span, index);

    public ReadOnlySpan<byte> KdfTable2Entry(int index) => Entry(KdfTable2.Span, index);

    public ReadOnlySpan<byte> Ps4KdfTable1Entry(int index) => Entry(Ps4KdfTable1.Span, index);

    public ReadOnlySpan<byte> Ps4KdfTable2Entry(int index) => Entry(Ps4KdfTable2.Span, index);

    private static ReadOnlySpan<byte> Entry(ReadOnlySpan<byte> table, int index)
    {
        if ((uint)index >= KdfTableEntryCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        return table.Slice(index * KdfTableEntrySize, KdfTableEntrySize);
    }
}

/// <summary>
/// The four 16-byte context keys used to derive per-field IVs, plus the selection rule. The key
/// <em>values</em> are extracted constants (passed in with <see cref="HalyardControlSecrets"/>); the selection rule is the
/// protocol's own logic and lives in code.
/// </summary>
public sealed class HalyardFieldContextKeys
{
    public HalyardFieldContextKeys(
        ReadOnlyMemory<byte> codecInHigh,
        ReadOnlyMemory<byte> selectorOne,
        ReadOnlyMemory<byte> selectorZero,
        ReadOnlyMemory<byte> fallbackZero)
    {
        CodecInHigh = Require(codecInHigh, nameof(codecInHigh));
        SelectorOne = Require(selectorOne, nameof(selectorOne));
        SelectorZero = Require(selectorZero, nameof(selectorZero));
        FallbackZero = Require(fallbackZero, nameof(fallbackZero));
    }

    /// <summary>Chosen when the codec/type selector is in its high band; wins over the selector below.</summary>
    public ReadOnlyMemory<byte> CodecInHigh { get; }

    /// <summary>Chosen when the version selector resolves to 1 (the variant our captures use).</summary>
    public ReadOnlyMemory<byte> SelectorOne { get; }

    /// <summary>Chosen when the version selector resolves to 0.</summary>
    public ReadOnlyMemory<byte> SelectorZero { get; }

    /// <summary>The all-zero fallback for any other selector combination.</summary>
    public ReadOnlyMemory<byte> FallbackZero { get; }

    /// <summary>
    /// Select the context key from the two negotiated selectors. <paramref name="codecSelector"/> is a
    /// codec/type enum; <paramref name="versionSelector"/> is the protocol/version discriminator that also
    /// picks the KDF variant. The high-band codec case is checked first and wins regardless of the version.
    /// </summary>
    public ReadOnlyMemory<byte> Select(int codecSelector, int versionSelector) => codecSelector switch
    {
        8 or 9 => CodecInHigh,
        _ => versionSelector switch
        {
            1 => SelectorOne,
            0 => SelectorZero,
            _ => FallbackZero,
        },
    };

    private static ReadOnlyMemory<byte> Require(ReadOnlyMemory<byte> value, string name)
        => value.Length == 16 ? value : throw new ArgumentException("Context key must be 16 bytes.", name);
}
