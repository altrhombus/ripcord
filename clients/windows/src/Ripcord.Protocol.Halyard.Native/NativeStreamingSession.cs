using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Ripcord.Core.Discovery;
using Ripcord.Core.Net.Udp;
using Ripcord.Core.Reactive;
using Ripcord.Core.Sessions;
using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Discovery;
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// A streaming session on the Rust engine (<c>ripcord_client_*</c>). Control plane, senkusha, Takion, the stream
/// crypto and the demuxer all run in the engine; <c>SessionController</c>, bandwidth policy, media and input stay
/// in .NET.
///
/// <para>
/// Threading: one thread per session, as the ABI asks. It calls <c>connect</c>, which blocks through the whole
/// bring-up, and then <c>pump</c> until the session ends; every callback runs on it. Everything else reaches
/// that thread through atomics: the latest pad state (<see cref="NativeInputSink"/>), a commands word
/// (<see cref="Interlocked"/>), and the passcode, asked for on the thread pool and polled. Nothing takes a lock.
/// </para>
///
/// <para>
/// Two routes. The LAN route reaches the console at its address. The account route (<see cref="ForAccount"/>)
/// reaches it through the cloud rendezvous: the session thread binds the control leg, hands a
/// <see cref="NativeRendezvousLink"/> to the cloud half (signaling, in .NET), runs the association and
/// registration jobs it posts, and then connects over that association, asking the cloud half for the A/V leg
/// when the engine wants it (<c>poll_media</c>). The cloud session stays joined until the stream ends.
/// </para>
///
/// <para>
/// The v2 control plane is opt-in: with <c>RIPCORD_V2_HANDSHAKE</c> set, a LAN session to a PS5 asks the engine
/// for it (<c>control_v2</c>), and the engine runs it when the pairing selects it (a rolled token, or the
/// console's <c>RP-SupportGcm</c> at pairing). Once such a session is accepted (the stream is up), the token it
/// rolled to is saved as the pairing's <see cref="HalyardPairingRecord.RolledToken"/> for the next. It has
/// never streamed (docs/protocol/ps5-v2-control-plane.md).
/// </para>
/// </summary>
public sealed class NativeStreamingSession : IStreamingSession
{
    /// <summary>
    /// How long disposal waits for the engine to say goodbye and end before abandoning the thread. On the
    /// account route the thread then leaves the cloud session, so disposal waits <see cref="TeardownBudget"/>
    /// more (<see cref="DisposeBudget"/>).
    /// </summary>
    internal static readonly TimeSpan GoodbyeBudget = TimeSpan.FromSeconds(5);

    /// <summary>How long one <c>pump</c> call may wait on the session's sockets.</summary>
    private const uint PumpWaitMs = 10;

    private readonly string _consoleId;
    private readonly IPAddress _address;
    private readonly IConsoleCredentialStore _credentials;

    /// <summary>The length of a v2 rolled token (the engine's <c>rolled_token</c>).</summary>
    private const int RolledTokenLength = 16;

    /// <summary>Whether to ask the engine for the v2 control plane: <c>RIPCORD_V2_HANDSHAKE</c>, or a test's choice.</summary>
    private readonly bool _v2OptIn;

    /// <summary>The v2 control plane's opt-in: <c>RIPCORD_V2_HANDSHAKE</c>, any non-empty value.</summary>
    private static bool V2HandshakeOptIn =>
        Environment.GetEnvironmentVariable("RIPCORD_V2_HANDSHAKE") is { Length: > 0 };
    private readonly Func<bool, CancellationToken, Task<string?>>? _loginPin;
    private readonly Action<string>? _trace;
    private readonly LoopbackPorts? _loopback;
    private readonly AccountRoute? _account;

    private readonly Subject<EncodedVideoFrame> _video = new();
    private readonly Subject<EncodedAudioFrame> _audio = new();
    private readonly Subject<SessionStatistics> _stats = new();
    private readonly NativeInputSink _input = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The first exception a callback caught (Contain). Set on the session thread, read there as it ends.
    private Exception? _fault;

    private TaskCompletionSource<SessionHandshakeResult>? _handshake;
    private EngineBandwidthController? _bandwidth;
    private int _started;
    private int _finished;
    private int _commands;
    private volatile SessionState _state = SessionState.Connecting;
    private volatile RipcordClientStage _stage = RipcordClientStage.Idle;
    private long _msSinceActivity = -1;

    // Touched only on the session thread.
    private byte[] _frame = new byte[256 * 1024];
    private Task<string?>? _pin;
    private uint _pinRetry = uint.MaxValue;
    private ulong _lastReceived;
    private ulong _lastLost;
    private int _declaredMtu;
    private double? _declaredRttMs;
    private bool _mtuConfirmed;

    // The account route's, touched only on the session thread.
    private NativeRendezvousLink? _link;
    private Func<RendezvousLeg, CancellationToken, Task<HalyardMediaEndpoint?>>? _media;
    private Task<HalyardMediaEndpoint?>? _mediaAnswer;
    private IAsyncDisposable? _accountLifetime;
    private Task? _drive;
    private bool _isPs5;

    /// <summary>Set when no pairing is stored: this account-route session pairs the console and connects on it.</summary>
    private bool _pairsHere;

    /// <summary>The candidate the rendezvous aimed the control leg at, once it has.</summary>
    private IPEndPoint? _reached;

    /// <param name="consoleId">Keys the credential store.</param>
    /// <param name="credentials">Where the pairing record is.</param>
    /// <param name="loginPin">Asked for the console's login passcode; the bool says a previous one was refused.</param>
    /// <param name="trace">Given the engine's log lines (info and up) when the pairing trace is on.</param>
    /// <summary>
    /// Told the console's server type once its control answer gave one, on the session's own thread, whether
    /// or not the connect then succeeds.
    /// </summary>
    public Action<int>? ServerTypeSeen { get; init; }

