using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Ripcord.Core.Discovery;
using Ripcord.Core.Net.Udp;
using Ripcord.Core.Reactive;
using Ripcord.Core.Sessions;
using Ripcord.Protocol.Halyard.Discovery;
using Ripcord.Protocol.Halyard.Common.Control;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Common.Crypto.V2;
using Ripcord.Protocol.Halyard.Common.Input;
using Ripcord.Protocol.Halyard.Common.Streaming;
using Ripcord.Protocol.Halyard.Takion;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.Protocol.Halyard.Session;

/// <summary>
/// How the client reached the console, as the console is told in <c>RP-ConPath</c> on <c>/sess/ctrl</c>.
///
/// <para>
/// The console runs a different bring-up for each. On <see cref="Local"/> it hands the A/V leg straight to
/// :9297 and expects Takion there immediately. On <see cref="Rendezvous"/> it offers a second connection
/// through the cloud, which the client must answer and prelude before Takion. Declare the route actually
/// used: the console waits for the leg that matches it.
/// </para>
///
/// <para>Only 1 and 3 have been seen on the wire ([W]). 2 is unnamed.</para>
/// </summary>
public enum HalyardConnectionPath
{
    /// <summary>Reached directly on the LAN.</summary>
    Local = 1,

    /// <summary>Reached through the account rendezvous, whether the peer turned out to be on-LAN or not.</summary>
    Rendezvous = 3,
}

/// <summary>Where and how to reach a specific console for a direct session.</summary>
/// <param name="DeviceId">This client's device id (the hex-decoded Windows MachineGuid) for the RP-Did
/// field; when empty the session uses <see cref="HalyardDeviceIdentity.Current"/>.</param>
/// <param name="ConnectionPath">Which route got us here; see <see cref="HalyardConnectionPath"/>.</param>
public sealed record HalyardConnectionParameters(
    string ConsoleId,
    IPEndPoint ControlEndpoint,
    IPEndPoint StreamEndpoint,
    ReadOnlyMemory<byte> DeviceId = default,
    HalyardConnectionPath ConnectionPath = HalyardConnectionPath.Local);

/// <summary>
/// A prepared stream transport: the socket to run Takion over, and the endpoint to run it against.
/// </summary>
/// <param name="Socket">Owned and disposed by the session.</param>
public sealed record HalyardStreamTransport(UdpChannel Socket, IPEndPoint Endpoint);

/// <summary>
/// Produces the A/V transport when the LAN default will not do. The account route needs this: its stream leg
/// is a separately negotiated connection reached on a different port, opened with its own prelude.
/// </summary>
public delegate Task<HalyardStreamTransport> HalyardStreamTransportFactory(CancellationToken cancellationToken);

/// <summary>
/// The direct-console session: runs the /sess handshake over the control channel, establishes the control
/// crypto, completes the console's sign-in when it is locked, then opens the stream socket and demuxes
/// video and audio into the neutral observables while sending controller input. With the passthrough
/// crypto the handshake is well-formed but a real console rejects it.
/// </summary>
public sealed class HalyardStreamingSession : IStreamingSession
{
    private readonly HalyardConnectionParameters _parameters;
    private readonly IHalyardControlChannel _control;
    private readonly IHalyardSessionCrypto _crypto;

    // The v2 control-plane crypto. The factory supplies it only when RIPCORD_V2_HANDSHAKE is set; the v2 branch
    // in ConnectAsync runs only when the pairing also selects the v2 control plane.
    private readonly HalyardV2SessionCrypto? _v2Crypto;
    private readonly IConsoleCredentialStore _credentials;

    private readonly Subject<EncodedVideoFrame> _video = new();
    private readonly Subject<EncodedAudioFrame> _audio = new();
    private readonly Subject<SessionStatistics> _stats = new();

    // The stream plane's crypto and demuxer. A v1 session uses the injected crypto throughout; a v2 session
    // swaps both to the v2 crypto before streaming.
    private IHalyardSessionCrypto _streamCrypto = null!; // set in the ctor
    private HalyardStreamDemuxer _demuxer;
    private Task? _rpcsLoop; // the v2 persistent RPCS channel, running for the session lifetime
    private readonly CancellationTokenSource _sessionCts = new();

    private UdpChannel? _streamSocket;
    private HalyardTakionStream? _takionStream;
    private HalyardSessionInputSink? _inputSink;

    // Input packets go through one queue and one drain loop, so they reach the wire in sequence order.
    // Bounded, dropping the oldest: under backpressure only the newest controller state matters.
    private Channel<byte[]>? _inputQueue;
    private Task? _inputSendLoop;
    private const int InputQueueCapacity = 256;
    private AdaptiveBandwidthController? _bandwidth;

    /// <summary>Decides when a CONNECTION_QUALITY report is sent.</summary>
    private readonly ConnectionQualityReporter _qualityReporter = new();
    private HalyardPairingRecord? _pairing;
    private SessionConfig? _config;
    private Task? _ctrlKeepAlive;

    // Supplies the console login passcode when the console is locked. The bool is true on a re-prompt after
    // a rejected passcode. Null for headless callers, which cannot sign a locked console in.
    private readonly Func<bool, CancellationToken, Task<string?>>? _loginPinProvider;

    // Set by the ctrl reader on the console's sign-in prompt and session-ready frames, awaited by the sign-in
    // gate. A message may arrive more than once; the first wins.
    private readonly TaskCompletionSource _loginPromptReceived =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sessionReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// The console's answer to the passcode in flight, armed per attempt by the sign-in gate and completed by
    /// the control reader. Null between attempts; a result arriving then is ignored.
    /// </summary>
    private volatile TaskCompletionSource<byte>? _loginResult;

    private readonly TaskCompletionSource _streamReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HalyardStreamingSession(
        HalyardConnectionParameters parameters,
        IHalyardControlChannel control,
        IHalyardSessionCrypto crypto,
        IConsoleCredentialStore credentials,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider = null,
        TimeSpan? controlPlaneDeadline = null,
        HalyardStreamTransportFactory? streamTransportFactory = null,
        HalyardV2SessionCrypto? v2Crypto = null)
    {
        _streamTransportFactory = streamTransportFactory;
        _controlPlaneDeadline = controlPlaneDeadline ?? DefaultControlPlaneDeadline;
        _parameters = parameters;
        _control = control;
        _crypto = crypto;
        _v2Crypto = v2Crypto;
        _credentials = credentials;
        _loginPinProvider = loginPinProvider;
        _streamCrypto = crypto;
        _demuxer = CreateDemuxer(crypto);
    }

    /// <summary>Builds a demuxer over a crypto and wires its A/V frames to the session's subjects.</summary>
    private HalyardStreamDemuxer CreateDemuxer(IHalyardSessionCrypto crypto)
    {
        var demuxer = new HalyardStreamDemuxer(crypto);
        demuxer.VideoFrameReady += frame => _video.OnNext(frame);
        demuxer.AudioFrameReady += frame => _audio.OnNext(frame);
        return demuxer;
    }

    public SessionState State { get; private set; } = SessionState.Connecting;

    /// <inheritdoc/>
    public string? EndReason { get; private set; }

    public SessionEndKind EndKind { get; private set; }
    public IObservable<EncodedVideoFrame> VideoFrames => _video;
    public IObservable<EncodedAudioFrame> AudioFrames => _audio;
    public IObservable<SessionStatistics> Statistics => _stats;

    /// <inheritdoc />
    /// <remarks>Seeded from the config in <c>ConnectAsync</c>. The app may set it just before teardown, and
    /// <c>DisposeAsync</c> honours this value, not the config's.</remarks>
    public bool RestConsoleOnDisconnect { get; set; }

    /// <inheritdoc />
    public double? MillisecondsSinceConsoleActivity => _takionStream?.MillisecondsSinceConsoleActivity;

