using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Ripcord.Engine.Native;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// The engine reads no entropy of its own (engine/README.md, "The client ABI"): every draw comes from the host,
/// through a <see cref="RipcordRandom"/>. This one is the operating system's CSPRNG
/// (<see cref="RandomNumberGenerator"/>). A draw that fails returns false, and the engine refuses to go on
/// rather than send anything keyed from it; an exception must never cross into the engine.
/// </summary>
internal static unsafe class EngineRandom
{
    /// <summary>The table to hand the engine. It holds no state, so one serves every call on every thread.</summary>
    public static RipcordRandom Table => new() { user = null, fill = &Fill };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static bool Fill(void* user, byte* output, nuint length)
    {
        try
        {
            if (length > int.MaxValue)
            {
                return false;
            }

            RandomNumberGenerator.Fill(new Span<byte>(output, (int)length));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
