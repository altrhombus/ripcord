using System.Text;
using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Discovery;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// The account route's seed recovery on the Rust engine (<c>ripcord_account_seed_recover</c>): the
/// <see cref="HalyardAccountSeedRecovery"/> the composition side hands the rendezvous.
/// </summary>
public static unsafe class NativeAccountSeed
{
    private const int KeyLength = 16;

    /// <summary>
    /// The seed from the console's <c>customData1</c> text, or <see langword="null"/> when the engine rejects
    /// it: malformed text, or an engine without this family's constants.
    /// </summary>
    public static byte[]? Recover(HalyardConsolePlatform platform, byte[] data1, byte[] data2, string customData1)
    {
        ArgumentNullException.ThrowIfNull(data1);
        ArgumentNullException.ThrowIfNull(data2);
        ArgumentNullException.ThrowIfNull(customData1);
        if (data1.Length != KeyLength) throw new ArgumentException("data1 must be 16 bytes.", nameof(data1));
        if (data2.Length != KeyLength) throw new ArgumentException("data2 must be 16 bytes.", nameof(data2));

        byte[] text = Encoding.UTF8.GetBytes(customData1);
        byte[] seed = new byte[KeyLength];
        RipcordStatus status;
        fixed (byte* d1 = data1, d2 = data2, t = text, s = seed)
        {
            status = NativeMethods.ripcord_account_seed_recover(
                platform == HalyardConsolePlatform.Ps5, d1, d2, t, (nuint)text.Length, s);
        }

        return status == RipcordStatus.Ok ? seed : null;
    }
}
