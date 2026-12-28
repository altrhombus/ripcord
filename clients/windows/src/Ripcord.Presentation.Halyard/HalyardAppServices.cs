using System.Net;
using Ripcord.Protocol.Halyard.Discovery;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Cloud.Halyard;
using Ripcord.Core.Accounts;
using Ripcord.Core.Consoles;
using Ripcord.Core.Platform;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Halyard.Accounts;
using Ripcord.Presentation.Halyard.Consoles;
using Ripcord.Presentation.Halyard.Pairing;
using Ripcord.Presentation.Halyard.Sessions;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Sessions;
using Ripcord.Presentation.Settings;
using Ripcord.Presentation.Threading;
using Ripcord.Protocol.Halyard.Native;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.Presentation.Halyard;

/// <summary>
/// Builds the application graph with the PlayStation backend plugged into it. The one place a front end names
/// Halyard: a shell calls <see cref="Create"/> once at startup and thereafter deals only in the portable seams.
/// </summary>
public static class HalyardAppServices
{
    /// <summary>
    /// Assemble the graph. Every collaborator is an optional parameter defaulting to the real thing.
    /// </summary>
    /// <param name="dispatcher">
    /// The front end's marshalling seam. No default: only the front end can supply it.
    /// </param>
    /// <param name="videoCapabilities">
    /// What the front end's graphics stack can do. On Windows the implementation must marshal off the UI thread
    /// or the process dies.
    /// </param>
    public static RipcordAppServices Create(
        IUiDispatcher dispatcher,
        IVideoCapabilitiesProbe videoCapabilities,
        IPlatformPaths? paths = null,
        ISettingsStore? settings = null,
        IPairedConsoleStore? consoles = null,
        IConsoleScanner? scanner = null,
        IConsoleRegistrar? registrar = null,
        IConsoleReachabilityProbe? reachabilityProbe = null,
        IConsoleWakeCoordinator? wakeCoordinator = null,
        IAccountSession? account = null,
        IAccountConsolePairing? accountPairing = null,
        IAccountTokenStore? accountTokens = null,
        IDeviceIdentity? deviceIdentity = null,
        IStreamingSessionSource? sessions = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(videoCapabilities);

        IPlatformPaths resolvedPaths = paths ?? new DefaultPlatformPaths();

        // One sink for the whole graph. Null unless RIPCORD_TRACE_PAIRING asks, and passed on as a plain Action.
        Action<string>? sharedTrace = HalyardPairingTrace.SinkIfEnabled(resolvedPaths);

        // One gateway serves the account tier and account pairing, built at most once and only if something
        // asks: a caller that substitutes both seams must not pay for a device-id lookup, or fail on a host
        // that cannot supply one.
        HalyardAccountGateway? gateway = null;
        bool gatewayResolved = false;
        HalyardAccountGateway? Gateway()
        {
            if (!gatewayResolved)
            {
                gatewayResolved = true;
                gateway = TryBuildGateway(resolvedPaths, accountTokens, deviceIdentity);
            }

            return gateway;
        }

        IAccountSession resolvedAccount = account
            ?? (Gateway() is { } forSession ? new HalyardAccountSession(forSession) : new UnavailableAccountSession());

        IPairedConsoleStore resolvedConsoles = consoles ?? new PairedConsoleStore(resolvedPaths);

        // The protocol engine is the Rust engine, for all four seams (docs/engine-plan.md, "Retiring the managed
        // engine"); mDNS and the cloud tier are .NET. There is no second engine to fall back to, so a library that
        // is missing or was built for another ABI stops the app here with the reason. Asked only when a seam is
        // built here: a caller that supplies them all never loads the library.
        bool buildsAnEngineSeam = sessions is null || scanner is null || registrar is null
            || reachabilityProbe is null || wakeCoordinator is null || accountPairing is null;
        if (buildsAnEngineSeam)
        {
            if (!NativeEngine.IsAvailable(out string? engineProblem))
            {
                sharedTrace?.Invoke($"engine: the Rust engine can't run ({engineProblem})");
                throw new EngineUnavailableException(engineProblem ?? "unknown");
            }

            sharedTrace?.Invoke("engine: " + NativeEngine.Describe());
        }

        return new RipcordAppServices
        {
            Account = resolvedAccount,

            // Built here so no page names the PlayStation backend, or decides for itself what "signed in" means
            // when choosing between the local and account routes.
            Sessions = sessions ?? BuildSessionSource(resolvedConsoles, Gateway, sharedTrace),

            // Absent, not broken, when there is no gateway: the code route is unaffected, and the flow renders
            // the reason.
            AccountPairing = accountPairing
                ?? (Gateway() is { } forPairing
                    // The rendezvous narrates its stages to the trace sink, which is null unless
                    // RIPCORD_TRACE_PAIRING asks.
                    ? new HalyardAccountConsolePairing(
                        forPairing,
                        // The account route's association and registration on the Rust engine.
                        (platform, stun) => NativeAccountRegistration.Open(platform, stun, sharedTrace),
                        options: new HalyardAccountPairingOptions { Log = sharedTrace })
                    : new UnavailableAccountPairing()),
            // The connect sequence reports its stages here as well as to the surface.
            DiagnosticTrace = sharedTrace,

            Dispatcher = dispatcher,
            VideoCapabilities = videoCapabilities,
            Paths = resolvedPaths,

            // Both stores are handed the same paths instance, and each is built once: one store per file.
            Settings = settings ?? new SettingsStore(resolvedPaths),
            Consoles = resolvedConsoles,

            Scanner = scanner ?? new NativeConsoleScanner(),
            // The registrar asks a PS5 to pair as v2 (NativeConsoleRegistrar.PairPs5AsV2ByDefault); the session
            // still opens v1 unless RIPCORD_V2_HANDSHAKE.
            Registrar = registrar ?? new NativeConsoleRegistrar(),
            ReachabilityProbe = reachabilityProbe ?? new NativeReachabilityProbe(),
            IsOnThisNetwork = host => IPAddress.TryParse(host, out IPAddress? address)
                                      && HalyardLocalNetwork.SharesSubnetWithLocalInterface(address),
            // The local wake only. A console that is not on this network is woken by the account route's own
            // connect command. A separate remote wake going first creates a session of its own, the console
            // joins that one, and the route's messages to it are refused as "Member not joined session."
            WakeCoordinator = wakeCoordinator ?? new NativeConsoleWakeCoordinator(),
        };
    }

