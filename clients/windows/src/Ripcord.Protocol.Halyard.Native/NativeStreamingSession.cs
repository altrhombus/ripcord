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
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// Phase 4's seam 3: a LAN streaming session on the Rust engine (<c>ripcord_client_*</c>), in place of the managed
/// <see cref="HalyardStreamingSession"/>. Control plane, senkusha, Takion, the stream crypto and the demuxer all run
/// in the engine; <c>SessionController</c>, bandwidth policy, media and input stay in .NET.
///
/// <para>
/// <b>One thread per session, as the ABI asks.</b> A dedicated thread calls <c>connect</c>, which blocks through the
/// whole bring-up, and then <c>pump</c> until the session ends; every callback runs on it. Everything else reaches
/// that thread through atomics: the latest pad state (<see cref="NativeInputSink"/>), a commands word
/// (<see cref="Interlocked"/>), and the passcode, asked for on the thread pool and polled. Nothing takes a lock.
/// </para>
///
/// <para>
/// <b>What it does not do yet.</b> The v2 control plane (sessions open v1, as managed does without
/// <c>RIPCORD_V2_HANDSHAKE</c>), and the account route (seam 4).
/// </para>
/// </summary>
public sealed class NativeStreamingSession : IStreamingSession
{
    /// <summary>How long disposal waits for the engine to say goodbye and end before abandoning the thread.</summary>
    internal static readonly TimeSpan GoodbyeBudget = TimeSpan.FromSeconds(5);

    /// <summary>How long one <c>pump</c> call may wait on the session's sockets.</summary>
    private const uint PumpWaitMs = 10;

    private readonly string _consoleId;
    private readonly IPAddress _address;
    private readonly IConsoleCredentialStore _credentials;
    private readonly Func<bool, CancellationToken, Task<string?>>? _loginPin;
    private readonly Action<string>? _trace;
    private readonly LoopbackPorts? _loopback;

    private readonly Subject<EncodedVideoFrame> _video = new();
    private readonly Subject<EncodedAudioFrame> _audio = new();
    private readonly Subject<SessionStatistics> _stats = new();
    private readonly NativeInputSink _input = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

    /// <param name="consoleId">Keys the credential store, as for the managed session.</param>
    /// <param name="credentials">Where the pairing record is: the same store the managed session reads.</param>
    /// <param name="loginPin">Asked for the console's login passcode; the bool says a previous one was refused.</param>
    /// <param name="trace">Given the engine's log lines (info and up) when the pairing trace is on.</param>
    public NativeStreamingSession(
        string consoleId,
        IPAddress address,
        IConsoleCredentialStore credentials,
        Func<bool, CancellationToken, Task<string?>>? loginPin = null,
        Action<string>? trace = null)
        : this(consoleId, address, credentials, loginPin, trace, loopback: null)
    {
    }

