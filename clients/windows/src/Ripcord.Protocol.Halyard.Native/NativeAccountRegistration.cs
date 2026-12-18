using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// Account ("no code") pairing's association on the Rust engine (seam 4): a rendezvous client that only ever
/// registers, as the Mac's <c>DatagramAccountTransport</c> is.
///
/// <para>
/// Its control leg is bound when it opens, so <see cref="LocalPort"/> is known before the OFFER that advertises
/// it: the console ties the peer that offered to the peer that opens the association by that port. The cloud
/// half (the signaling, the seed's delivery and recovery) stays in .NET, in <c>HalyardAccountPairing</c>; this
/// replaces only what it reaches the console with, through the registration factory it already takes.
/// </para>
///
/// <para>
/// Every engine call blocks, and runs on a thread of its own. The orchestrator makes them one after another,
/// never two at once; disposal while one is running frees the client when it returns.
/// </para>
/// </summary>
public sealed class NativeAccountRegistration : IAsyncDisposable
{
    private readonly HalyardConsolePlatform _platform;
    private readonly Action<string>? _trace;
    private nint _client;
    private GCHandle _self;

    // The owner's reference plus one per running call: the client is freed when the last lets go.
    private int _references = 1;
    private int _disposed;

    private NativeAccountRegistration(HalyardConsolePlatform platform, Action<string>? trace)
    {
        _platform = platform;
        _trace = trace;
    }

    /// <summary>The control leg's bound port: our LOCAL candidate's, which the OFFER must advertise.</summary>
    public int LocalPort { get; private set; }

    /// <summary>
    /// What STUN said the NAT presents for the control leg, when it was given servers and one answered: the
    /// candidate a console on another network can reach us at (docs/console-flow.md, step 4).
    /// </summary>
    public (string Address, int Port)? Reflexive { get; private set; }

    /// <summary>
    /// Whether the NAT maps the leg the same way for every destination, so a console elsewhere can use
    /// <see cref="Reflexive"/>; false when it maps per destination; null when it couldn't be told.
    /// </summary>
    public bool? EndpointIndependent { get; private set; }

    /// <summary>Binds the control leg. Throws <see cref="InvalidOperationException"/> when it cannot.</summary>
    public static NativeAccountRegistration Open(HalyardConsolePlatform platform, Action<string>? trace = null)
        => Open(platform, [], trace);

    /// <summary>
    /// Binds the control leg and, when <paramref name="stunServers"/> holds any, asks them what the NAT presents
    /// for it, as an internet connect's legs do. Empty asks nobody, which is right for a console on this
    /// network. Throws <see cref="InvalidOperationException"/> when the leg cannot be bound.
    /// </summary>
    public static NativeAccountRegistration Open(
        HalyardConsolePlatform platform, IReadOnlyList<IPEndPoint> stunServers, Action<string>? trace = null)
        => Open(platform, trace, bind: null, stageTimeoutMs: 0, stunServers);

