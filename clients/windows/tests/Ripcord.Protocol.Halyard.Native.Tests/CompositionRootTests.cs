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
/// The switch where it is read: <see cref="HalyardAppServices.Create"/> builds seams 1 to 4 on the Rust engine under
/// <c>RIPCORD_ENGINE=rust</c> and on the managed one otherwise, and a seam the caller supplies wins either way.
/// Builds the real graph over a throwaway data folder; nothing in it touches the network at construction.
/// </summary>
public sealed class CompositionRootTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ripcord-composition-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previous = Environment.GetEnvironmentVariable(HalyardEngineSwitch.Variable);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(HalyardEngineSwitch.Variable, _previous);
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
        Environment.SetEnvironmentVariable(HalyardEngineSwitch.Variable, engine);
        return HalyardAppServices.Create(new InlineDispatcher(), new NoVideo(), paths: new Paths(_folder));
    }

    [Fact]
    public void TheRustEngineIsTheDefault_AndManagedIsChosenOnlyWhenAskedFor()
    {
        RipcordAppServices rust = Create(null);
        Assert.IsType<NativeConsoleScanner>(rust.Scanner);
        Assert.IsType<NativeReachabilityProbe>(rust.ReachabilityProbe);
        Assert.IsType<NativeConsoleWakeCoordinator>(rust.WakeCoordinator);
        Assert.IsType<NativeConsoleRegistrar>(rust.Registrar);

        RipcordAppServices managed = Create("managed");
        Assert.IsType<HalyardConsoleScanner>(managed.Scanner);
        Assert.IsType<HalyardReachabilityProbe>(managed.ReachabilityProbe);
        Assert.IsType<HalyardConsoleWakeCoordinator>(managed.WakeCoordinator);
        Assert.IsType<HalyardConsoleRegistrar>(managed.Registrar);
    }

    /// <summary>Seam 3: the LAN route opens the Rust engine's session by default, the managed one when asked. Opening one sends nothing.</summary>
    [Fact]
    public async Task TheLanRouteOpensTheRustSessionByDefault()
    {
        PairedConsole console = ScriptedLan.Paired("Ps5") with { Host = "192.0.2.10" };

        // 192.0.2.10 is on no network this PC is on, so the session comes wrapped as a last-address try.
        await using IStreamingSession rust = await Create(null).Sessions
            .OpenAsync(console, StreamingRoute.Local, null, null, CancellationToken.None);
        Assert.IsType<NativeStreamingSession>(Assert.IsType<LastAddressSession>(rust).Inner);

        await using IStreamingSession managed = await Create("managed").Sessions
            .OpenAsync(console, StreamingRoute.Local, null, null, CancellationToken.None);
        Assert.IsType<HalyardStreamingSession>(Assert.IsType<LastAddressSession>(managed).Inner);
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
