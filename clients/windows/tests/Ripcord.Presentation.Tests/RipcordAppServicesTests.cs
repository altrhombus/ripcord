using Ripcord.Core.Sessions;
using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Core.Platform;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Sessions;
using Ripcord.Presentation.Settings;
using Ripcord.Presentation.Threading;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// The composition root's own contract: the late-bound shell (read too early, or attached twice) and the
/// factories.
/// </summary>
public class RipcordAppServicesTests
{
    /// <summary>A session source that is present and never used. The graph requires one.</summary>
    private sealed class StubSessionSource : IStreamingSessionSource
    {
        public StreamingAvailability Availability => new(true, "stub");

        public Task<StreamingRouteChoice> ChooseRouteAsync(PairedConsole console, CancellationToken ct)
            => Task.FromResult(new StreamingRouteChoice(StreamingRoute.Local, "stub"));

        public Task<IStreamingSession> OpenAsync(
            PairedConsole console,
            StreamingRoute route,
            Func<bool, CancellationToken, Task<string?>>? loginPin,
            IProgress<string>? progress,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("These tests do not open sessions.");
    }

    private static RipcordAppServices Build(
        IPairedConsoleStore? consoles = null,
        IConsoleScanner? scanner = null,
        IConsoleReachabilityProbe? probe = null)
    {
        // A scratch directory: SettingsStore reads its file in its constructor, and must not load the developer's.
        var paths = new ScratchPaths();

        return new RipcordAppServices
        {
            Dispatcher = new ImmediateUiDispatcher(),
            Paths = paths,
            Settings = new SettingsStore(paths),
            Consoles = consoles ?? new InMemoryPairedConsoleStore(),
            Scanner = scanner ?? new StubScanner(),
            Registrar = new StubRegistrar(),
            ReachabilityProbe = probe ?? new StubProbe(),
            VideoCapabilities = new StubCapabilities(),
            WakeCoordinator = new StubWakeCoordinator(),
            Sessions = new StubSessionSource(),
            Account = new UnavailableAccountSession(),
            AccountPairing = new UnavailableAccountPairing(),
        };
    }

    [Fact]
    public void Shell_BeforeAnythingIsAttached_Throws()
    {
        // A missing shell throws, so a wiring fault is a startup failure and not a button that does nothing.
        RipcordAppServices services = Build();

        Assert.Throws<InvalidOperationException>(() => services.Shell);
    }

    [Fact]
    public void AttachShell_ThenShell_ReturnsIt()
    {
        RipcordAppServices services = Build();
        var shell = new StubShell();

        services.AttachShell(shell);

        Assert.Same(shell, services.Shell);
    }

    [Fact]
    public void AttachShell_WithTheSameShellTwice_IsHarmless()
    {
        // Idempotent: re-attaching the same object changes nothing.
        RipcordAppServices services = Build();
        var shell = new StubShell();

        services.AttachShell(shell);
        services.AttachShell(shell);

        Assert.Same(shell, services.Shell);
    }

    [Fact]
    public void AttachShell_WithADifferentShell_Throws()
    {
        // A second window is a second graph, and rebinding would cross the two.
        RipcordAppServices services = Build();
        services.AttachShell(new StubShell());

        Assert.Throws<InvalidOperationException>(() => services.AttachShell(new StubShell()));
    }

    [Fact]
    public async Task TheReachabilityMonitor_SavesAHostIdItLearns()
    {
        var store = new InMemoryPairedConsoleStore();
        var awayPaired = new PairedConsole("duid-lr", "PS5", "10.0.0.5", "Ps5", "blob")
        {
            ReportedName = "PS5-8A2F",
            CloudDeviceId = "duid-lr",
        };
        store.Upsert(awayPaired);
        RipcordAppServices services = Build(
            store,
            new OneConsoleScanner(new DiscoveredConsole(
                "host-abc", "PS5-8A2F", Ripcord.Core.ConsolePlatform.Halyard, System.Net.IPAddress.Parse("10.0.0.5"), true,
                DiscoveryTransport.LanBroadcast)),
            new AwakeProbe());

        await services.CreateReachabilityMonitor().RefreshAsync(
            [services.CreateConsoleCard(awayPaired)], restRequestedHost: null, CancellationToken.None);

        PairedConsole saved = Assert.Single(store.Load());
        Assert.Equal("host-abc", saved.HostId);
        Assert.Equal("10.0.0.5", saved.Host);
        Assert.Equal("duid-lr", saved.CloudDeviceId);
    }