    /// <summary>
    /// <paramref name="bind"/> null binds every interface, and a test binds loopback; a zero stage timeout takes
    /// the engine's default (30 s).
    /// </summary>
    internal static unsafe NativeAccountRegistration Open(
        HalyardConsolePlatform platform, Action<string>? trace, IPAddress? bind, uint stageTimeoutMs,
        IReadOnlyList<IPEndPoint>? stunServers = null)
    {
        var registration = new NativeAccountRegistration(platform, trace);
        registration._self = GCHandle.Alloc(registration);

        var config = new RipcordClientConfig
        {
            route = RendezvousRoute,
            is_ps5 = platform != HalyardConsolePlatform.Ps4,
            dgram_stage_timeout_ms = stageTimeoutMs,
        };
        if (bind is not null)
        {
            byte[] address = bind.GetAddressBytes();
            for (int i = 0; i < 4; i++)
            {
                config.bind_address[i] = address[i];
            }
        }

        var callbacks = new RipcordClientCallbacks
        {
            user = (void*)GCHandle.ToIntPtr(registration._self),
            log = &OnLog,
            video_frame = &NoVideo,
            poll_media = &NoMedia,
        };
        RipcordEcdhBackend ecdh = PlatformEcdh.Table;
        RipcordRandom random = EngineRandom.Table;

        // Copied by ripcord_client_new, so the pinned array need only outlive the call. IPv4 only, at most
        // sixteen, as the session's.
        RipcordEndpoint[] stun = [.. (stunServers ?? [])
            .Where(e => e.AddressFamily == AddressFamily.InterNetwork)
            .Take(16)
            .Select(ToEngine)];
        RipcordClient* client;
        fixed (RipcordEndpoint* servers = stun)
        {
            config.stun_servers = servers;
            config.stun_server_count = (nuint)stun.Length;
            client = NativeMethods.ripcord_client_new(&config, &callbacks, &ecdh, &random);
        }

        if (client is null)
        {
            registration._self.Free();
            throw new InvalidOperationException("The engine refused to create the account registration client.");
        }

        registration._client = (nint)client;
        RipcordLeg leg = default;
        if (NativeMethods.ripcord_client_rendezvous_prepare(client, &leg) != RipcordStatus.Ok)
        {
            registration.Free();
            throw new InvalidOperationException("The account route's control leg could not be bound.");
        }

        registration.LocalPort = leg.local_port;
        registration.Reflexive = leg.has_reflexive
            ? (new IPAddress(new ReadOnlySpan<byte>(leg.reflexive.address, 4)).ToString(), leg.reflexive.port)
            : null;
        registration.EndpointIndependent = leg.endpoint_independent switch { 1 => true, 0 => false, _ => null };
        return registration;
    }

    private static unsafe RipcordEndpoint ToEngine(IPEndPoint endpoint)
    {
        var e = new RipcordEndpoint { port = (ushort)endpoint.Port };
        byte[] address = endpoint.Address.GetAddressBytes();
        for (int i = 0; i < 4; i++)
        {
            e.address[i] = address[i];
        }

        return e;
    }

    /// <summary>
    /// The registration for the console its OFFER described: what <c>HalyardAccountPairing</c>'s factory
    /// returns. <see cref="IHalyardRegistration.PrepareAsync"/> puts our Init on the wire.
    /// </summary>
    public IHalyardRegistration For(IPEndPoint console, ReadOnlyMemory<byte> localHashedId, ReadOnlyMemory<byte> consoleHashedId)
    {
        ArgumentNullException.ThrowIfNull(console);
        if (console.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("The engine reaches consoles over IPv4 only.", nameof(console));
        }

        if (localHashedId.Length != HashedIdLength || consoleHashedId.Length != HashedIdLength)
        {
            throw new ArgumentException("Both signaling ids must be 20 bytes.");
        }

        return new Registration(this, console, localHashedId.ToArray(), consoleHashedId.ToArray());
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Release();
        }

