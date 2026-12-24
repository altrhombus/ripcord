using Ripcord.Core.Net.Crypto;

namespace Ripcord.Protocol.Halyard.Common.Crypto.V1;

/// <summary>
/// The v1 field cipher (AES-128-CFB), with per-message IVs derived from the material and a counter (see
/// <see cref="HalyardFieldIv"/>). The dotnet client uses it for one thing: the account route's seed delivery
/// (<see cref="HalyardAccountSeedDelivery"/>). The session's own fields are the engine's.
/// </summary>
public sealed class HalyardControlFieldCrypto
{
    private readonly byte[] _key;       // out1
    private readonly byte[] _material;  // out2
    private readonly byte[] _contextKey;

    public HalyardControlFieldCrypto(ReadOnlySpan<byte> key, ReadOnlySpan<byte> material, ReadOnlySpan<byte> contextKey)
    {
        if (key.Length != 16) throw new ArgumentException("Key must be 16 bytes.", nameof(key));
        if (material.Length != 16) throw new ArgumentException("Material must be 16 bytes.", nameof(material));
        if (contextKey.Length != 16) throw new ArgumentException("Context key must be 16 bytes.", nameof(contextKey));

        _key = key.ToArray();
        _material = material.ToArray();
        _contextKey = contextKey.ToArray();
    }

    /// <summary>Encrypt a control field (AES-128-CFB128) and return the raw ciphertext.</summary>
    public byte[] EncryptField(ulong counter, ReadOnlySpan<byte> plaintext)
    {
        var iv = HalyardFieldIv.Derive(_contextKey, _material, counter);
        return AesKeystreamModes.Cfb128(_key, iv, plaintext, encrypt: true);
    }

    /// <summary>Decrypt a control field (AES-128-CFB128) from raw ciphertext.</summary>
    public byte[] DecryptField(ulong counter, ReadOnlySpan<byte> ciphertext)
    {
        var iv = HalyardFieldIv.Derive(_contextKey, _material, counter);
        return AesKeystreamModes.Cfb128(_key, iv, ciphertext, encrypt: false);
    }
}