    /// <summary>
    /// The session source: the local route always, the account route when this build has a gateway. The account
    /// connector is built per attempt: it holds a single-use push socket.
    /// </summary>
    private static IStreamingSessionSource BuildSessionSource(
        IPairedConsoleStore consoles, Func<HalyardAccountGateway?> gateway, Action<string>? trace)
    {
        var credentials = new PairedConsoleCredentialStore(consoles);
        // LAN sessions on the Rust engine, reading the stored pairing records.
        LocalSessionFactory local = (id, address, pin) => new NativeStreamingSession(id, address, credentials, pin, trace)
        {
            ServerTypeSeen = type => ConsoleModel.Record(consoles, id, type),
        };

        // Account-route sessions on the engine too; the cloud half stays here, in .NET.
        EngineAccountSessionFactory account = (id, address, drive, stun, pin, platform)
            => NativeStreamingSession.ForAccount(id, address, credentials, drive, stun, pin, trace, platform);

        return new HalyardStreamingSessionSource(
            local,
            progress => gateway() is { } live
                ? new HalyardAccountConsoleSession(
                    live,
                    account,
                    options: new HalyardAccountPairingOptions
                    {
                        // Rendezvous progress goes to the page when one is listening, otherwise to the trace.
                        // Not both: the page writes every progress line to the trace itself (as "connect: ...").
                        Log = progress is null ? trace : progress.Report,
                    })
                : null,
            () => gateway() is not null,
            NativeEngine.HasInteropConstants,
            ps4AccountConnect: (id, connected) => PrimaryPs4.Record(consoles, id, connected),
            ps4LimitedTo720p: id => Ps4ResolutionSession.IsLimited(consoles, id),
            ps4RefusedAbove720p: id => Ps4ResolutionSession.Remember(consoles, id));
    }

    /// <summary>
    /// The account service gateway, or null when this build or this machine cannot reach the account tier: the
    /// client configuration holds no OAuth client credential, or the host cannot supply a stable device id
    /// (<see cref="HalyardClientDeviceId"/> throws). Null leaves sign-in, account pairing and the session
    /// source's account route absent together.
    /// </summary>
    private static HalyardAccountGateway? TryBuildGateway(
        IPlatformPaths paths, IAccountTokenStore? tokens, IDeviceIdentity? deviceIdentity)
    {
        HalyardClientConfig config = HalyardClientConfigFile.Load(paths);
        if (!config.IsConfigured)
        {
            return null;
        }

        try
        {
            return new HalyardAccountGateway(

                // Not HttpClient's default hundred seconds: every call through here is a short REST request the
                // user is waiting on, and the connect path retries.
                new HttpClient { Timeout = TimeSpan.FromSeconds(20) },
                config,
                tokens ?? new AccountTokenStore(paths),
                deviceIdentity ?? new DefaultDeviceIdentity());
        }
        catch (InvalidOperationException)
        {
            // The host could not supply a stable device id: reported through the same path as "no credential".
            return null;
        }
    }
}
