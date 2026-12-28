using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// The account route's seed recovery through the binding, against the <c>seed</c> lines of
/// <c>account-pairing.kat</c>. Skips when the vectors have not been generated
/// (<c>cargo run -p ripcord-protocol-lab -- vectors</c>); they are never committed.
/// </summary>
public class NativeAccountSeedTests
{
    [SkippableFact]
    public void RecoversEverySeedTheVectorsCarry()
    {
        string? path = VectorFile("account-pairing.kat");
        Skip.If(path is null, "no vectors: run `cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors`");
        Skip.IfNot(NativeMethods.ripcord_interop_constants_bundled(), "The engine was built without the interop constants.");

        // seed <ps5> <data1> <data2> <seed> <ciphertext> <customData1>
        int checkedLines = 0;
        foreach (string line in File.ReadLines(path!))
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length != 7 || f[0] != "seed")
            {
                continue;
            }

            HalyardConsolePlatform platform = f[1] == "1" ? HalyardConsolePlatform.Ps5 : HalyardConsolePlatform.Ps4;
            byte[] data1 = Convert.FromHexString(f[2]);
            byte[] data2 = Convert.FromHexString(f[3]);

            byte[]? seed = NativeAccountSeed.Recover(platform, data1, data2, f[6]);
            Assert.NotNull(seed);
            Assert.Equal(f[4], Convert.ToHexString(seed!), ignoreCase: true);

            // The roles are not interchangeable: data1 is the key, data2 the material.
            Assert.NotEqual(f[4], Convert.ToHexString(NativeAccountSeed.Recover(platform, data2, data1, f[6])!), StringComparer.OrdinalIgnoreCase);
            checkedLines++;
        }

        Assert.True(checkedLines > 0, "account-pairing.kat carries no seed lines; the file's format has changed.");
    }

    [Fact]
    public void MalformedTextIsRejected()
    {
        Assert.Null(NativeAccountSeed.Recover(HalyardConsolePlatform.Ps5, new byte[16], new byte[16], "not base64!"));
        Assert.Null(NativeAccountSeed.Recover(HalyardConsolePlatform.Ps5, new byte[16], new byte[16], string.Empty));
    }

    [Fact]
    public void KeyMaterialOfTheWrongLengthIsRefusedBeforeTheEngine()
    {
        Assert.Throws<ArgumentException>(() => NativeAccountSeed.Recover(HalyardConsolePlatform.Ps5, new byte[15], new byte[16], "x"));
        Assert.Throws<ArgumentException>(() => NativeAccountSeed.Recover(HalyardConsolePlatform.Ps5, new byte[16], new byte[17], "x"));
    }

    /// <summary>The vector file in this checkout (the first directory up that holds ports/libripcord), if generated.</summary>
    private static string? VectorFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "ports", "libripcord")))
            {
                string candidate = Path.Combine(dir.FullName, "ports", "libripcord", "tests", "vectors", name);
                return File.Exists(candidate) ? candidate : null;
            }
        }

        return null;
    }
}