        return ValueTask.CompletedTask;
    }

    private sealed class Registration(
        NativeAccountRegistration owner, IPEndPoint console, byte[] localHashedId, byte[] consoleHashedId) : IHalyardRegistration
    {
        public unsafe Task PrepareAsync(CancellationToken cancellationToken)
            => owner.RunAsync(client => owner.Begin(client, console, localHashedId, consoleHashedId), cancellationToken);

        public unsafe Task<HalyardRegistrationResult> RegisterAsync(HalyardRegistrationRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.AccountSeed.Length != SeedLength)
            {
                return Task.FromResult(new HalyardRegistrationResult(false,
                    "The console's registration seed did not arrive, so there is nothing to register with.", null));
            }

            if (!NativeConsoleRegistrar.NormaliseAccountId(request.AccountId, out string account, out string? refusal))
            {
                return Task.FromResult(new HalyardRegistrationResult(false, refusal, null));
            }

            string clientAddress = NativeConsoleRegistrar.LocalAddressToward(console.Address, console.Port);
            byte[] seed = request.AccountSeed.ToArray();
            return owner.RunAsync(client => owner.Register(client, seed, account, clientAddress), cancellationToken);
        }
    }

    private unsafe void Begin(RipcordClient* client, IPEndPoint console, byte[] localHashedId, byte[] consoleHashedId)
    {
        RipcordPeer peer = Peer(console, consoleHashedId);
        RipcordStatus status;
        fixed (byte* local = localHashedId)
        {
            status = NativeMethods.ripcord_client_rendezvous_begin(client, local, &peer);
        }

        if (status != RipcordStatus.Ok)
        {
            throw new InvalidOperationException($"The account route's association could not be opened to {console}: {status}.");
        }
    }

    private unsafe HalyardRegistrationResult Register(RipcordClient* client, byte[] seed, string account, string clientAddress)
    {
        byte[] accountText = NativeConsoleRegistrar.NulTerminated(account);
        byte[] clientText = NativeConsoleRegistrar.NulTerminated(clientAddress);
        RipcordRegistResult result = default;
        try
        {
            RipcordStatus status;
            fixed (byte* s = seed, a = accountText, c = clientText)
            {
                status = NativeMethods.ripcord_client_rendezvous_register(
                    client, _platform != HalyardConsolePlatform.Ps4, s, a, c, &result);
            }

            if (status != RipcordStatus.Ok)
            {
                return new HalyardRegistrationResult(false, $"The engine refused the registration call: {status}.", null);
            }

            return result.status == NativeConsoleRegistrar.RegistStatus.Ok
                ? new HalyardRegistrationResult(true, null, NativeConsoleRegistrar.Record(ref result.record))
                : new HalyardRegistrationResult(false, NativeConsoleRegistrar.Describe(ref result), null);
        }
        finally
        {
            // The registration key and companion are long-term secrets: nothing keeps a copy but the record.
            result = default;
            Array.Clear(seed);
        }
    }

    /// <summary>The console for one leg, as the engine takes it.</summary>
    internal static unsafe RipcordPeer Peer(IPEndPoint console, ReadOnlySpan<byte> consoleHashedId)
    {
        var peer = new RipcordPeer { endpoint = new RipcordEndpoint { port = (ushort)console.Port } };
        byte[] address = console.Address.GetAddressBytes();
        for (int i = 0; i < 4; i++)
        {
            peer.endpoint.address[i] = address[i];
        }

        for (int i = 0; i < HashedIdLength; i++)
        {
            peer.console_hashed_id[i] = consoleHashedId[i];
        }

        return peer;
    }

    // ---- the client's lifetime ----

    private unsafe delegate T ClientCall<T>(RipcordClient* client);

    private unsafe delegate void ClientAction(RipcordClient* client);

    private unsafe Task RunAsync(ClientAction work, CancellationToken cancellationToken)
        => RunAsync<bool>(client =>
        {
            work(client);
            return true;
        }, cancellationToken);

    /// <summary>
    /// One engine call on a thread of its own. Cancellation stops the wait, not the call: the engine bounds each
    /// one by its stage deadline, and the client outlives it until it returns.
    /// </summary>
    private unsafe Task<T> RunAsync<T>(ClientCall<T> work, CancellationToken cancellationToken)
    {
        if (!TryAcquire())
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(NativeAccountRegistration)));
        }

        Task<T> call = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    return work((RipcordClient*)_client);
                }
                finally
                {
                    Release();
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        return call.WaitAsync(cancellationToken);
    }

    private bool TryAcquire()
    {
        while (true)
        {
            int references = Volatile.Read(ref _references);
            if (references == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _references, references + 1, references) == references)
            {
                return true;
            }
        }
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            Free();
        }
    }

    private unsafe void Free()
    {
        nint client = Interlocked.Exchange(ref _client, 0);
        if (client != 0)
        {
            NativeMethods.ripcord_client_free((RipcordClient*)client);
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    // ---- callbacks ----

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void OnLog(void* user, uint level, byte* line)
    {
        // RIPCORD_LOG_DEBUG is 0; info and up go to the trace.
        if (level > 0 && GCHandle.FromIntPtr((nint)user).Target is NativeAccountRegistration { _trace: { } trace })
        {
            trace("engine: " + Marshal.PtrToStringUTF8((nint)line));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void NoVideo(void* user, byte* data, nuint length, bool keyframe, uint ageUs)
    {
    }

    /// <summary>A registration never streams, so the engine is never told where an A/V leg is.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int NoMedia(void* user, RipcordLeg* leg, RipcordPeer* peer) => -1;

    internal const uint RendezvousRoute = 3;
    private const int HashedIdLength = 20;
    private const int SeedLength = 16;
}