    public NativeStreamingSession(
        string consoleId,
        IPAddress address,
        IConsoleCredentialStore credentials,
        Func<bool, CancellationToken, Task<string?>>? loginPin = null,
        Action<string>? trace = null)
        : this(consoleId, address, credentials, loginPin, trace, loopback: null)
    {
    }

    /// <summary>
    /// A session over the account route. <paramref name="drive"/> is the cloud half: given the link once the
    /// control leg is bound, it runs the rendezvous and either lets the session proceed or abandons it. It is
    /// cancelled when the session is.
    /// </summary>
    /// <param name="address">The console's stored address, which the engine's requests name; it need not route.</param>
    /// <param name="stunServers">Resolved IPv4 STUN servers for our legs' reflexive addresses; empty asks none.</param>
    public static NativeStreamingSession ForAccount(
        string consoleId,
        IPAddress address,
        IConsoleCredentialStore credentials,
        Func<NativeRendezvousLink, CancellationToken, Task> drive,
        IReadOnlyList<IPEndPoint> stunServers,
        Func<bool, CancellationToken, Task<string?>>? loginPin = null,
        Action<string>? trace = null,
        HalyardConsolePlatform platform = HalyardConsolePlatform.Ps5)
        => new(consoleId, address, credentials, loginPin, trace, loopback: null,
               new AccountRoute(drive, stunServers, DriveBudget, Bind: null, StageTimeoutMs: 0, SigninWindowMs: 0, platform));

    /// <summary>For tests: a session against the engine's loopback console, on its ports, with no broadcast.</summary>
    internal NativeStreamingSession(
        string consoleId,
        IPAddress address,
        IConsoleCredentialStore credentials,
        Func<bool, CancellationToken, Task<string?>>? loginPin,
        Action<string>? trace,
        LoopbackPorts? loopback,
        AccountRoute? account = null,
        bool? controlV2 = null)
    {
        if (account is not null)
        {
            ArgumentNullException.ThrowIfNull(account.Drive);
            ArgumentNullException.ThrowIfNull(account.StunServers);
        }

        _account = account;
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        _consoleId = consoleId;
        _address = address ?? throw new ArgumentNullException(nameof(address));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _loginPin = loginPin;
        _trace = trace;
        _loopback = loopback;
        _v2OptIn = controlV2 ?? V2HandshakeOptIn;
    }

    /// <summary>The loopback console's ports, in place of 9295-9297, and no arm broadcast.</summary>
    internal readonly record struct LoopbackPorts(ushort Control, ushort Senkusha, ushort Stream);

    /// <summary>
    /// The account route: the cloud half, the STUN servers, and how long the rendezvous may take. A test binds
    /// loopback (<paramref name="Bind"/>) and shortens the engine's stage and sign-in windows; zero takes its defaults.
    /// </summary>
    internal sealed record AccountRoute(
        Func<NativeRendezvousLink, CancellationToken, Task> Drive,
        IReadOnlyList<IPEndPoint> StunServers,
        TimeSpan DriveTimeout,
        IPAddress? Bind,
        uint StageTimeoutMs,
        uint SigninWindowMs,
        HalyardConsolePlatform Platform = HalyardConsolePlatform.Ps5);

    /// <summary>
    /// How long the cloud half may take to let the session proceed. Generous: a console can take about twenty
    /// seconds to send its ACCEPT, and a rest-mode wake comes first.
    /// </summary>
    internal static readonly TimeSpan DriveBudget = TimeSpan.FromSeconds(90);

    /// <summary>How long the end of a session waits for the cloud half to leave its session.</summary>
    internal static readonly TimeSpan TeardownBudget = TimeSpan.FromSeconds(10);

    /// <summary>How long disposal waits for the session thread: every wait that thread makes as it ends.</summary>
    internal TimeSpan DisposeBudget => _account is null ? GoodbyeBudget : GoodbyeBudget + TeardownBudget;

    public IObservable<EncodedVideoFrame> VideoFrames => _video;

    public IObservable<EncodedAudioFrame> AudioFrames => _audio;

    public IObservable<SessionStatistics> Statistics => _stats;

    public ISessionInputSink InputSink => _input;

    public IBandwidthController BandwidthController
        => _bandwidth ?? throw new InvalidOperationException("Connect before using BandwidthController.");

    public SessionState State => _state;

    public string? EndReason { get; private set; }

    public SessionEndKind EndKind { get; private set; }

    public bool RestConsoleOnDisconnect { get; set; }

    public double? MillisecondsSinceConsoleActivity
        => Interlocked.Read(ref _msSinceActivity) is var ms and >= 0 ? ms : null;

    /// <summary>Asks for a key frame; the engine spaces the requests (200 ms), so a caller need not.</summary>
    public void RequestKeyFrame() => Interlocked.Or(ref _commands, (int)ClientCommand.Keyframe);

