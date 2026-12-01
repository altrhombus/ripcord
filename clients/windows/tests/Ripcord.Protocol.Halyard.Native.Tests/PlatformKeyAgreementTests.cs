using Ripcord.Engine.Native;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// The platform's key agreement (CNG on Windows) through the engine, against <c>session-crypto.kat</c> and against
/// RustCrypto on the same lines: docs/engine-plan.md's condition for using a backend on its platform. The same
/// check the engine harness runs, on the one copy of the backend both now share. Skips when the vectors have
/// not been generated (<c>cargo run -p ripcord-protocol-lab -- vectors</c>); they are never committed.
/// </summary>
public class PlatformKeyAgreementTests
{
    [SkippableFact]
    public unsafe void ThePlatformBackendPassesTheVectorsAsRustCryptoDoes()
    {
        string? path = VectorFile("session-crypto.kat");
        Skip.If(path is null, "no vectors: run `cargo run --manifest-path engine/Cargo.toml -p ripcord-protocol-lab -- vectors`");

        byte[] text = File.ReadAllBytes(path!);
        RipcordKatResult platform, rust;
        RipcordStatus platformStatus, rustStatus;
        RipcordEcdhBackend table = PlatformEcdh.Table;
        fixed (byte* t = text)
        {
            platformStatus = NativeMethods.ripcord_kat_run(t, (nuint)text.Length, &table, &platform);
            rustStatus = NativeMethods.ripcord_kat_run(t, (nuint)text.Length, null, &rust);
        }

        Assert.Equal(RipcordStatus.Ok, rustStatus);
        Assert.Equal(RipcordStatus.Ok, platformStatus);
        Assert.Equal(0ul, platform.failed);
        Assert.True(platform.passed > 0);
        Assert.Equal(rust.passed, platform.passed);
    }

    /// <summary>The vector file in this checkout (the first directory up that holds ports/libripcord), if generated.</summary>
    private static string? VectorFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string vectors = Path.Combine(dir.FullName, "ports", "libripcord", "tests", "vectors");
            if (Directory.Exists(Path.Combine(dir.FullName, "ports", "libripcord")))
            {
                string candidate = Path.Combine(vectors, name);
                return File.Exists(candidate) ? candidate : null;
            }
        }

        return null;
    }
}