    /// <summary>
    /// Turns each report-window (received, lost) A/V unit sample into a <see cref="SessionStatistics"/>. Frame
    /// rate and decode time are not known here and are reported as 0.
    /// </summary>
    private void OnPacketStatsSampled(long received, long lost)
    {
        long total = received + lost;
        double lossRatio = total > 0 ? (double)lost / total : 0.0;
        double rttMs = _takionStream?.RoundTripTimeMs ?? 0;

        // total lets the controller tell a real loss rate from one lost unit in a tiny window.
        _bandwidth?.ReportNetworkSample(new NetworkSample(rttMs, lossRatio, JitterMs: 0, ObservedUnits: total));

        // Sends the decision as CONNECTION_QUALITY when the config asks for it. It does not steer the console's
        // encoder: the message runs console to client, the vendor client never sends it, and the console
        // ignores ours. RipcordSettings.ToSessionConfig always passes false.
        if (_config?.ReportConnectionQuality == true && _bandwidth is not null && _takionStream is not null)
        {
            BitrateDecision decision = _bandwidth.RecommendBitrate();
            ConnectionQualityReport? report = _qualityReporter.Next(
                decision.BitrateKbps, rttMs, lossRatio * 100.0, DateTimeOffset.UtcNow);

            if (report is { } toSend)
            {
                _takionStream.ReportConnectionQuality(toSend);
            }
        }

        _stats.OnNext(new SessionStatistics(
            RoundTripTimeMs: rttMs,
            // The measured wire rate, not the rate we asked for.
            BitrateKbps: _takionStream?.MeasuredBitrateKbps ?? 0,
            Fps: 0,
            PacketLossRatio: lossRatio,
            DecodeTimeMs: 0,
            // What the bring-up measured and the launchSpec declared.
            DeclaredMtu: _confirmedMtu ?? LinkMetrics.MtuToDeclare(_measuredMtu),
            DeclaredRttMs: _measuredRttMs,
            MtuConfirmed: _confirmedMtu is not null,
            ReceiveQueueDepth: _takionStream?.AvQueueDepth ?? 0,
            ConsoleTargetBitrateKbps: _takionStream?.ConsoleTargetBitrateKbps ?? 0));
    }


    /// <summary>
    /// Asks the console for a fresh IDR. A no-op before the stream is up, and rate-limited inside the Takion
    /// stream.
    /// </summary>
    public void RequestKeyFrame() => _takionStream?.RequestKeyFrame();

    public ISessionInputSink InputSink => _inputSink ?? throw new InvalidOperationException("Connect before using InputSink.");
    public IBandwidthController BandwidthController => _bandwidth ?? throw new InvalidOperationException("Connect before using BandwidthController.");

    /// <summary>
    /// The default control-plane deadline, for a directly reached LAN console. The account route needs
    /// longer: its console gates the control plane on a cloud rendezvous that can take about twenty seconds.
    /// </summary>
    public static readonly TimeSpan DefaultControlPlaneDeadline = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Longest the control plane may take (pairing load through /sess/ctrl) before the handshake fails. The
    /// sign-in gate, senkusha and the stream are not under it: they run on the caller's token and bound
    /// themselves (senkusha 8 s, the stream <see cref="StreamBringUpTimeout"/>).
    /// </summary>
    private readonly TimeSpan _controlPlaneDeadline;
    private readonly HalyardStreamTransportFactory? _streamTransportFactory;

    /// <summary>
    /// Which handshake step is in flight, so a timeout can name it.
    /// </summary>
    private volatile string _connectStep = "starting";

