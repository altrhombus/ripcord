using Ripcord.Core.Consoles;
using Ripcord.Core.Platform;
using Ripcord.Core.Sessions;
using Ripcord.Presentation;
using Ripcord.Presentation.Halyard;
using Ripcord.Presentation.Halyard.Consoles;
using Ripcord.Presentation.Halyard.Pairing;
using Ripcord.Presentation.Halyard.Sessions;
using Ripcord.Presentation.Sessions;
using Ripcord.Presentation.Settings;
using Ripcord.Presentation.Threading;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// <see cref="HalyardAppServices.Create"/> builds seams 1 to 4 on the Rust engine, whatever the environment says:
/// there is no second engine to choose. Builds the real graph over a throwaway data folder; nothing in it touches
/// the network at construction.
/// </summary>
public sealed class CompositionRootTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ripcord-composition-" + Guid.NewGuid().ToString("N"));
    // The variable that once chose the managed engine. Nothing reads it now, and the tests hold that.
    private const string RetiredVariable = "RIPCORD_ENGINE";

    private readonly string? _previous = Environment.GetEnvironmentVariable(RetiredVariable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(RetiredVariable, _previous);
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private RipcordAppServices Create(string? engine)
    {
        // The only test in this assembly that reads the variable, so setting it here races with nothing.
        Environment.SetEnvironmentVariable(RetiredVariable, engine);
        return HalyardAppServices.Create(new InlineDispatcher(), new NoVideo(), paths: new Paths(_folder));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("managed")]
    public void EverySeamIsTheRustEngines_AndNothingAsksForAnother(string? retiredSetting)
    {
        RipcordAppServices services = Create(retiredSetting);
        Assert.IsType<NativeConsoleScanner>(services.Scanner);
        Assert.IsType<NativeReachabilityProbe>(services.ReachabilityProbe);
        Assert.IsType<NativeConsoleWakeCoordinator>(services.WakeCoordinator);
        Assert.IsType<NativeConsoleRegistrar>(services.Registrar);
    }

    /// <summary>Seam 3: the LAN route opens the Rust engine's session. Opening one sends nothing.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("managed")]
    public async Task TheLanRouteOpensTheRustSession(string? retiredSetting)
    {
        PairedConsole console = ScriptedLan.Paired("Ps5") with { Host = "192.0.2.10" };

        // 192.0.2.10 is on no network this PC is on, so the session comes wrapped as a last-address try.
        await using IStreamingSession session = await Create(retiredSetting).Sessions
            .OpenAsync(console, StreamingRoute.Local, null, null, CancellationToken.None);
        Assert.IsType<NativeStreamingSession>(Assert.IsType<LastAddressSession>(session).Inner);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool IsOnUiThread => true;

        public void Post(Action action) => action();
    }

    private sealed class NoVideo : IVideoCapabilitiesProbe
    {
        public Task<bool> IsHevcDecodeAvailableAsync() => Task.FromResult(false);

        public Task<bool> IsHardwareDecodeSupportedAsync() => Task.FromResult(false);

        public Task<bool> IsHdrDisplayAvailableAsync() => Task.FromResult(false);

        public Task<IReadOnlyList<VideoAdapterOption>> EnumerateAdaptersAsync()
            => Task.FromResult<IReadOnlyList<VideoAdapterOption>>([]);
    }

    private sealed class Paths : IPlatformPaths
    {
        public Paths(string root)
        {
            ConfigDirectory = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
            DataDirectory = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            StateDirectory = Directory.CreateDirectory(Path.Combine(root, "state")).FullName;
        }

        public string ConfigDirectory { get; }

        public string DataDirectory { get; }

        public string StateDirectory { get; }
    }
}