    private sealed class OneConsoleScanner(DiscoveredConsole console) : IConsoleScanner
    {
        public IObservable<DiscoveredConsole> Scan(TimeSpan window, CancellationToken cancellationToken)
            => new Once(console);

        private sealed class Once(DiscoveredConsole console) : IObservable<DiscoveredConsole>
        {
            public IDisposable Subscribe(IObserver<DiscoveredConsole> observer)
            {
                observer.OnNext(console);
                observer.OnCompleted();
                return new Nothing();
            }
        }

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class AwakeProbe : IConsoleReachabilityProbe
    {
        public Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken)
            => Task.FromResult<bool?>(true);
    }

    [Fact]
    public void CreateAddConsoleFlow_ReturnsAFreshFlowEachTime()
    {
        // Per-surface, not shared: two add-console pages must not share one state machine.
        RipcordAppServices services = Build();

        AddConsoleFlow first = services.CreateAddConsoleFlow();
        AddConsoleFlow second = services.CreateAddConsoleFlow();

        Assert.NotSame(first, second);
    }

    [Fact]
    public void CreateConsoleCard_WiresTheGraphsDispatcher()
    {
        // With the immediate dispatcher, a mutation is visible on the next line.
        RipcordAppServices services = Build();
        var console = new PairedConsole("id", "PS5", "10.0.0.5", "PS5", "blob");

        ConsoleCardViewModel card = services.CreateConsoleCard(console);
        card.IsHighlighted = true;

        Assert.True(card.State.IsHighlighted);
    }

    // ---- stubs ---------------------------------------------------------------------------------

    /// <summary>A throwaway directory, created on first use so nothing is written unless something asks.</summary>
    private sealed class ScratchPaths : IPlatformPaths
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), "ripcord-tests", Guid.NewGuid().ToString("n"));

        public string ConfigDirectory => Ensure();

        public string DataDirectory => Ensure();

        public string StateDirectory => Ensure();

        private string Ensure()
        {
            Directory.CreateDirectory(_root);
            return _root;
        }
    }

    private sealed class StubShell : IShellNavigator
    {
        public bool IsStreaming => false;

        public bool IsFullScreen => false;

        public void ShowStream(PairedConsole console)
        {
        }

        public void CloseStream(string? closedConsoleHost = null, bool restRequested = false)
        {
        }

        public void SetFullScreen(bool fullScreen)
        {
        }

        public void ShowSettings(SettingsDestination destination = SettingsDestination.Top)
        {
        }
    }

    private sealed class StubScanner : IConsoleScanner
    {
        public IObservable<DiscoveredConsole> Scan(TimeSpan window, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class StubRegistrar : IConsoleRegistrar
    {
        public RegistrarAvailability CheckAvailability(ConsoleFamily family)
            => throw new NotSupportedException();

        public Task<ConsoleRegistrationResult> RegisterAsync(
            ConsoleRegistration registration, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class StubProbe : IConsoleReachabilityProbe
    {
        public Task<bool?> ProbeAsync(PairedConsole console, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class StubCapabilities : IVideoCapabilitiesProbe
    {
        public Task<bool> IsHevcDecodeAvailableAsync() => throw new NotSupportedException();

        public Task<bool> IsHardwareDecodeSupportedAsync() => throw new NotSupportedException();

        public Task<bool> IsHdrDisplayAvailableAsync() => throw new NotSupportedException();

        public Task<IReadOnlyList<VideoAdapterOption>> EnumerateAdaptersAsync() => throw new NotSupportedException();
    }

    private sealed class StubWakeCoordinator : IConsoleWakeCoordinator
    {
        public Task<ConsoleWakeOutcome> EnsureAwakeAsync(
            PairedConsole console, IProgress<string>? progress, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