    public async Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("A session connects once.");
        }

        _bandwidth = new EngineBandwidthController(new AdaptiveBandwidthController(config));
        RestConsoleOnDisconnect = config.RestConsoleOnDisconnect;

        HalyardPairingRecord? pairing;
        try
        {
            pairing = await LoadPairingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // No session thread exists yet, so nothing else would end this session and disposal would wait.
            _state = SessionState.Closed;
            Finish();
            _ended.TrySetResult();
            throw;
        }

        bool usable = pairing is { Companion.Length: 16, RegistrationKey.Length: > 0 };

        // The account route pairs as it connects. Every session on it registers on its own association anyway
        // (/sess/rgst before /sess/init), so with no usable pairing stored this session keeps what that
        // registration returns, connects on it, and saves it.
        if (!usable && _account is not null)
        {
            Trace(pairing is null
                ? "engine: no pairing is stored for this console, so this session pairs it and connects on the result"
                : "engine: the stored pairing is from an older version, so this session pairs the console again");
            pairing = null;
            _pairsHere = true;
        }
        else if (pairing is null)
        {
            return Fail("This console isn't paired with this PC. Pair it again to connect.", SessionFailureKind.Permanent);
        }
        else if (!usable)
        {
            return Fail(
                "This console's pairing is from an older version and can't open a session. Pair it again to connect.",
                SessionFailureKind.Permanent);
        }

        if (_address.AddressFamily != AddressFamily.InterNetwork)
        {
            return Fail($"'{_address}' is not an IPv4 address, and the console is reached over IPv4.", SessionFailureKind.Permanent);
        }

        var request = new ConnectRequest(
            pairing,
            DeviceId: HalyardDeviceIdentity.Current().ToArray(),
            InterfaceMtu: _loopback is null ? LinkMetrics.InterfaceMtuTowards(_address) : null,
            Config: config);

        _handshake = new TaskCompletionSource<SessionHandshakeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration cancel = cancellationToken.Register(Cancel);

        var thread = new Thread(() => Run(request))
        {
            Name = "Ripcord session",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        thread.Start();

        return await _handshake.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _started) == 0 || _ended.Task.IsCompleted)
        {
            Finish();
            return;
        }

        // The goodbye is the engine's: DISCONNECT, after the rest request when one was chosen. A session still
        // connecting is cancelled instead.
        int goodbye = (int)ClientCommand.Disconnect
            | (RestConsoleOnDisconnect ? (int)ClientCommand.RestConsole : 0)
            | (_state == SessionState.Connecting ? (int)ClientCommand.Cancel : 0);
        Interlocked.Or(ref _commands, goodbye);
        await _lifetime.CancelAsync().ConfigureAwait(false);

        try
        {
            await _ended.Task.WaitAsync(DisposeBudget).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The thread is a background thread and frees the client when it ends; nothing waits on it longer.
            Trace($"engine: the session did not end within {DisposeBudget.TotalSeconds:0} s");
        }
    }

    private void Cancel()
    {
        Interlocked.Or(ref _commands, (int)ClientCommand.Cancel);
        _lifetime.Cancel();
    }

    /// <summary>A failure before the session thread starts: nothing native exists, so this ends the session itself.</summary>
    private SessionHandshakeResult Fail(string reason, SessionFailureKind kind)
    {
        _state = SessionState.Closed;
        Finish();
        _ended.TrySetResult();
        return new SessionHandshakeResult(false, reason, kind);
    }

    /// <summary>
    /// After an accepted v2 session: the token it rolled to becomes the pairing's, so the next session presents
    /// what the console now expects. Saved on the session thread, before the stream is handed over. A save that
    /// fails is traced and the stream goes on; the next session then presents the older token, which the console
    /// may refuse (the engine falls back to v1, <c>v2_token_desync</c>).
    /// </summary>
    private unsafe void KeepRolledToken(HalyardPairingRecord pairing, RipcordClientResult result)
    {
        if (result.control_v2)
        {
            Trace("engine: the session ran the v2 control plane");
        }

        if (result.v2_token_desync)
        {
            Trace("engine: the console refused the pairing's v2 token and the session fell back to v1; pairing the console again recovers it");
        }

        if (!result.has_v2_next_token)
        {
            return;
        }

        byte[] next = new ReadOnlySpan<byte>(result.v2_next_token, RolledTokenLength).ToArray();
        try
        {
            _credentials.SaveAsync(_consoleId, (pairing with { RolledToken = next }).Serialize(), CancellationToken.None)
                .GetAwaiter().GetResult();
            Trace("engine: kept the v2 session's rolled token with the pairing");
        }
        catch (Exception ex)
        {
            Trace($"engine: could not keep the v2 session's rolled token: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<HalyardPairingRecord?> LoadPairingAsync(CancellationToken cancellationToken)
    {
        byte[]? blob = await _credentials.LoadAsync(_consoleId, cancellationToken).ConfigureAwait(false);
        return blob is not null && HalyardPairingRecord.TryDeserialize(blob, out HalyardPairingRecord? record) ? record : null;
    }

    /// <summary>What the session thread connects with. <see cref="Pairing"/> is null when it pairs as it connects.</summary>
    private sealed record ConnectRequest(
        HalyardPairingRecord? Pairing, byte[] DeviceId, int? InterfaceMtu, SessionConfig Config);

    // ---- the session thread ----

    private unsafe void Run(ConnectRequest request)
    {
        GCHandle self = GCHandle.Alloc(this);
        RipcordClient* client = null;
        _isPs5 = (request.Pairing?.Platform ?? _account?.Platform) != HalyardConsolePlatform.Ps4;
        bool streamed = false;
        try
        {
            client = NewClient(request, self);
            if (client is null)
            {
                _handshake!.TrySetResult(new SessionHandshakeResult(
                    false, "The Rust engine refused this session's settings.", SessionFailureKind.Permanent));
                return;
            }

            if (_account is not null && RunRendezvous(client, _account) is { } failure)
            {
                _handshake!.TrySetResult(failure);
                return;
            }

            RipcordClientStage stage = RipcordClientStage.Idle;
            NativeMethods.ripcord_client_connect(client, &stage);
            RipcordClientResult result;
            NativeMethods.ripcord_client_result(client, &result);
            if (result.server_type >= 0)
            {
                ServerTypeSeen?.Invoke(result.server_type);
            }

            // "STREAM_READY or later": the console's first frame can land before connect returns.
            if (stage is RipcordClientStage.StreamReady or RipcordClientStage.Streaming)
            {
                streamed = true;
                if (request.Pairing is { } kept)
                {
                    KeepRolledToken(kept, result);
                }
                _declaredMtu = LinkMetrics.MtuToDeclare(request.InterfaceMtu);
                _declaredRttMs = result.echo_rtt_us >= 0 ? result.echo_rtt_us / 1000.0 : null;
                _mtuConfirmed = result.mtu_confirmed;
                _state = SessionState.Streaming;
                _handshake!.TrySetResult(new SessionHandshakeResult(true, null));

                bool alive = true;
                do
                {
                    // The power state is the engine's to apply on this thread only (ripcord_client_set_power).
                    if (_bandwidth?.TakePendingPower() is { } power)
                    {
                        SetPower(client, power);
                    }
                }
                while (alive && NativeMethods.ripcord_client_pump(client, PumpWaitMs, &alive) == RipcordStatus.Ok);

                NativeMethods.ripcord_client_result(client, &result);
                (EndReason, EndKind) = _fault is null
                    ? Ending(result)
                    : ("The session failed inside the app.", SessionEndKind.ConnectionFailed);
            }
            else
            {
                (string reason, SessionFailureKind kind) = _fault is { } fault
                    ? ($"The session failed inside the app: {fault.Message}", SessionFailureKind.Retryable)
                    : Failure(result, ps4Above720p: !_isPs5 && request.Config.Height > 720);
                Trace($"engine: connect ended at {result.stage}, {result.end_reason}");
                _handshake!.TrySetResult(new SessionHandshakeResult(false, reason, kind)
                {
                    // Refused before the control session opened: /sess/init's 401/403. A refusal later (the
                    // stream's SESSION_REPLY) is not a pairing the console is still taking in, and retrying it
                    // only meets a busy console.
                    RefusedByConsole = result.end_reason == RipcordClientEnd.Refused
                                       && result.stage == RipcordClientStage.Idle,
                });
            }
        }
        catch (Exception ex)
        {
            // Nothing in here should throw; if something does, the caller still gets an answer and the thread ends.
            Trace($"engine: the session thread failed: {ex.GetType().Name}: {ex.Message}");
            _handshake!.TrySetResult(new SessionHandshakeResult(false, $"The session failed: {ex.Message}", SessionFailureKind.Retryable));
            if (streamed)
            {
                (EndReason, EndKind) = ("The session failed inside the app.", SessionEndKind.ConnectionFailed);
            }
        }
        finally
        {
            if (client is not null)
            {
                NativeMethods.ripcord_client_free(client);
            }

            self.Free();
            ReleaseAccountRoute();
            _state = SessionState.Closed;
            Finish();
            _ended.TrySetResult();
        }
    }

    private void Finish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
        {
            return;
        }

        _video.OnCompleted();
        _audio.OnCompleted();
        _stats.OnCompleted();
    }

    private unsafe RipcordClient* NewClient(ConnectRequest request, GCHandle self)
    {
        // With no pairing the client starts without a key and adopts the one its registration opens.
        HalyardPairingRecord? pairing = request.Pairing;
        byte[] registrationKey = pairing?.RegistrationKey ?? [];
        SessionConfig session = request.Config;
        byte[] address = _address.GetAddressBytes();

        // The engine copies the config and the callbacks (ripcord_client_new's contract), so neither outlives this.
        fixed (byte* key = registrationKey, device = request.DeviceId)
        {
            var config = new RipcordClientConfig
            {
                is_ps5 = _isPs5,
                registration_key = key,
                registration_key_length = (nuint)registrationKey.Length,
                device_id = device,
                device_id_length = (nuint)request.DeviceId.Length,
                os_major = Environment.OSVersion.Version.Major,
                os_minor = Environment.OSVersion.Version.Minor,
                width = session.Width,
                height = session.Height,
                fps = session.TargetFps,
                bitrate_kbps = session.InitialBitrateKbps,
                allow_hevc = session.CodecPreference == VideoCodec.Hevc,
                hdr = session.RequestedDynamicRange == DynamicRange.Hdr,
                report_connection_quality = session.ReportConnectionQuality,
                interface_mtu = (uint)Math.Max(request.InterfaceMtu ?? 0, 0),
                console_supports_gcm = pairing?.SupportsGcm ?? false,

                // The LAN route only: an account-route pairing never selects v2 (ps5-v2-control-plane.md).
                control_v2 = _v2OptIn && _account is null && _isPs5,
                has_rolled_token = pairing?.RolledToken.Length == RolledTokenLength,
            };

            if (config.has_rolled_token)
            {
                for (int i = 0; i < RolledTokenLength; i++)
                {
                    config.rolled_token[i] = pairing!.RolledToken[i];
                }
            }

            for (int i = 0; i < 4; i++)
            {
                config.console[i] = address[i];
            }

            for (int i = 0; pairing is not null && i < 16; i++)
            {
                config.companion[i] = pairing.Companion[i];
            }

            if (_account is { } account)
            {
                config.route = NativeAccountRegistration.RendezvousRoute;
                config.dgram_stage_timeout_ms = account.StageTimeoutMs;
                config.signin_prompt_window_ms = account.SigninWindowMs;
                if (account.Bind is { } bind)
                {
                    byte[] bindAddress = bind.GetAddressBytes();
                    for (int i = 0; i < 4; i++)
                    {
                        config.bind_address[i] = bindAddress[i];
                    }
                }
            }

            if (_loopback is { } ports)
            {
                config.control_port = ports.Control;
                config.senkusha_port = ports.Senkusha;
                config.stream_port = ports.Stream;
                config.no_arm_broadcast = true;
            }

            var callbacks = new RipcordClientCallbacks
            {
                user = (void*)GCHandle.ToIntPtr(self),
                log = &OnLog,
                stage = &OnStage,
                video_frame = &OnVideo,
                audio_frame = &OnAudio,
                poll_input = &OnPollInput,
                poll_passcode = &OnPollPasscode,
                poll_commands = &OnPollCommands,
                stats = &OnStats,
                poll_media = _account is null ? null : &OnPollMedia,
            };
            RipcordEcdhBackend ecdh = PlatformEcdh.Table;
            RipcordRandom random = EngineRandom.Table;

            // The STUN servers too are copied by ripcord_client_new.
            RipcordEndpoint[] stun = [.. (_account?.StunServers ?? []).Where(e => e.AddressFamily == AddressFamily.InterNetwork).Take(16).Select(Endpoint)];
            fixed (RipcordEndpoint* servers = stun)
            {
                config.stun_servers = servers;
                config.stun_server_count = (nuint)stun.Length;
                return NativeMethods.ripcord_client_new(&config, &callbacks, &ecdh, &random);
            }
        }
    }

    private static unsafe RipcordEndpoint Endpoint(IPEndPoint endpoint)
    {
        var e = new RipcordEndpoint { port = (ushort)endpoint.Port };
        byte[] address = endpoint.Address.GetAddressBytes();
        for (int i = 0; i < 4; i++)
        {
            e.address[i] = address[i];
        }

        return e;
    }

    // ---- the account route, on the session thread ----

    /// <summary>
    /// Binds the control leg, starts the cloud half with a link to it, and runs what it asks for until it lets the
    /// session proceed. Null to go on to the connect; otherwise the handshake's answer.
    /// </summary>
    private unsafe SessionHandshakeResult? RunRendezvous(RipcordClient* client, AccountRoute account)
    {
        RipcordLeg leg = default;
        if (NativeMethods.ripcord_client_rendezvous_prepare(client, &leg) != RipcordStatus.Ok)
        {
            return new SessionHandshakeResult(false, "The account route's connection could not be opened on this PC.", SessionFailureKind.Retryable);
        }

        var link = new NativeRendezvousLink(Leg(leg));
        _link = link;
        Trace($"engine: rendezvous control leg on local port {leg.local_port}"
              + (leg.has_reflexive ? $", reflexive {Describe(leg.reflexive)}" : ", no reflexive address"));

        CancellationToken lifetime = _lifetime.Token;
        _drive = StartDrive(account, link, lifetime);

        long deadline = Environment.TickCount64 + (long)account.DriveTimeout.TotalMilliseconds;
        string? failure = null;
        while (failure is null)
        {
            if (lifetime.IsCancellationRequested)
            {
                link.Close("cancelled before the connect began");
                return new SessionHandshakeResult(false, "Connecting was cancelled.", SessionFailureKind.Permanent);
            }

            if (Environment.TickCount64 >= deadline)
            {
                failure = $"the account service did not finish within {account.DriveTimeout.TotalSeconds:0} s";
                break;
            }

            if (!link.TryTake(5, out NativeRendezvousLink.Job? job) || job is null)
            {
                continue;
            }

            switch (job)
            {
                case NativeRendezvousLink.Begin begin:
                    RipcordPeer peer = NativeAccountRegistration.Peer(begin.Console, begin.ConsoleHashedId);
                    RipcordStatus begun;
                    fixed (byte* local = begin.LocalHashedId)
                    {
                        begun = NativeMethods.ripcord_client_rendezvous_begin(client, local, &peer);
                    }

                    if (begun == RipcordStatus.Ok)
                    {
                        _reached = begin.Console;
                        begin.Done.TrySetResult(true);
                    }
                    else
                    {
                        begin.Done.TrySetException(new InvalidOperationException($"our Init could not be sent to {begin.Console}: {begun}"));
                    }

                    break;

                case NativeRendezvousLink.Register register:
                    register.Done.TrySetResult(RegisterOnLeg(client, register, account));
                    break;

                case NativeRendezvousLink.Go go:
                    _media = go.Media;
                    _accountLifetime = go.Lifetime;
                    link.Close("the session has moved on to its connect");
                    return null;

                case NativeRendezvousLink.GiveUp giveUp:
                    failure = giveUp.Reason;
                    break;
            }
        }

        // A cancel reaches the cloud half too, which may abandon before this loop sees the token: still a cancel.
        if (lifetime.IsCancellationRequested)
        {
            link.Close("cancelled before the connect began");
            return new SessionHandshakeResult(false, "Connecting was cancelled.", SessionFailureKind.Permanent);
        }

        link.Close(failure);
        Trace($"engine: the rendezvous ended without a connect: {failure}");
        return new SessionHandshakeResult(
            false, $"Couldn't reach the console through your account: {failure}", SessionFailureKind.Retryable);
    }

    /// <summary>The cloud half, on the thread pool: whatever it throws, or returning without proceeding, abandons.</summary>
    private static Task StartDrive(AccountRoute account, NativeRendezvousLink link, CancellationToken lifetime)
        => Task.Run(async () =>
        {
            try
            {
                await account.Drive(link, lifetime).ConfigureAwait(false);
                link.Abandon("the rendezvous finished without letting the session proceed");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                link.Abandon("cancelled");
            }
            catch (Exception ex)
            {
                link.Abandon(ex.Message);
            }
        });

    /// <summary>/sess/rgst on the session's own association. Null when it registered, or the reason it did not.</summary>
    private unsafe string? RegisterOnLeg(RipcordClient* client, NativeRendezvousLink.Register job, AccountRoute account)
    {
        if (job.Seed.Length != 16)
        {
            return "The console's registration seed did not arrive, so there is nothing to register with.";
        }

        if (!NativeConsoleRegistrar.NormaliseAccountId(job.AccountId, out string accountId, out string? refusal))
        {
            return refusal ?? "The account id is not one the engine can use.";
        }

        byte[] accountText = NativeConsoleRegistrar.NulTerminated(accountId);
        // The address our requests come from, toward the console's stored address, or the candidate reached
        // when none is stored yet; a test is on loopback.
        IPAddress toward = _address.Equals(IPAddress.Any) && _reached is { } reached ? reached.Address : _address;
        string clientAddress = account.Bind?.ToString() ?? LocalAddressOrAny(toward);
        byte[] clientText = NativeConsoleRegistrar.NulTerminated(clientAddress);
        RipcordRegistResult result = default;
        try
        {
            RipcordStatus status;
            fixed (byte* seed = job.Seed, a = accountText, c = clientText)
            {
                status = NativeMethods.ripcord_client_rendezvous_register(client, _isPs5, seed, a, c, &result);
            }

            if (status != RipcordStatus.Ok)
            {
                return $"The engine refused the registration call: {status}.";
            }

            if (result.status != NativeConsoleRegistrar.RegistStatus.Ok)
            {
                return NativeConsoleRegistrar.Describe(ref result);
            }

            if (_pairsHere)
            {
                KeepPairing(NativeConsoleRegistrar.Record(ref result.record));
            }

            return null;
        }
        finally
        {
            // A connect with a stored record keeps it, and the new one, a long-term secret, is kept nowhere. One
            // that pairs as it connects has saved it above, and the engine holds the copy it connects with.
            result = default;
            Array.Clear(job.Seed);
        }
    }

    /// <summary>
    /// Saves the pairing this session's registration opened, on the session thread, before the connect goes on:
    /// the console has registered this PC whether or not the stream then starts. A save that fails is traced and
    /// the connect goes on; the next session pairs again.
    /// </summary>
    private void KeepPairing(HalyardPairingRecord record)
    {
        try
        {
            _credentials.SaveAsync(_consoleId, record.Serialize(), CancellationToken.None).GetAwaiter().GetResult();
            Trace("engine: this session paired the console, and the pairing is saved");
        }
        catch (Exception ex)
        {
            Trace($"engine: this session paired the console, but the pairing could not be saved: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string LocalAddressOrAny(IPAddress console)
    {
        try
        {
            return NativeConsoleRegistrar.LocalAddressToward(console, 9303);
        }
        catch (SocketException)
        {
            return IPAddress.Any.ToString();
        }
    }

    /// <summary>
    /// poll_media: the first call starts the cloud half's negotiation of the A/V leg and says "not yet"; later calls
    /// say "not yet" until it answers, then hand the console's endpoint to the engine. -1 gives up.
    /// </summary>
    private unsafe int PollMedia(RipcordLeg* leg, RipcordPeer* peer)
    {
        if (_media is not { } media)
        {
            return -1;
        }

        if (_mediaAnswer is null)
        {
            RendezvousLeg ours = Leg(*leg);
            Trace($"engine: rendezvous A/V leg on local port {ours.LocalPort}"
                  + (ours.Reflexive is { } r ? $", reflexive {r.Address}:{r.Port}" : string.Empty) + "; negotiating");
            CancellationToken lifetime = _lifetime.Token;
            _mediaAnswer = Task.Run(() => media(ours, lifetime));
            return 0;
        }

        if (!_mediaAnswer.IsCompleted)
        {
            return 0;
        }

        if (!_mediaAnswer.IsCompletedSuccessfully)
        {
            Trace($"engine: the media negotiation failed: {_mediaAnswer.Exception?.GetBaseException().Message ?? "cancelled"}");
            return -1;
        }

        if (_mediaAnswer.Result is not { } endpoint
            || !IPAddress.TryParse(endpoint.Address, out IPAddress? address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || endpoint.ConsoleHashedId.Length != 20)
        {
            return -1;
        }

        *peer = NativeAccountRegistration.Peer(new IPEndPoint(address, endpoint.Port), endpoint.ConsoleHashedId);
        return 1;
    }

    /// <summary>
    /// After the client is freed: the link closes, and what the cloud half kept alive for the stream (the cloud
    /// session, the push channel) is let go, waiting a bounded time for it and for the cloud half to finish.
    /// </summary>
    private void ReleaseAccountRoute()
    {
        if (_account is null)
        {
            return;
        }

        _link?.Close("the session ended");
        _lifetime.Cancel();
        IAsyncDisposable? lifetime = Interlocked.Exchange(ref _accountLifetime, null);
        Task release = Task.Run(async () =>
        {
            if (lifetime is not null)
            {
                await lifetime.DisposeAsync().ConfigureAwait(false);
            }

            if (_drive is { } drive)
            {
                await drive.ConfigureAwait(false);
            }
        });

        try
        {
            if (!release.Wait(TeardownBudget))
            {
                Trace("engine: the account service was still leaving its session when the session ended");
            }
        }
        catch (AggregateException ex)
        {
            Trace($"engine: leaving the account session failed: {ex.GetBaseException().Message}");
        }
    }

    private static unsafe RendezvousLeg Leg(RipcordLeg leg)
        => new(
            leg.local_port,
            leg.has_reflexive ? (new IPAddress(new ReadOnlySpan<byte>(leg.reflexive.address, 4)).ToString(), leg.reflexive.port) : null,
            leg.endpoint_independent switch { 1 => true, 0 => false, _ => null });

    private static unsafe string Describe(RipcordEndpoint endpoint)
        => $"{new IPAddress(new ReadOnlySpan<byte>(endpoint.address, 4))}:{endpoint.port}";

    /// <summary>The device's power and thermal state, which caps the engine's adaptive ladder. An unknown battery is -1.</summary>
    private static unsafe void SetPower(RipcordClient* client, PowerState power)
        => NativeMethods.ripcord_client_set_power(
            client,
            power.Source == PowerSource.Battery,
            power.BatteryPercent ?? -1,
            power.ThermalThrottling,
            power.EnergySaverActive,
            power.BatteryCritical);

    // ---- what the session's result means, in words ----

    /// <summary>Why a connect that did not reach the stream failed, and whether trying again could help.</summary>
    /// <summary>Asked of a PS4 that cannot do it, the console ends the session as the stream's keys are exchanged.</summary>
    public const string Ps4RefusedResolution =
        "This PS4 ended the session when asked for a resolution above 720p. Only a PS4 Pro streams at 1080p: "
        + "choose 720p in Settings.";

    internal static (string Reason, SessionFailureKind Kind) Failure(RipcordClientResult r, bool ps4Above720p = false)
    {
        if (ps4Above720p && r is { end_reason: RipcordClientEnd.ConsoleClosed, stage: RipcordClientStage.StreamKeys })
        {
            return (Ps4RefusedResolution, SessionFailureKind.Permanent);
        }

        string during = Doing(r.stage);
        return r.end_reason switch
        {
            RipcordClientEnd.SigninCancelled => ("Sign-in cancelled: no login passcode entered.", SessionFailureKind.Permanent),
            RipcordClientEnd.SigninRejected => ("The console refused the login passcode.", SessionFailureKind.Permanent),
            RipcordClientEnd.SigninNoSession => (
                "The console didn't start a session after sign-in. Check that you're signed in to PlayStation "
                + "Network on the console: signing in on another console of the same kind signs this one out.",
                SessionFailureKind.Permanent),
            RipcordClientEnd.Refused => (
                "The console refused the connection. If it was paired moments ago, try again in a few seconds; "
                + "otherwise, pair it again.",
                SessionFailureKind.Permanent),
            RipcordClientEnd.ConsoleClosed => (ConsoleSaid("The console ended the session while it was starting", r),
                SessionFailureKind.EndedByConsole),
            RipcordClientEnd.Timeout => ($"The console stopped answering while {during}.", SessionFailureKind.Retryable),
            RipcordClientEnd.NoMedia => ("The console didn't send a stream.", SessionFailureKind.Retryable),
            RipcordClientEnd.HostCancel => ("Connecting was cancelled.", SessionFailureKind.Permanent),
            RipcordClientEnd.RandomRefused => (
                "This PC's random number source refused a request, so the session stopped before anything secret was sent.",
                SessionFailureKind.Permanent),
            RipcordClientEnd.ChannelError => ($"The connection to the console failed while {during}.", SessionFailureKind.Retryable),
            _ => ($"The session ended while {during}, before the stream started.", SessionFailureKind.Retryable),
        };
    }

    /// <summary>How a streaming session ended. A goodbye of ours is no failure, so it has no reason.</summary>
    internal static (string? Reason, SessionEndKind Kind) Ending(RipcordClientResult r) => r.end_reason switch
    {
        RipcordClientEnd.UserDisconnect or RipcordClientEnd.HostCancel => (null, SessionEndKind.Unknown),
        RipcordClientEnd.ConsoleClosed => (ConsoleSaid("The console ended the session", r), SessionEndKind.EndedByConsole),
        RipcordClientEnd.Timeout => ("The console stopped answering.", SessionEndKind.ConnectionFailed),
        _ => ("The connection to the console was lost.", SessionEndKind.ConnectionFailed),
    };

    private static string Doing(RipcordClientStage stage) => stage switch
    {
        RipcordClientStage.Idle => "opening the connection",
        RipcordClientStage.ControlOpen => "signing in",
        RipcordClientStage.SignedIn => "waiting for the console to start a session",
        RipcordClientStage.SessionReady => "measuring the link",
        RipcordClientStage.SenkushaUp => "opening the stream",
        RipcordClientStage.TakionUp or RipcordClientStage.StreamKeys => "setting up the stream's encryption",
        _ => "starting the stream",
    };

    /// <summary>The console's DISCONNECT reason, when it gave one: NUL-terminated inside its 64 bytes.</summary>
    private static unsafe string ConsoleSaid(string what, RipcordClientResult r)
    {
        var field = new ReadOnlySpan<byte>(r.console_disconnect_reason, 64);
        int end = field.IndexOf((byte)0);
        string said = Encoding.UTF8.GetString(end < 0 ? field : field[..end]).Trim();
        return said.Length == 0 ? what + "." : $"{what}: {said}.";
    }

    // ---- callbacks, all on the session thread ----

    private static unsafe NativeStreamingSession Of(void* user) => (NativeStreamingSession)GCHandle.FromIntPtr((nint)user).Target!;

    private void Trace(string line)
    {
        _trace?.Invoke(line);
        Debug.WriteLine($"Ripcord: {line}");
    }

    // An exception that leaves an UnmanagedCallersOnly method ends the process, so each callback catches
    // everything. A subscriber is the usual source: a decoder or a view-model, not this class.

    /// <summary>What a callback does with an exception: the session is asked to end, and says why when it has.</summary>
    private static unsafe void Contain(void* user, string where, Exception ex)
    {
        try
        {
            NativeStreamingSession s = Of(user);
            Interlocked.Or(ref s._commands, (int)ClientCommand.Cancel);
            if (Interlocked.CompareExchange(ref s._fault, ex, null) is null)
            {
                s.Trace($"engine: {where} failed inside the app, so the session is ending: {ex.GetType().Name}: {ex.Message}");
            }
        }
        catch (Exception)
        {
            // The handle is gone or the trace threw: there is nobody left to tell.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnLog(void* user, uint level, byte* line)
    {
        try
        {
            // RIPCORD_LOG_DEBUG is 0; info and up go to the trace.
            if (level > 0)
            {
                Of(user).Trace("engine: " + Marshal.PtrToStringUTF8((nint)line));
            }
        }
        catch (Exception)
        {
            // A log line that can't be written ends nothing.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStage(void* user, RipcordClientStage stage)
    {
        try
        {
            Of(user)._stage = stage;
        }
        catch (Exception ex)
        {
            Contain(user, "a stage change", ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnVideo(void* user, byte* data, nuint length, bool keyframe, uint ageUs)
    {
        try
        {
            NativeStreamingSession s = Of(user);
            int n = checked((int)length);
            if (n > s._frame.Length)
            {
                s._frame = new byte[Math.Max(n, s._frame.Length * 2)];
            }

            new ReadOnlySpan<byte>(data, n).CopyTo(s._frame);

            // Stamped when its first packet arrived: the engine says how long ago that was.
            long stamp = DateTime.UtcNow.Ticks - ageUs * (TimeSpan.TicksPerMillisecond / 1000);

            // One buffer, reused: the frame is valid only during this call, and its consumer copies what it keeps.
            s._video.OnNext(new EncodedVideoFrame(new ReadOnlyMemory<byte>(s._frame, 0, n), stamp, keyframe));
        }
        catch (Exception ex)
        {
            Contain(user, "a video frame", ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnAudio(void* user, byte* data, nuint length)
    {
        try
        {
            Of(user)._audio.OnNext(new EncodedAudioFrame(
                new ReadOnlySpan<byte>(data, checked((int)length)).ToArray(), DateTime.UtcNow.Ticks));
        }
        catch (Exception ex)
        {
            Contain(user, "an audio frame", ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe bool OnPollInput(void* user, RipcordInputState* state)
    {
        try
        {
            return Of(user)._input.TryRead(state);
        }
        catch (Exception ex)
        {
            Contain(user, "reading the controller", ex);
            return false;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe uint OnPollCommands(void* user)
    {
        try
        {
            return (uint)Interlocked.Exchange(ref Of(user)._commands, 0);
        }
        catch (Exception)
        {
            // Only a dead handle gets here, so the session has no owner: end it.
            return (uint)ClientCommand.Cancel;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPollMedia(void* user, RipcordLeg* leg, RipcordPeer* peer)
    {
        try
        {
            return leg is null || peer is null ? -1 : Of(user).PollMedia(leg, peer);
        }
        catch (Exception ex)
        {
            Contain(user, "the media negotiation", ex);
            return -1;
        }
    }

    /// <summary>
    /// The passcode, asked for on the thread pool and polled: 0 while the person is still typing, 1 with the digits
    /// written, -1 to give up. A new <paramref name="retry"/> asks again.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPollPasscode(void* user, uint retry, byte* output, nuint size)
    {
        try
        {
            return Of(user).PollPasscode(retry, output, size);
        }
        catch (Exception ex)
        {
            Contain(user, "asking for the passcode", ex);
            return -1;
        }
    }

    private unsafe int PollPasscode(uint retry, byte* output, nuint size)
    {
        if (_loginPin is not { } ask)
        {
            return -1;
        }

        if (_pin is null || retry != _pinRetry)
        {
            _pinRetry = retry;
            CancellationToken token = _lifetime.Token;
            _pin = Task.Run(() => ask(retry > 0, token), token);
            return 0;
        }

        if (!_pin.IsCompleted)
        {
            return 0;
        }

        if (!_pin.IsCompletedSuccessfully || _pin.Result is not { Length: > 0 } digits)
        {
            return -1;
        }

        byte[] ascii = Encoding.ASCII.GetBytes(digits);
        if ((nuint)ascii.Length + 1 > size)
        {
            return -1;
        }

        ascii.CopyTo(new Span<byte>(output, ascii.Length));
        output[ascii.Length] = 0;
        return 1;
    }

    /// <summary>
    /// One statistics window (200 ms). The engine's packet counts run from the stream's start, so the window's
    /// loss is the difference from the last.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStats(void* user, RipcordClientStats* stats)
    {
        try
        {
            Of(user).Report(stats);
        }
        catch (Exception ex)
        {
            Contain(user, "a statistics window", ex);
        }
    }

    private unsafe void Report(RipcordClientStats* stats)
    {
        NativeStreamingSession s = this;
        ulong received = stats->packets_received - s._lastReceived;
        ulong lost = stats->packets_lost - s._lastLost;
        (s._lastReceived, s._lastLost) = (stats->packets_received, stats->packets_lost);
        ulong total = received + lost;
        double loss = total > 0 ? (double)lost / total : 0.0;

        Interlocked.Exchange(ref s._msSinceActivity, stats->ms_since_console_activity);
        s._bandwidth?.ReportNetworkSample(new NetworkSample(stats->rtt_ms, loss, JitterMs: 0, ObservedUnits: (long)total));
        s._stats.OnNext(new SessionStatistics(
            RoundTripTimeMs: stats->rtt_ms,
            BitrateKbps: (int)Math.Min(stats->kbps, int.MaxValue),
            Fps: 0,
            PacketLossRatio: loss,
            DecodeTimeMs: 0,
            DeclaredMtu: s._declaredMtu,
            DeclaredRttMs: s._declaredRttMs,
            MtuConfirmed: s._mtuConfirmed,
            ConsoleTargetBitrateKbps: (int)Math.Min(stats->console_target_kbps, int.MaxValue)));
    }
}

/// <summary>The ABI's <c>RIPCORD_CMD_*</c> flags (ripcord-ffi's client.rs), which the bindings do not carry.</summary>
[Flags]
internal enum ClientCommand
{
    Cancel = 1 << 0,
    Keyframe = 1 << 1,
    Disconnect = 1 << 2,
    RestConsole = 1 << 3,
}

/// <summary>
/// The native session's <see cref="IBandwidthController"/>: the .NET adaptive controller, plus a hand-off of the
/// power and thermal state to the engine, whose own ladder it caps. <see cref="ReportThermalPowerState"/> runs
/// on whatever thread the power monitor raises on; the session thread takes the newest state between pump calls.
/// </summary>
internal sealed class EngineBandwidthController(AdaptiveBandwidthController inner) : IBandwidthController
{
    private PowerState? _pending;

    public string LastDecisionReason => inner.LastDecisionReason;

    public void ReportNetworkSample(NetworkSample sample) => inner.ReportNetworkSample(sample);

    public BitrateDecision RecommendBitrate() => inner.RecommendBitrate();

    public void ReportThermalPowerState(PowerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        inner.ReportThermalPowerState(state);
        Volatile.Write(ref _pending, state);
    }

    /// <summary>The newest state reported since the last call, or null: each one reaches the engine once.</summary>
    internal PowerState? TakePendingPower() => Interlocked.Exchange(ref _pending, null);
}