    /// <summary>For tests: a session against the engine's loopback console, on its ports, with no broadcast.</summary>
    internal NativeStreamingSession(
        string consoleId,
        IPAddress address,
        IConsoleCredentialStore credentials,
        Func<bool, CancellationToken, Task<string?>>? loginPin,
        Action<string>? trace,
        LoopbackPorts? loopback)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        _consoleId = consoleId;
        _address = address ?? throw new ArgumentNullException(nameof(address));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _loginPin = loginPin;
        _trace = trace;
        _loopback = loopback;
    }

    /// <summary>The loopback console's ports, in place of 9295-9297, and no arm broadcast.</summary>
    internal readonly record struct LoopbackPorts(ushort Control, ushort Senkusha, ushort Stream);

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

        HalyardPairingRecord? pairing = await LoadPairingAsync(cancellationToken).ConfigureAwait(false);
        if (pairing is null)
        {
            return Fail("This console isn't paired with this PC. Pair it again to connect.", SessionFailureKind.Permanent);
        }

        if (pairing.Companion.Length != 16 || pairing.RegistrationKey.Length == 0)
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
            await _ended.Task.WaitAsync(GoodbyeBudget).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The thread is a background thread and frees the client when it ends; nothing waits on it longer.
            Trace("engine: the session did not end within the goodbye budget");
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

    private async Task<HalyardPairingRecord?> LoadPairingAsync(CancellationToken cancellationToken)
    {
        byte[]? blob = await _credentials.LoadAsync(_consoleId, cancellationToken).ConfigureAwait(false);
        return blob is not null && HalyardPairingRecord.TryDeserialize(blob, out HalyardPairingRecord? record) ? record : null;
    }

    private sealed record ConnectRequest(
        HalyardPairingRecord Pairing, byte[] DeviceId, int? InterfaceMtu, SessionConfig Config);

    // ---- the session thread ----

    private unsafe void Run(ConnectRequest request)
    {
        GCHandle self = GCHandle.Alloc(this);
        RipcordClient* client = null;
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

            RipcordClientStage stage = RipcordClientStage.Idle;
            NativeMethods.ripcord_client_connect(client, &stage);
            RipcordClientResult result;
            NativeMethods.ripcord_client_result(client, &result);

            // "STREAM_READY or later": the console's first frame can land before connect returns.
            if (stage is RipcordClientStage.StreamReady or RipcordClientStage.Streaming)
            {
                streamed = true;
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
                (EndReason, EndKind) = Ending(result);
            }
            else
            {
                (string reason, SessionFailureKind kind) = Failure(result);
                Trace($"engine: connect ended at {result.stage}, {result.end_reason}");
                _handshake!.TrySetResult(new SessionHandshakeResult(false, reason, kind));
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
        HalyardPairingRecord pairing = request.Pairing;
        SessionConfig session = request.Config;
        byte[] address = _address.GetAddressBytes();

        // The engine copies the config and the callbacks (ripcord_client_new's contract), so neither outlives this.
        fixed (byte* key = pairing.RegistrationKey, device = request.DeviceId)
        {
            var config = new RipcordClientConfig
            {
                is_ps5 = pairing.Platform != HalyardConsolePlatform.Ps4,
                registration_key = key,
                registration_key_length = (nuint)pairing.RegistrationKey.Length,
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
                console_supports_gcm = pairing.SupportsGcm,
            };

            for (int i = 0; i < 4; i++)
            {
                config.console[i] = address[i];
            }

            for (int i = 0; i < 16; i++)
            {
                config.companion[i] = pairing.Companion[i];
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
            };
            RipcordEcdhBackend ecdh = PlatformEcdh.Table;
            RipcordRandom random = EngineRandom.Table;
            return NativeMethods.ripcord_client_new(&config, &callbacks, &ecdh, &random);
        }
    }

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
    internal static (string Reason, SessionFailureKind Kind) Failure(RipcordClientResult r)
    {
        string during = Doing(r.stage);
        return r.end_reason switch
        {
            RipcordClientEnd.SigninCancelled => ("Sign-in cancelled: no login passcode entered.", SessionFailureKind.Permanent),
            RipcordClientEnd.SigninRejected => ("The console refused the login passcode.", SessionFailureKind.Permanent),
            RipcordClientEnd.SigninNoSession => (
                "The console didn't start a session after sign-in. Check that a user is signed in on the console.",
                SessionFailureKind.Retryable),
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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnLog(void* user, uint level, byte* line)
    {
        // RIPCORD_LOG_DEBUG is 0; info and up go to the trace.
        if (level > 0)
        {
            Of(user).Trace("engine: " + Marshal.PtrToStringUTF8((nint)line));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStage(void* user, RipcordClientStage stage) => Of(user)._stage = stage;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnVideo(void* user, byte* data, nuint length, bool keyframe, uint ageUs)
    {
        NativeStreamingSession s = Of(user);
        int n = checked((int)length);
        if (n > s._frame.Length)
        {
            s._frame = new byte[Math.Max(n, s._frame.Length * 2)];
        }

        new ReadOnlySpan<byte>(data, n).CopyTo(s._frame);

        // Stamped when its first packet arrived, as the managed demuxer stamps a frame, so the overlay's end-to-end
        // figure means the same on both engines: the engine says how long ago that was.
        long stamp = DateTime.UtcNow.Ticks - ageUs * (TimeSpan.TicksPerMillisecond / 1000);

        // One buffer, reused: the frame is valid only during this call, the contract the managed demuxer keeps, and
        // its consumer copies what it keeps.
        s._video.OnNext(new EncodedVideoFrame(new ReadOnlyMemory<byte>(s._frame, 0, n), stamp, keyframe));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnAudio(void* user, byte* data, nuint length)
        => Of(user)._audio.OnNext(new EncodedAudioFrame(new ReadOnlySpan<byte>(data, checked((int)length)).ToArray(), DateTime.UtcNow.Ticks));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe bool OnPollInput(void* user, RipcordInputState* state) => Of(user)._input.TryRead(state);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe uint OnPollCommands(void* user) => (uint)Interlocked.Exchange(ref Of(user)._commands, 0);

    /// <summary>
    /// The passcode, asked for on the thread pool and polled: 0 while the person is still typing, 1 with the digits
    /// written, -1 to give up. A new <paramref name="retry"/> asks again.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPollPasscode(void* user, uint retry, byte* output, nuint size)
    {
        NativeStreamingSession s = Of(user);
        if (s._loginPin is not { } ask)
        {
            return -1;
        }

        if (s._pin is null || retry != s._pinRetry)
        {
            s._pinRetry = retry;
            CancellationToken token = s._lifetime.Token;
            s._pin = Task.Run(() => ask(retry > 0, token), token);
            return 0;
        }

        if (!s._pin.IsCompleted)
        {
            return 0;
        }

        if (!s._pin.IsCompletedSuccessfully || s._pin.Result is not { Length: > 0 } digits)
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
    /// One statistics window (200 ms). The engine's packet counts run from the stream's start, so the window's loss
    /// is the difference from the last; the bandwidth controller and the overlay see the same figures managed gives.
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStats(void* user, RipcordClientStats* stats)
    {
        NativeStreamingSession s = Of(user);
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
/// The native session's <see cref="IBandwidthController"/>: the .NET adaptive controller, as managed uses, plus a hand-off
/// of the power and thermal state to the engine, whose own ladder it caps. <see cref="ReportThermalPowerState"/> runs on
/// whatever thread the power monitor raises on; the session thread takes the newest state between pump calls.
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