    public async Task<SessionHandshakeResult> ConnectAsync(SessionConfig config, CancellationToken cancellationToken)
    {
        _bandwidth = new AdaptiveBandwidthController(config);

        // A deadline over the control plane: a console can accept the TCP connection and never answer.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_controlPlaneDeadline);
        CancellationToken token = deadline.Token;

        try
        {
            _connectStep = "loading pairing";
            _pairing = await LoadPairingAsync(token).ConfigureAwait(false);
            byte[]? registrationKey = _pairing?.RegistrationKey;
            _config = config;
            RestConsoleOnDisconnect = config.RestConsoleOnDisconnect;

            // The console family selects the SRC2/SRC3 arming probe, the /sie/ps4|ps5/ paths, RP-Version and
            // the control-KDF variant. A record with no platform deserializes as PS5.
            HalyardConsolePlatform platform = _pairing?.Platform ?? HalyardConsolePlatform.Ps5;

            // The v2 control plane: _v2Crypto is null unless RIPCORD_V2_HANDSHAKE is set, and the pairing must
            // also select v2. It replaces everything below.
            if (_v2Crypto is not null && _pairing is not null
                && HalyardInitSelection.Select(
                       HalyardSessionToken.HasRolledToken(_pairing.RolledToken),
                       _pairing.SupportsGcm, v2PreviouslyFailed: false) == HalyardInitFlavor.V2)
            {
                return await RunV2ControlHandshakeAsync(platform, token, cancellationToken).ConfigureAwait(false);
            }

            // The UDP search probe (SRC3 for PS5, SRC2 for PS4) goes before the TCP connect, as the vendor's
            // does. [X] Whether the console needs it: an awake one accepted :9295 with no probe. One probe
            // serves both init and ctrl (wire-confirmed). LAN only: on the rendezvous route the control plane
            // rides the 9303 association and no TCP listener is used.
            if (_parameters.ConnectionPath == HalyardConnectionPath.Local)
            {
                _connectStep = "probing the console's control listener";
                await HalyardControlSearch.ProbeAsync(
                    _parameters.ControlEndpoint.Address.ToString(), ps5: platform == HalyardConsolePlatform.Ps5, token).ConfigureAwait(false);
            }

            _connectStep = "opening the control connection";
            await _control.ConnectAsync(_parameters.ControlEndpoint, token).ConfigureAwait(false);

            _connectStep = "/sess/init";
            SessResponse initResponse = await SendInitAsync(registrationKey, token).ConfigureAwait(false);
            if (!initResponse.IsSuccess)
            {
                return Fail($"/sess/init rejected ({Describe(initResponse)}).", RefusalKind(initResponse)) with
                {
                    RefusedByConsole = RefusalKind(initResponse) == SessionFailureKind.Permanent,
                };
            }

            // v1 control-plane key establishment: KDF over (RP-Nonce || companion). Without either there is no
            // control key and the session stops here.
            HalyardControlKeyMaterial? keyMaterial = ControlKeyMaterial(
                initResponse.Header(SessProtocol.HeaderNonce), _pairing?.Companion, platform, out string? keyProblem);
            if (keyMaterial is null)
            {
                // A missing companion key is permanent; a bad nonce may not recur.
                return Fail(
                    keyProblem!,
                    _pairing?.Companion is { Length: 16 } ? SessionFailureKind.Unknown : SessionFailureKind.Permanent);
            }

            _crypto.EstablishControl(keyMaterial.Value);

            // /sess/init is served with Connection: close. Open a fresh connection for /sess/ctrl, which
            // becomes the persistent control channel. No re-probe is needed.
            _connectStep = "reopening the control connection";
            await _control.ConnectAsync(_parameters.ControlEndpoint, token).ConfigureAwait(false);

            _connectStep = "/sess/ctrl";
            SessResponse ctrlResponse = await SendControlAsync(token).ConfigureAwait(false);
            if (!ctrlResponse.IsSuccess)
            {
                return Fail($"/sess/ctrl rejected ({Describe(ctrlResponse)}).", RefusalKind(ctrlResponse));
            }

            // The /sess/ctrl response is followed, on the same TCP connection, by a persistent binary control
            // channel. The console sends HEARTBEAT_REQ every few seconds and resets the session if the client
            // stops answering (wire-confirmed).
            _ctrlKeepAlive = Task.Run(() => RunCtrlKeepAliveAsync(_sessionCts.Token));

            // Sign-in gate. Must complete before senkusha and Takion: a locked console pushes a login prompt
            // on the channel just opened and drops every Takion INIT until the passcode is submitted.
            _connectStep = "sign-in";
            SessionHandshakeResult? signIn = await EnsureSignedInAsync(cancellationToken).ConfigureAwait(false);
            if (signIn is not null)
            {
                return signIn;
            }

            // Senkusha bring-up on UDP 9297: the console requires it between /sess/ctrl and the stream, or it
            // never answers the stream's SESSION exchange. Not fatal. From here on the caller's token applies.
            // Skipped on the rendezvous route, where :9297 answers only after a prelude and the probe could
            // only time out.
            if (_parameters.ConnectionPath == HalyardConnectionPath.Local)
            {
                _connectStep = "senkusha bring-up";
                using var probeSocket = new UdpChannel();
                await RunSenkushaAsync(
                    probeSocket,
                    new IPEndPoint(_parameters.ControlEndpoint.Address, SenkushaPort),
                    cancellationToken).ConfigureAwait(false);
            }

            await SendEchoProbeAsync(cancellationToken).ConfigureAwait(false);

            _connectStep = "stream key agreement";
            TakionSessionResult streaming = await StartStreamingAsync(cancellationToken).ConfigureAwait(false);
            if (!streaming.Success)
            {
                return Fail($"Stream key agreement did not complete (Takion/SESSION): {streaming.FailureReason}");
            }

            // The console may have hung up while the stream was coming up: a failed connect, not a stream.
            if (State == SessionState.Closed)
            {
                return new SessionHandshakeResult(
                    false, EndReason ?? "The console ended the session while it was starting.", SessionFailureKind.EndedByConsole);
            }

            State = SessionState.Streaming;
            return new SessionHandshakeResult(true, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Our own deadline fired, not the caller's cancellation. Name the step.
            return Fail($"Control setup timed out after {_controlPlaneDeadline.TotalSeconds:F0}s at: {_connectStep}. "
                        + "The console did not answer. Check that no other device is streaming from it, and that "
                        + "inbound UDP is allowed for this app.");
        }
        catch (OperationCanceledException)
        {
            // The caller's cancellation propagates: reported as an ordinary failure it would be retried.
            State = SessionState.Closed;
            throw;
        }
        catch (Exception ex)
        {
            return Fail($"{_connectStep}: {ex.Message}");
        }
    }

    /// <summary>
    /// The v2 control plane, opt-in (<see cref="HalyardSessionFactory.V2HandshakeOptIn"/>). Runs the v2 HTTP
    /// control handshake (<c>/sess/init</c> → GCM establish → <c>/sess/init2</c> → <c>/sess/ctrl</c> →
    /// decrypt) and, when the control channel is an <see cref="IHalyardRpcsTransport"/>, hands off to
    /// <see cref="RunV2StreamAsync"/> for the RPCS channel and the stream. Over a channel that carries no RPCS
    /// the session fails after the handshake. A rejected session token is a permanent failure. The handshake
    /// runs on <paramref name="token"/>, the control-plane deadline, and everything after it on
    /// <paramref name="streamToken"/>, the caller's.
    /// </summary>
    private async Task<SessionHandshakeResult> RunV2ControlHandshakeAsync(
        HalyardConsolePlatform platform, CancellationToken token, CancellationToken streamToken)
    {
        HalyardV2SessionCrypto crypto = _v2Crypto!;
        HalyardPairingRecord pairing = _pairing!;

        // Arm the console's control listener as the v1 path does (LAN only).
        if (_parameters.ConnectionPath == HalyardConnectionPath.Local)
        {
            _connectStep = "probing the console's control listener (v2)";
            await HalyardControlSearch.ProbeAsync(
                _parameters.ControlEndpoint.Address.ToString(), ps5: platform == HalyardConsolePlatform.Ps5, token)
                .ConfigureAwait(false);
        }

        // K16 is the held rolled token, or the bundled K16_reg on the first (bootstrap) session after pairing.
        byte[] k16;
        try
        {
            k16 = HalyardSessionToken.ResolveK16(
                pairing.RolledToken, HalyardInteropConstants.RegistrationAuthKey() ?? ReadOnlySpan<byte>.Empty);
        }
        catch (InvalidOperationException ex)
        {
            return Fail($"v2 handshake cannot start: {ex.Message}", SessionFailureKind.Permanent);
        }

        byte[] deviceId = (_parameters.DeviceId.IsEmpty
            ? HalyardDeviceIdentity.Current().Span
            : _parameters.DeviceId.Span).ToArray();
        Version os = Environment.OSVersion.Version;
        int bitrate = _config?.InitialBitrateKbps ?? 10_000;
        byte[] verifyKey = HalyardSessionToken.Mint();

        _connectStep = "v2 control handshake (init/init2/ctrl)";
        V2ControlHandshakeResult result = await HalyardV2ControlHandshake.RunAsync(
            _control, crypto, _parameters.ControlEndpoint, HostHeader(), platform,
            pairing.RegistrationKey, pairing.Companion, k16, deviceId,
            os.Major, os.Minor, startBitrate: bitrate,
            streamingType: 0, // [X] mirrors v1's /sess/ctrl value; confirm the v2 value on hardware
            connectionPath: (int)_parameters.ConnectionPath, verifyKey: verifyKey,
            cancellationToken: token).ConfigureAwait(false);

        if (!result.Success)
        {
            return Fail(
                result.Failure ?? "v2 control handshake failed.",
                result.TokenDesync ? SessionFailureKind.Permanent : SessionFailureKind.Unknown);
        }

        // Handshake accepted. The ctrl connection stays open and carries RPCS.
        if (_control is IHalyardRpcsTransport rpcsTransport)
            return await RunV2StreamAsync(crypto, rpcsTransport, streamToken).ConfigureAwait(false);

        return Fail(
            "v2 control handshake completed: the console accepted /sess/init, /sess/init2 and /sess/ctrl. This "
            + "control transport carries no RPCS channel, so the session stops here.",
            SessionFailureKind.Permanent);
    }

    /// <summary>
    /// The v2 stream handoff: after the control handshake, runs the RPCS channel as a background loop for the
    /// session lifetime, routes the stream plane through the v2 crypto, then runs the shared stream path:
    /// senkusha, then the Takion stream key agreement and A/V.
    ///
    /// <para><c>[X]</c> on hardware: the RPCS send schedule, whether any incoming RPCS message gates the stream,
    /// and v2 sign-in (this path has no sign-in gate, so it assumes an unlocked console). The minted
    /// RP-VerifyKey is not persisted here.</para>
    /// </summary>
    private async Task<SessionHandshakeResult> RunV2StreamAsync(
        HalyardV2SessionCrypto crypto, IHalyardRpcsTransport transport, CancellationToken cancellationToken)
    {
        LogV2("control handshake accepted (init/init2/ctrl 200); bringing up the RPCS channel");

        // The persistent RPCS channel reuses the control-plane GCM keys, its counter continuing from ctrl's 0.
        var rpcsChannel = new HalyardRpcsChannel(crypto);
        var loop = new HalyardRpcsLoop(transport, rpcsChannel);
        loop.MessageReceived += message => LogV2($"RPCS recv cmd=0x{message.Cmd:X4} len={message.Payload.Length}");
        _rpcsLoop = Task.Run(() => loop.RunAsync(_sessionCts.Token));

        // Route the stream plane through the v2 crypto: its stream key schedule (X in the handshakeKey role),
        // the v2 packet offsets and the one-window-earlier GMAC rotation. The handshake already established
        // the launchSpec OFB and control material on it.
        _streamCrypto = crypto;
        _demuxer = CreateDemuxer(crypto);

        // Senkusha on the LAN, as on the v1 path; skipped on the rendezvous route.
        if (_parameters.ConnectionPath == HalyardConnectionPath.Local)
        {
            _connectStep = "senkusha bring-up (v2)";
            using var probeSocket = new UdpChannel();
            await RunSenkushaAsync(
                probeSocket, new IPEndPoint(_parameters.ControlEndpoint.Address, SenkushaPort), cancellationToken)
                .ConfigureAwait(false);
            LogV2("senkusha done");
        }

        _connectStep = "v2 stream key agreement";
        LogV2("starting the Takion stream key agreement");
        TakionSessionResult streaming = await StartStreamingAsync(cancellationToken).ConfigureAwait(false);
        LogV2($"stream key agreement result: success={streaming.Success} reason={streaming.FailureReason ?? "(none)"}");
        if (!streaming.Success)
            return Fail($"v2 stream key agreement did not complete (Takion/SESSION): {streaming.FailureReason}");

        if (State == SessionState.Closed)
        {
            LogV2($"console ended the session during bring-up: {EndReason}");
            return new SessionHandshakeResult(
                false, EndReason ?? "The console ended the v2 session while it was starting.",
                SessionFailureKind.EndedByConsole);
        }

        LogV2("v2 session reached Streaming");
        State = SessionState.Streaming;
        return new SessionHandshakeResult(true, null);
    }

    /// <summary>
    /// Diagnostic log for the opt-in v2 path, written to <c>%LOCALAPPDATA%\Ripcord\v2-session.log</c>. Step and
    /// command text only: never log keys, addresses or identifiers here. Best effort.
    /// </summary>
    private static void LogV2(string message)
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ripcord");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, "v2-session.log"),
                $"{DateTime.UtcNow:HH:mm:ss.fff} v2: {message}{Environment.NewLine}");
        }
        catch { /* diagnostic only: never affects the session */ }
    }

    /// <summary>
    /// The status, plus the console's own <c>RP-Application-Reason</c> when it gives one.
    /// </summary>
    private static string Describe(SessResponse response)
    {
        string? reason = response.Header("RP-Application-Reason");
        return reason is null
            ? $"HTTP {response.StatusCode}"
            : $"HTTP {response.StatusCode}, RP-Application-Reason {reason}";
    }

    /// <summary>
    /// The <c>Host</c> value, with the octets right-aligned in three columns as the vendor client writes them
    /// (<c>Host: 192.  0.  2.104:9295</c>, shown with a documentation address): a <c>%3d.%3d.%3d.%3d</c>
    /// format. A LAN console also accepts the unpadded form. An address that is not IPv4 is written unpadded.
    /// </summary>
    private string HostHeader()
    {
        IPEndPoint endpoint = _parameters.ControlEndpoint;
        if (endpoint.Address.AddressFamily != AddressFamily.InterNetwork)
        {
            return endpoint.ToString();
        }

        byte[] octets = endpoint.Address.GetAddressBytes();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{octets[0],3}.{octets[1],3}.{octets[2],3}.{octets[3],3}:{endpoint.Port}");
    }

    private Task<SessResponse> SendInitAsync(byte[]? registrationKey, CancellationToken cancellationToken)
    {
        // v1 /sess/init (wire-confirmed): HTTP/1.1 with only the registkey and version headers, answered with
        // the RP-Nonce for the control KDF. RP-Registkey is the hex of the stored registration-key bytes
        // (the 8 bytes "1a2b3c4d" go out as "3161326233633464"). RP-SupportCmd and RP-Feature are in the
        // response, not the request. RP-Pubkey and RP-Hmac belong to the v2 control plane (HalyardV2Requests).
        HalyardConsolePlatform platform = _pairing?.Platform ?? HalyardConsolePlatform.Ps5;
        string registKey = registrationKey is null ? string.Empty : Convert.ToHexString(registrationKey).ToLowerInvariant();
        var request = new SessRequest(SessHttpMethod.Get, SessProtocol.PathFor(platform, "init"), "HTTP/1.1")
            .Header("Host", HostHeader())
            .Header("User-Agent", "remoteplay Windows")
            .Header("Connection", "close")

            // Do not add Content-Length here: SessRequest.Serialize writes it, and the console answers a
            // duplicate Content-Length with 403.
            .Header(SessProtocol.HeaderRegistKey, registKey)

            // "Rp-Version" on init, as the vendor client sends it; "RP-Version" on /sess/ctrl.
            .Header("Rp-Version", SessProtocol.VersionFor(platform));

        return _control.SendRequestAsync(request, cancellationToken);
    }

    private Task<SessResponse> SendControlAsync(CancellationToken cancellationToken)
    {
        HalyardConsolePlatform platform = _pairing?.Platform ?? HalyardConsolePlatform.Ps5;
        var request = new SessRequest(SessHttpMethod.Get, SessProtocol.PathFor(platform, "ctrl"))
            .Header("Host", HostHeader())
            .Header("User-Agent", "remoteplay Windows")
            .Header("Connection", "keep-alive")
            // Fixed plaintext fields the console requires alongside the encrypted ones (wire-confirmed).
            .Header(SessProtocol.HeaderVersion, SessProtocol.VersionFor(platform))
            .Header(SessProtocol.HeaderControllerType, "0")
            .Header(SessProtocol.HeaderClientType, "11")
            .Header(
                SessProtocol.HeaderConPath,
                ((int)_parameters.ConnectionPath).ToString(CultureInfo.InvariantCulture))
            .Header(SessProtocol.HeaderPadProcNo, "2")
            .Header(SessProtocol.HeaderSupportCmd, "060000");

        // With the control key established, /sess/ctrl carries the encrypted RP-Auth/RP-Did/RP-OSType/
        // RP-StartBitrate/RP-StreamingType fields (spec §2.1). Without it, or without a pairing record, the
        // request goes out with the plaintext fields only and the console rejects it.
        if (_crypto.IsControlEstablished && _pairing is not null)
        {
            Version os = Environment.OSVersion.Version;
            int bitrate = _config?.InitialBitrateKbps ?? 10_000;
            // The injected device id, or this machine's own.
            ReadOnlySpan<byte> deviceId = _parameters.DeviceId.IsEmpty
                ? HalyardDeviceIdentity.Current().Span
                : _parameters.DeviceId.Span;
            var fields = HalyardSessCtrlFields.Build(
                _crypto,
                _pairing.RegistrationKey,
                deviceId,
                os.Major, os.Minor,
                startBitrate: bitrate,
                streamingType: 0,
                platform: platform);

            foreach (var (name, value) in fields)
            {
                request.Header(name, value);
            }

            // The passcode is the next field-encrypt after these headers. A PS4 sends one fewer, so its
            // counter is 4 where a PS5's is 5. The override, if set, wins.
            _clientFieldCounter = CtrlCounterOverride ?? HalyardSessCtrlFields.LoginPinCounter(platform);
        }

        return _control.SendRequestAsync(request, cancellationToken);
    }

    /// <summary>How long to watch for a login prompt before assuming the console is unlocked. The prompt has
    /// been seen about 60 ms after /sess/ctrl.</summary>
    private static readonly TimeSpan LoginPromptWindow = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long to wait for the console's answer to a submitted passcode, and for session-ready after it.
    /// Session-ready arrives about 2.3 s after the submit on the LAN and about 5 s on the rendezvous route,
    /// where the console renegotiates the connection first; six seconds was flaky. Overridden in seconds by
    /// <c>RIPCORD_SIGNIN_TIMEOUT</c>.
    ///
    /// <para>
    /// **[X]** One run sat for twenty-five seconds with no session-ready on a console that had been locked by
    /// idling, not woken from standby. Unexplained.
    /// </para>
    /// </summary>
    private static readonly TimeSpan SignInAttemptTimeout =
        int.TryParse(Environment.GetEnvironmentVariable("RIPCORD_SIGNIN_TIMEOUT"), out int signInSeconds)
            ? TimeSpan.FromSeconds(signInSeconds)
            : TimeSpan.FromSeconds(8);

    /// <summary>Passcode attempts before giving up. Our own bound: the console tolerated at least six on one
    /// connection.</summary>
    private const int MaxSignInAttempts = 5;

    /// <summary>
    /// How long the A/V leg waits for the console's session-ready frame before opening Takion anyway.
    /// Measured gaps on the rendezvous route were 2.3–2.9 s. Expiry does not fail the session: a LAN console
    /// streams without ever sending one.
    /// </summary>
    private static readonly TimeSpan SessionReadyWindow = TimeSpan.FromSeconds(8);

    /// <summary>
    /// How long the A/V leg waits for the console's stream-ready frame after the probe. Measured gaps on the
    /// rendezvous route were 0.5–1.5 s. Expiry is not a failure.
    /// </summary>
    private static readonly TimeSpan StreamReadyWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// If the console's user is locked, completes the login before the stream is attempted; a locked console
    /// drops every Takion INIT until the passcode is accepted. Returns null to proceed, or a failure result to
    /// abort. An unlocked console sends no prompt and this returns null after the watch window.
    ///
    /// <para>Each attempt waits for whichever comes first: the console's session-ready frame, which is success
    /// outright, or its login-result frame. A result of <see cref="HalyardCtrlMessage.LoginRejected"/>
    /// re-prompts, since the console waits for another attempt on the same connection; so does an attempt the
    /// console does not answer at all. Any other result is taken as accepted: the rendezvous route goes on at
    /// once, and the LAN route waits for session-ready and fails as retryable if it does not come.</para>
    ///
    /// <para>
    /// The login result is encrypted at a fresh counter each time; the status is the single byte it decrypts
    /// to (<see cref="HalyardCtrlMessage.LoginAccepted"/>). <b>[X]</b> Only the accepted and rejected values
    /// have been seen; any other is treated as accepted.
    /// </para>
    /// </summary>
    private async Task<SessionHandshakeResult?> EnsureSignedInAsync(CancellationToken cancellationToken)
    {
        // No prompt within the window means the console is unlocked.
        if (await CompletesWithin(_loginPromptReceived.Task, LoginPromptWindow, cancellationToken).ConfigureAwait(false) is false)
        {
            return null;
        }

        if (_loginPinProvider is null)
        {
            return Fail("This console requires a login passcode, but no passcode entry is available here.", SessionFailureKind.Permanent);
        }
        if (!_crypto.IsControlEstablished)
        {
            return Fail("This console requires a login passcode, but the control-plane crypto is not established.");
        }

        // The field counter is one per-connection value. The passcode continues it past the /sess/ctrl fields
        // (first attempt 5 on a PS5, 4 on a PS4), and each retry must advance it: an IV is never reused.

        for (int attempt = 1; attempt <= MaxSignInAttempts; attempt++)
        {
            string? pin = await _loginPinProvider(attempt > 1, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(pin))
            {
                return Fail("Sign-in cancelled: no login passcode entered.", SessionFailureKind.Permanent);
            }

            // Armed before the submit: the console answers in milliseconds, and an early result would be lost.
            var verdict = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);
            _loginResult = verdict;

            byte[] plaintext = HalyardSessCtrlFields.BuildLoginPinPlaintext(pin);
            byte[] ciphertext = _crypto.EncryptControlField(_clientFieldCounter++, plaintext);
            await _control.SendCtrlMessageAsync(
                new HalyardCtrlMessage(HalyardCtrlMessage.TypeLoginSubmit, ciphertext), cancellationToken).ConfigureAwait(false);

            // Whichever comes first: session-ready is success outright; the login result is the verdict on the
            // passcode.
            Task<byte> answered = verdict.Task;
            Task ready = _sessionReady.Task;
            using (var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                Task expiry = Task.Delay(SignInAttemptTimeout, window.Token);
                Task first = await Task.WhenAny(ready, answered, expiry).ConfigureAwait(false);
                window.Cancel();

                if (ReferenceEquals(first, expiry))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    continue; // no answer at all: re-prompt
                }
            }

            if (ready.IsCompletedSuccessfully)
            {
                return null; // accepted, and the session went on
            }

            byte status = await answered.ConfigureAwait(false);
            if (status == HalyardCtrlMessage.LoginRejected)
            {
                continue; // wrong passcode: re-prompt
            }

            // Accepted. On the rendezvous route go on without session-ready: a console woken from rest sends
            // it only during the A/V leg, which waits for it there (SessionReadyWindow).
            if (_parameters.ConnectionPath != HalyardConnectionPath.Local)
            {
                return null;
            }

            // On the LAN session-ready follows the passcode. Wait for it.
            if (await CompletesWithin(_sessionReady.Task, SignInAttemptTimeout, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return Fail(
                "The console accepted the passcode but didn't start a session. It's unlocked now — "
                + "connecting again usually works.",
                SessionFailureKind.Retryable);
        }

        // Every attempt was rejected or went unanswered. The message reports both as rejections.
        return Fail($"Sign-in failed: the console rejected the passcode {MaxSignInAttempts} times.", SessionFailureKind.Permanent);
    }

    /// <summary>True if <paramref name="task"/> completes within <paramref name="timeout"/>; false on timeout.
    /// Cancellation propagates. The task's own exception is not rethrown.</summary>
    private static async Task<bool> CompletesWithin(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task delay = Task.Delay(timeout, timeoutCts.Token);
        Task winner = await Task.WhenAny(task, delay).ConfigureAwait(false);
        if (winner == delay)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        timeoutCts.Cancel(); // stop the delay timer
        return true;
    }

    /// <summary>
    /// Reads the persistent /sess/ctrl binary channel for the life of the session. Answers the console's
    /// HEARTBEAT_REQ with HEARTBEAT_REP, without which the console disconnects shortly after A/V begins. Also
    /// latches the login prompt, the login result, session-ready and stream-ready for the sign-in gate and the
    /// A/V leg; other message types are decrypted for the trace and otherwise ignored. A closed connection or
    /// a fault ends the session (<see cref="EndedByConsole"/>); cancellation ends the loop quietly.
    /// </summary>
    private async Task RunCtrlKeepAliveAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HalyardCtrlMessage? message = await _control.ReadCtrlMessageAsync(cancellationToken).ConfigureAwait(false);
                if (message is null)
                {
                    // The console closed the control connection: the session ends now.
                    EndedByConsole("The console closed the control connection.");
                    return;
                }

                byte[]? plaintext = ObserveCtrlFrame(message.Value);

                switch (message.Value.Type)
                {
                    case HalyardCtrlMessage.TypeHeartbeatReq:
                        await _control.SendCtrlMessageAsync(
                            new HalyardCtrlMessage(HalyardCtrlMessage.TypeHeartbeatRep), cancellationToken).ConfigureAwait(false);
                        break;

                    case HalyardCtrlMessage.TypeLoginPrompt:
                        // The user is locked: the console wants the passcode.
                        _loginPromptReceived.TrySetResult();
                        break;

                    case HalyardCtrlMessage.TypeLogin when plaintext is { Length: > 0 }:
                        // The verdict on the passcode is the first decrypted byte (HalyardCtrlMessage.LoginAccepted).
                        _loginResult?.TrySetResult(plaintext[0]);
                        break;

                    case HalyardCtrlMessage.TypeSessionId:
                        // Session ready.
                        _sessionReady.TrySetResult();
                        break;

                    case HalyardCtrlMessage.TypeStreamReady:
                        // The stream service is up. The rendezvous route's A/V leg waits on this.
                        _streamReady.TrySetResult();
                        break;

                }
            }
        }
        catch (OperationCanceledException)
        {
            // session shutting down
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The control channel faulted under a live session, which ends it.
            EndedByConsole($"The control connection failed: {ex.Message}", SessionEndKind.ConnectionFailed);
        }
        catch (Exception)
        {
            // Faulted during teardown: the session is already ending.
        }
    }

    /// <summary>
    /// Closes the session with the reason, once: the console ended it, or its control connection did. A
    /// session already closed keeps its reason.
    /// </summary>
    private void EndedByConsole(string reason, SessionEndKind kind = SessionEndKind.EndedByConsole)
    {
        if (State == SessionState.Closed)
        {
            return;
        }

        EndReason = reason;
        EndKind = kind;
        State = SessionState.Closed;
    }

    /// <summary>
    /// The counter the console's next payload-carrying control frame is encrypted at.
    ///
    /// <para>
    /// The control-field cipher's counter is per-connection and shared across the whole direction: the
    /// console's <c>/sess/ctrl</c> response spends 0, and every payload-carrying frame after it takes the next
    /// one. Heartbeats carry no payload and spend nothing. Confirmed: the session-id frame decrypts at counter
    /// 2, and only there, to a length-prefixed <c>"InvalidSessionId"</c>.
    /// </para>
    /// </summary>
    private ulong _consoleFieldCounter = 1;

    /// <summary>A counter override for experiments (<c>RIPCORD_CTRL_COUNTER</c>). Wins over the family default.</summary>
    private static readonly ulong? CtrlCounterOverride =
        ulong.TryParse(Environment.GetEnvironmentVariable("RIPCORD_CTRL_COUNTER"), out ulong start)
            ? start
            : null;

    /// <summary>
    /// The counter our next payload-carrying control frame is encrypted at. Our own direction counts from 0
    /// too, and a PS5's five <c>/sess/ctrl</c> request fields spend 0–4, so its login passcode is at 5.
    ///
    /// <para>
    /// Starts at the PS5 value and is set to the family default when <c>/sess/ctrl</c> is built (a PS4 spends
    /// one fewer header, so its passcode is at 4). The override, if present, wins over both.
    /// </para>
    /// </summary>
    private ulong _clientFieldCounter = CtrlCounterOverride ?? HalyardSessCtrlFields.CounterLoginPin;

    private double Since() => (DateTimeOffset.UtcNow - _sessionOpenedAt).TotalSeconds;

    private readonly DateTimeOffset _sessionOpenedAt = DateTimeOffset.UtcNow;

    /// <summary>
    /// Decrypts a payload-carrying control frame at the console's next counter and returns the plaintext. Null
    /// for an empty payload, which spends no counter, when no control key is established, or when the decrypt
    /// throws. With <c>RIPCORD_TRACE_CTRL</c> set, every frame is also dumped to stderr, plaintext included.
    /// </summary>
    private byte[]? ObserveCtrlFrame(HalyardCtrlMessage message)
    {
        bool trace = Environment.GetEnvironmentVariable("RIPCORD_TRACE_CTRL") is not null;

        // An empty payload spends no counter but is still traced.
        if (message.Payload.Length == 0 || !_crypto.IsControlEstablished)
        {
            if (trace)
            {
                Console.Error.WriteLine($"[ctrl {Since():F1}s] type=0x{message.Type:X4} len=0");
            }

            return null;
        }

        ulong counter = _consoleFieldCounter++;
        try
        {
            byte[] plain = _crypto.DecryptControlField(counter, message.Payload.Span);
            if (trace)
            {
                var text = new string([.. plain.Select(b => b is >= 0x20 and < 0x7f ? (char)b : '.')]);
                Console.Error.WriteLine(
                    $"[ctrl {Since():F1}s] type=0x{message.Type:X4} len={message.Payload.Length} "
                    + $"counter={counter} plain={Convert.ToHexString(plain)}  {text}");
            }

            return plain;
        }
        catch (Exception ex)
        {
            if (trace)
            {
                Console.Error.WriteLine(
                    $"[ctrl] type=0x{message.Type:X4} counter={counter}: {ex.GetType().Name}");
            }

            return null;
        }
    }

    /// <summary>
    /// A diagnostic round-trip probe, off unless <c>RIPCORD_PROBE_ECHO</c> is set. <c>0x0910</c> is a 4-byte
    /// client frame the console answers with <c>0x8910</c> on both routes; an answer means our
    /// client→console control crypto is being read.
    /// </summary>
    private async Task SendEchoProbeAsync(CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("RIPCORD_PROBE_ECHO") is null
            || !_crypto.IsControlEstablished)
        {
            return;
        }

        ulong counter = _clientFieldCounter++;
        try
        {
            await _control.SendCtrlMessageAsync(
                new HalyardCtrlMessage(
                    HalyardCtrlMessage.TypeEchoProbe,
                    _crypto.EncryptControlField(counter, new byte[4])),
                cancellationToken).ConfigureAwait(false);
            Console.Error.WriteLine($"[ctrl] sent echo probe (0x0910) counter={counter}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ctrl] echo probe failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends the post-probe report, which the console answers before it declares the stream service ready.
    ///
    /// <para>
    /// Required on the rendezvous route, confirmed on hardware: without it the console never sends
    /// stream-ready and answers the <c>SESSION_REQUEST</c> with no key at all. The frame is four
    /// <c>uint32</c> big-endian in slot order, builder <c>FUN_1020c1c0</c>.
    /// </para>
    ///
    /// <para>
    /// <b>[X] which measurement belongs in which slot.</b> Sessions sending real measurements, <c>500</c> in
    /// every slot and <c>0</c> in every slot were indistinguishable. Real values are sent.
    /// </para>
    /// </summary>
    private async Task SendProbeReportAsync(CancellationToken cancellationToken)
    {
        if (!_crypto.IsControlEstablished)
        {
            return;
        }

        var slots = new uint[4];
        slots[0] = (uint)(_config?.InitialBitrateKbps ?? 10_000);
        slots[1] = (uint)(_confirmedMtu ?? LinkMetrics.MtuToDeclare(_measuredMtu));
        slots[2] = 0;
        slots[3] = (uint)Math.Round(Math.Clamp(_measuredRttMs ?? 0, 0, 1000));

        // RIPCORD_PROBE_SLOTS=a,b,c,d overrides all four, for experiments. The slot meanings are [X].
        if (Environment.GetEnvironmentVariable("RIPCORD_PROBE_SLOTS") is { Length: > 0 } spec)
        {
            string[] parts = spec.Split(',');
            for (int i = 0; i < Math.Min(4, parts.Length); i++)
            {
                if (uint.TryParse(parts[i].Trim(), out uint value))
                {
                    slots[i] = value;
                }
            }
        }

        byte[] plaintext = new byte[16];
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(i * 4), slots[i]);
        }

        ulong counter = _clientFieldCounter++;
        try
        {
            await _control.SendCtrlMessageAsync(
                new HalyardCtrlMessage(
                    HalyardCtrlMessage.TypeProbeReport,
                    _crypto.EncryptControlField(counter, plaintext)),
                cancellationToken).ConfigureAwait(false);
            Console.Error.WriteLine(
                $"[ctrl] sent probe report (0x000d) counter={counter} slots=[{string.Join(", ", slots)}]");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ctrl] probe report failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Drains the input queue, awaiting each send so packets reach the wire in sequence order. A send failure
    /// is swallowed per packet: input is an unreliable channel, and the writer re-sends recent history.
    /// </summary>
    private async Task RunInputSendLoopAsync(CancellationToken cancellationToken)
    {
        ChannelReader<byte[]>? reader = _inputQueue?.Reader;
        if (reader is null)
        {
            return;
        }

        try
        {
            await foreach (byte[] packet in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    HalyardTakionStream? stream = _takionStream;
                    if (stream is not null)
                    {
                        await stream.SendAsync(packet, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    // Single-packet send failure; keep draining.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // session shutting down
        }
    }

    private async Task<HalyardPairingRecord?> LoadPairingAsync(CancellationToken cancellationToken)
    {
        byte[]? blob = await _credentials.LoadAsync(_parameters.ConsoleId, cancellationToken).ConfigureAwait(false);
        if (blob is null)
        {
            return null;
        }

        // A legacy blob (a bare registration key with no companion) is still accepted.
        return HalyardPairingRecord.TryDeserialize(blob, out HalyardPairingRecord? record)
            ? record
            : new HalyardPairingRecord(blob, Companion: [], KeyType: 0);
    }

    /// <summary>The senkusha bring-up port (UDP), one above the A/V stream port (wire-confirmed 9297).</summary>
    private const int SenkushaPort = 9297;

    // Takion handshake retransmit, matched to the vendor on a lossy link: each handshake chunk is resent on
    // a fixed ~300 ms timer (no backoff) for ~100 tries. A slower, shorter schedule (2 s × 3) failed under
    // packet loss.
    private static readonly TimeSpan HandshakeRetransmitInterval = TimeSpan.FromMilliseconds(300);

    // StreamBringUpTimeout is the real outer bound on the stream handshake.
    private const int StreamHandshakeAttempts = 100; // × ~300 ms ≈ 30 s per phase

    // Kept inside senkusha's 8 s budget.
    private const int SenkushaHandshakeAttempts = 20; // × ~300 ms ≈ 6 s

    // Whole stream bring-up (handshake + SESSION exchange). Longer than the ~30 s handshake budget above.
    private static readonly TimeSpan StreamBringUpTimeout = TimeSpan.FromSeconds(35);

    // What the bring-up measured, for the launchSpec. Null means not measured.
    private double? _measuredRttMs;
    private int? _measuredMtu;

    // Set only when the senkusha probe verified the path in both directions.
    private int? _confirmedMtu;

    /// <summary>
    /// Runs the senkusha bring-up on a Takion association to :9297 before the stream. Best effort: a timeout
    /// or error is swallowed and the stream attempt proceeds.
    ///
    /// <para>
    /// The caller supplies the transport. A LAN console is probed on a socket of its own; on the rendezvous
    /// route the only socket :9297 answers is the negotiated A/V one, after its prelude. The vendor client
    /// runs the probe as a first Takion association on that socket, tears it down, and opens a second for the
    /// stream.
    /// </para>
    /// </summary>
    private async Task RunSenkushaAsync(
        UdpChannel socket, IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        await using var senkusha = new HalyardSenkusha(socket, endpoint);
        using var senkushaCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        senkushaCts.CancelAfter(TimeSpan.FromSeconds(8));
        // The MTU of the interface that routes to the console.
        _measuredMtu = LinkMetrics.InterfaceMtuTowards(endpoint.Address);

        try
        {
            // The probe is handed the interface-derived estimate and either confirms it or does not.
            int candidateMtu = LinkMetrics.MtuToDeclare(_measuredMtu);

            SenkushaResult result = await senkusha
                .RunAsync(HandshakeRetransmitInterval, SenkushaHandshakeAttempts, candidateMtu, senkushaCts.Token)
                .ConfigureAwait(false);

            if (result.Succeeded)
            {
                _measuredRttMs = result.RoundTripTimeMs;

                // Only a confirmed value replaces the estimate.
                if (result.ConfirmedMtu is int confirmed)
                {
                    _confirmedMtu = confirmed;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Senkusha timed out. Not fatal.
        }
        catch (Exception)
        {
            // Not fatal: the stream attempt continues.
        }
    }

    private async Task<TakionSessionResult> StartStreamingAsync(CancellationToken cancellationToken)
    {
        // The stream rides Takion over a dedicated UDP socket to the negotiated stream port. On the LAN the
        // socket gets a large receive buffer: the A/V stream is bursty, and the default (~64 KB) drops
        // datagrams on a brief receive-loop stall.
        // On the account route the A/V leg is a second negotiated connection: the console offers it
        // separately, it is reached on 9297, and it opens with the same 88-byte prelude the control
        // association uses before any Takion byte flows. The caller supplies that socket and endpoint.
        IPEndPoint streamEndpoint;
        if (_streamTransportFactory is not null)
        {
            HalyardStreamTransport prepared =
                await _streamTransportFactory(cancellationToken).ConfigureAwait(false);
            _streamSocket = prepared.Socket;
            streamEndpoint = prepared.Endpoint;

            // On this route the console serves Takion on the A/V leg only after it has sent session-ready on
            // the control plane, two to three seconds after the prelude. An INIT sent earlier goes unanswered.
            _connectStep = "waiting for the console's session-ready";
            await CompletesWithin(_sessionReady.Task, SessionReadyWindow, cancellationToken).ConfigureAwait(false);

            // The probe runs here, on the one socket :9297 answers. Without it the console answers the Takion
            // handshake but returns a SESSION_REPLY carrying no public key.
            _connectStep = "senkusha bring-up";
            await RunSenkushaAsync(_streamSocket, streamEndpoint, cancellationToken).ConfigureAwait(false);

            await SendProbeReportAsync(cancellationToken).ConfigureAwait(false);

            // The vendor client opens the stream association only after stream-ready, a second or two after
            // the probe. Not fatal on expiry: the SESSION_REPLY that follows is the better diagnosis.
            _connectStep = "waiting for the console's stream-ready";
            if (!await CompletesWithin(_streamReady.Task, StreamReadyWindow, cancellationToken).ConfigureAwait(false))
            {
                _connectStep = "stream-ready never arrived; opening the stream association anyway";
            }
        }
        else
        {
            _streamSocket = new UdpChannel(receiveBufferBytes: 4 * 1024 * 1024);
            streamEndpoint = _parameters.StreamEndpoint;
        }

        _takionStream = new HalyardTakionStream(_streamSocket, streamEndpoint, _streamCrypto, _demuxer);
        _takionStream.PacketStatsSampled += OnPacketStatsSampled;
        _takionStream.ConsoleDisconnected += reason => EndedByConsole(
            string.IsNullOrWhiteSpace(reason)
                ? "The console ended the session."
                : $"The console ended the session: {reason}");

        // Controller input goes up the same socket, sealed by the stream crypto, through the ordered queue.
        var writer = new HalyardInputPacketWriter(_streamCrypto);
        _inputQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(InputQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
        _inputSendLoop = Task.Run(() => RunInputSendLoopAsync(_sessionCts.Token));
        _inputSink = new HalyardSessionInputSink(writer, packet => _inputQueue.Writer.TryWrite(packet));

        var request = BuildSessionRequest();

        // Bound the whole stream bring-up: the negotiator waits on the reply with no deadline of its own.
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        streamCts.CancelAfter(StreamBringUpTimeout);
        try
        {
            return await _takionStream
                .StartAsync(request, HandshakeRetransmitInterval, StreamHandshakeAttempts, streamCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TakionSessionResult.Fail(
                $"stream bring-up did not complete within {StreamBringUpTimeout.TotalSeconds:F0}s (no COOKIE_ACK/SESSION_REPLY under loss)");
        }
        catch (TimeoutException)
        {
            return TakionSessionResult.Fail("Takion handshake: no INIT_ACK from the console (stream service not listening — is a user logged in?)");
        }
    }

    /// <summary>
    /// Assembles the SESSION_REQUEST inputs. From a wire-parsed SESSION_REQUEST: <c>sessionKey</c> is the
    /// literal "InvalidSessionId", <c>encryptedKey</c> is unused (the negotiator fills it), and
    /// <c>clientVersion</c> is 17 (0x11) on the v1 wire. The v2 path offers the vendor's v2 version list, so the
    /// console can ack 20, and adds field 7 (<c>sessionId = "InvalidSessionId"</c>), as the vendor client does.
    /// The version actually sent is the one the console acks; the value here is the negotiator's fallback. The
    /// launchSpec (spec §4.3) carries a fresh 16-byte random handshakeKey and is out1-encrypted under the
    /// control key. The console signs its stream pubkey with <c>HMAC(handshakeKey, consolePubkey)</c>.
    /// </summary>
    private TakionSessionRequest BuildSessionRequest()
    {
        byte[] handshakeKey = RandomNumberGenerator.GetBytes(16);
        string launchSpecPlain = BuildLaunchSpecJson(handshakeKey);

        byte[] launchBytes = System.Text.Encoding.UTF8.GetBytes(launchSpecPlain);
        // out1-encrypt the launchSpec under the control key, at counter 0. Counter 0 is wire-confirmed and
        // accepted by a real PS5, although RP-Auth also uses counter 0 with the CFB field cipher. Do not
        // change it.
        //
        // Never in the clear: the handshakeKey is in this document. ControlKeyMaterial already fails the
        // connect when there is no control key; this is the second guard.
        if (!_streamCrypto.IsControlEstablished)
        {
            throw new InvalidOperationException("The launchSpec would go out unencrypted: the control key was never established.");
        }

        byte[] launchWire = _streamCrypto.CryptStreaminfo(0, launchBytes);

        // _streamCrypto is the v2 instance only after RunV2ControlHandshakeAsync.
        bool v2 = _streamCrypto is HalyardV2SessionCrypto;

        return new TakionSessionRequest(
            ClientVersion: v2 ? (uint)HalyardStreamKeySchedule.V2Version : 17u,
            SessionKey: "InvalidSessionId",
            LaunchSpecJson: Convert.ToBase64String(launchWire),
            HandshakeKey: handshakeKey,
            SessionId: v2 ? "InvalidSessionId" : null,
            OfferedVersions: v2 ? TakionSessionNegotiator.V2OfferedVersions : null);
    }

    /// <summary>
    /// Builds the launchSpec JSON. The field set and order are the vendor client's template, verbatim: the
    /// console parses the decrypted JSON and rejects an incomplete one silently, with no SESSION_REPLY. The
    /// resolution ladder, frame rate, bitrate, codec and dynamic range come from the session config. The MTU
    /// is the senkusha-confirmed value or the interface estimate, and the RTT is senkusha's measurement, 0
    /// when it made none.
    /// </summary>
    private string BuildLaunchSpecJson(byte[] handshakeKey) => BuildLaunchSpecJson(
        handshakeKey,
        _config?.Width ?? 1280,
        _config?.Height ?? 720,
        _config?.TargetFps ?? 60,
        _config?.InitialBitrateKbps ?? 10_000,
        _config?.CodecPreference ?? Ripcord.Core.Sessions.VideoCodec.H264,
        _config?.RequestedDynamicRange ?? Ripcord.Core.Sessions.DynamicRange.Sdr,
        // Resolved here: a confirmed MTU is already in declared form and must not go through MtuToDeclare
        // again.
        _confirmedMtu ?? LinkMetrics.MtuToDeclare(_measuredMtu),
        _measuredRttMs);

    /// <inheritdoc cref="BuildLaunchSpecJson(byte[])"/>
    /// <remarks><paramref name="handshakeKey"/> is a fresh 16-byte client-random value in both v1 and v2
    /// (confirmed statically, <c>FUN_9ee50</c>, and against live v2 sessions). In v2, X is this same
    /// client-random handshakeKey, carried in the launchSpec and fed to the stream crypto.</remarks>
    internal static string BuildLaunchSpecJson(
        byte[] handshakeKey,
        int w,
        int h,
        int fps,
        int bitrate,
        Ripcord.Core.Sessions.VideoCodec codec,
        Ripcord.Core.Sessions.DynamicRange dynamicRange = Ripcord.Core.Sessions.DynamicRange.Sdr,
        int? declaredMtu = null,
        double? measuredRttMs = null)
    {
        // Measured where possible, vendor defaults otherwise. declaredMtu arrives already in declared form;
        // do not convert it again.
        int mtu = declaredMtu is int value && value > 0 ? value : LinkMetrics.VendorMtu;
        int rtt = (int)Math.Round(Math.Clamp(measuredRttMs ?? 0, 0, 1000));
        // Both v1 and v2 carry a fresh client-random handshakeKey here.
        string handshakeKeyField = "\"handshakeKey\":\"" + Convert.ToBase64String(handshakeKey) + "\",";

        return "{"
            + "\"sessionId\":\"sessionId4321\","
            + "\"streamResolutions\":[" + BuildStreamResolutions(w, h, fps) + "],"
            + "\"network\":{\"bwKbpsSent\":" + bitrate + ",\"bwLoss\":0.001,\"mtu\":" + mtu + ",\"rtt\":" + rtt + ",\"ports\":[53,2053]},"
            + "\"slotId\":1,"
            + "\"appSpecification\":{\"minFps\":" + fps + ",\"minBandwidth\":0,\"extTitleId\":\"ps3\",\"version\":1,\"timeLimit\":1,\"startTimeout\":100,\"afkTimeout\":100,\"afkTimeoutDisconnect\":100},"
            + "\"konan\":{\"ps3AccessToken\":\"accessToken\",\"ps3RefreshToken\":\"refreshToken\"},"
            + "\"requestGameSpecification\":{\"model\":\"bravia_tv\",\"platform\":\"android\",\"audioChannels\":\"5.1\",\"language\":\"sp\",\"acceptButton\":\"X\",\"connectedControllers\":[\"xinput\",\"ds3\",\"ds4\"],\"yuvCoefficient\":\"bt601\",\"videoEncoderProfile\":\"hw4.1\",\"audioEncoderProfile\":\"audio1\"},"
            + "\"userProfile\":{\"onlineId\":\"psnId\",\"npId\":\"npId\",\"region\":\"US\",\"languagesUsed\":[\"en\",\"jp\"]},"
            + "\"videoCodec\":\"" + VideoCodecName(codec) + "\","
            + "\"dynamicRange\":\"" + DynamicRangeName(dynamicRange) + "\","
            + handshakeKeyField
            + AudioChannelsJson
            + "}";
    }

    /// <summary>
    /// The <c>audioChannels</c> declaration, verbatim from a vendor launchSpec. A fixed template: 48 kHz,
    /// stereo, 16-bit (<c>sampleSize</c> is bytes per sample), 480 samples per frame, so
    /// <c>maxFrameDataSize</c> 1920 = 480 x 2 x 2. Keep it as sent, <c>isSigned: false</c> included.
    /// </summary>
    internal const string AudioChannelsJson =
        "\"audioChannels\":{\"name\":\"default\",\"encoderType\":\"opus\",\"audioChannelSettings\":["
        + "{\"audioChannelType\":0,\"isSigned\":false,\"sampleRate\":48000,\"sampleSize\":2,\"channels\":2,"
        + "\"maxFrameDataSize\":1920,\"samplesPerFrame\":480,\"bitrate\":64,\"isRawPcm\":false,\"fecMode\":2}]}";

    /// <summary>
    /// The launchSpec spelling of a dynamic range. Only <c>"SDR"</c> has been seen on the wire; <c>"HDR"</c>
    /// is an inference. If the console declines a launchSpec containing it, vary the token first
    /// (<c>"HDR10"</c>, <c>"PQ"</c>).
    /// </summary>
    internal static string DynamicRangeName(Ripcord.Core.Sessions.DynamicRange range) => range switch
    {
        Ripcord.Core.Sessions.DynamicRange.Hdr => "HDR",
        _ => "SDR",
    };

    /// <summary>
    /// The launchSpec spelling of a codec, from <see cref="SessionConfig.CodecPreference"/>. The decoder must
    /// be able to honour what this asks for.
    /// </summary>
    internal static string VideoCodecName(Ripcord.Core.Sessions.VideoCodec codec) => codec switch
    {
        Ripcord.Core.Sessions.VideoCodec.Hevc => "hevc",
        _ => "avc",
    };

    /// <summary>
    /// The resolution rungs the vendor launchSpec advertises: 640x360, 960x540, 1280x720 and 1920x1080, at
    /// scores 1..4 ascending.
    /// </summary>
    internal static readonly (int Width, int Height)[] StandardLadder =
    [
        (640, 360),
        (960, 540),
        (1280, 720),
        (1920, 1080),
    ];

    /// <summary>
    /// Builds the <c>streamResolutions</c> array: every standard rung below the requested resolution, then the
    /// requested one, with ascending <c>score</c> so the requested resolution scores highest.
    /// </summary>
    internal static string BuildStreamResolutions(int width, int height, int fps)
    {
        var rungs = new List<(int Width, int Height)>();
        foreach ((int rw, int rh) in StandardLadder)
        {
            // Strictly below the request, which is appended last so it scores highest even at a custom size.
            if (rh < height)
            {
                rungs.Add((rw, rh));
            }
        }

        rungs.Add((width, height));

        var sb = new StringBuilder();
        for (int i = 0; i < rungs.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append("{\"resolution\":{\"width\":").Append(rungs[i].Width)
              .Append(",\"height\":").Append(rungs[i].Height)
              .Append("},\"maxFps\":").Append(fps)
              .Append(",\"score\":").Append(i + 1).Append('}');
        }

        return sb.ToString();
    }

    private SessionHandshakeResult Fail(string reason, SessionFailureKind kind = SessionFailureKind.Unknown)
    {
        State = SessionState.Closed;
        return new SessionHandshakeResult(false, reason, kind);
    }

    // 401 and 403 are the console's answer, not a fault. [X]: whether a console that is still waking can answer
    // 403 is unchecked.
    private static SessionFailureKind RefusalKind(SessResponse response)
        => response.StatusCode is 401 or 403 ? SessionFailureKind.Permanent : SessionFailureKind.Unknown;

    /// <summary>
    /// The control key's inputs from /sess/init's RP-Nonce and the pairing's companion, or null with the reason
    /// the session cannot go on.
    ///
    /// <para>The session must not go on without a key: /sess/ctrl would be unauthenticated, and the launchSpec
    /// with the handshakeKey inside it would go out unencrypted.</para>
    /// </summary>
    internal static HalyardControlKeyMaterial? ControlKeyMaterial(
        string? nonceHeader, byte[]? companion, HalyardConsolePlatform platform, out string? problem)
    {
        byte[] nonce = [];
        if (!string.IsNullOrEmpty(nonceHeader))
        {
            try
            {
                nonce = Convert.FromBase64String(nonceHeader);
            }
            catch (FormatException)
            {
                nonce = [];
            }
        }

        if (nonce.Length != 16)
        {
            problem = string.IsNullOrEmpty(nonceHeader)
                ? "/sess/init succeeded but carried no RP-Nonce, so the control key cannot be derived."
                : $"/sess/init carried an RP-Nonce that is not 16 bytes of base64 ({nonce.Length} decoded), so the control key cannot be derived.";
            return null;
        }

        if (companion is not { Length: 16 })
        {
            problem = "The pairing record has no 16-byte companion key, so the control key cannot be derived. Pair the console again.";
            return null;
        }

        // The version selector picks the KDF variant and context key: PS4 is mode 0, PS5 mode 1, wire-derived
        // from each console's own /sess/ctrl RP-Auth. The codec selector is the value our captures resolve
        // to; [X] the full RP-KeyType -> selector mapping is not pinned, so 2 is used for every key type.
        problem = null;
        return new HalyardControlKeyMaterial(
            nonce, companion, CodecSelector: 2, VersionSelector: platform == HalyardConsolePlatform.Ps4 ? 0 : 1);
    }

    public async ValueTask DisposeAsync()
    {
        State = SessionState.Closed;

        // A best-effort goodbye on its own short budget, sent while the connections are still up.
        using (var goodbyeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            // Rest-on-disconnect: an empty 0x0050 frame on the binary control channel is what rests the
            // console. The Takion DISCONNECT below is identical either way and does not.
            if (RestConsoleOnDisconnect)
            {
                try
                {
                    await _control.SendCtrlMessageAsync(
                        new HalyardCtrlMessage(HalyardCtrlMessage.TypeRestMode), goodbyeCts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort.
                }
            }

            // The Takion DISCONNECT the vendor sends at every session end.
            if (_takionStream is not null)
            {
                try
                {
                    await _takionStream.SendDisconnectAsync(string.Empty, goodbyeCts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort.
                }
            }
        }

        await _sessionCts.CancelAsync().ConfigureAwait(false);

        if (_ctrlKeepAlive is not null)
        {
            try { await _ctrlKeepAlive.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        if (_rpcsLoop is not null)
        {
            try { await _rpcsLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        _inputQueue?.Writer.TryComplete();
        if (_inputSendLoop is not null)
        {
            try { await _inputSendLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        if (_takionStream is not null)
        {
            _takionStream.PacketStatsSampled -= OnPacketStatsSampled;
            await _takionStream.DisposeAsync().ConfigureAwait(false);
        }

        _streamSocket?.Dispose();

        // The crypto interface is not IDisposable, but the v1 implementation holds an ephemeral ECDH key and
        // cached AES ciphers.
        (_crypto as IDisposable)?.Dispose();

        await _control.DisposeAsync().ConfigureAwait(false);
        _video.OnCompleted();
        _audio.OnCompleted();
        _stats.OnCompleted();
        _sessionCts.Dispose();
    }
}
