using System.Diagnostics;
using System.Net;
using Avstream;
using Google.Protobuf;
using Ripcord.Core.Net.Udp;

namespace Ripcord.Protocol.Halyard.Takion;

/// <summary>
/// What the senkusha bring-up learned about the link. <see cref="RoundTripTimeMs"/> is null, not 0, when
/// nothing could be measured.
/// </summary>
public sealed record SenkushaResult(bool Succeeded, double? RoundTripTimeMs, int? ConfirmedMtu = null)
{
    public static SenkushaResult Failed { get; } = new(false, null);
}

/// <summary>
/// The v1 "senkusha" bring-up: a short-lived, keyless Takion connection on the console's senkusha port
/// (UDP 9297) that the console requires between <c>/sess/ctrl</c> and the A/V stream on 9296. Skipping it
/// leaves the stream's SESSION exchange unanswered.
///
/// <para>
/// Sequence, wire-confirmed: Takion connection handshake → <c>PROTOCOL_VERSION_REQUEST{[9]}</c> (channel 0x15)
/// → keyless <c>SESSION_REQUEST</c> (empty sessionKey/launchSpec/encryptedKey, clientVersion 9; channel 0x01)
/// → <c>SESSION_REPLY</c> → <c>DISCONNECT</c>. Between the reply and the disconnect it runs the RTT (echo) and
/// MTU probes, commanded on channel 0x08. The probe sequence, packet layout and field meanings are <b>[W]</b>.
/// Probe failure is not fatal: the result then carries no confirmed MTU.
/// </para>
/// </summary>
public sealed class HalyardSenkusha : IAsyncDisposable
{
    /// <summary>The Takion/SESSION_REQUEST version senkusha negotiates (wire-confirmed: supportedVersions=[9], clientVersion=9).</summary>
    public const uint SenkushaVersion = 9;

    /// <summary>Budget for the whole echo probe.</summary>
    private static readonly TimeSpan EchoProbeBudget = TimeSpan.FromSeconds(3);

    /// <summary>Per-ping wait.</summary>
    private static readonly TimeSpan EchoReplyTimeout = TimeSpan.FromMilliseconds(80);

    /// <summary>Budget for the whole MTU probe, both directions.</summary>
    private static readonly TimeSpan MtuProbeBudget = TimeSpan.FromSeconds(3);

    /// <summary>Wait for one probe reply.</summary>
    private static readonly TimeSpan MtuReplyTimeout = TimeSpan.FromMilliseconds(600);

    /// <summary>Downstream probes requested. The vendor asks for one.</summary>
    private const uint MtuProbeCount = 1;

    private readonly UdpChannel _socket;
    private readonly IPEndPoint _console;

    // Sequence numbers of echoed pings, handed from the receive loop to the probe.
    private readonly System.Threading.Channels.Channel<byte> _echoes =
        System.Threading.Channels.Channel.CreateUnbounded<byte>();

    private long _mtuProbesReceived;

    private TakionReliableChannel? _reliable;
    private CancellationTokenSource? _loopCts;
    private Task? _receiveLoop;

    public HalyardSenkusha(UdpChannel socket, IPEndPoint console)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _console = console ?? throw new ArgumentNullException(nameof(console));
    }

    /// <summary>
    /// Runs the senkusha bring-up, timing its exchanges. The caller proceeds to the stream whatever the result.
    ///
    /// <para>
    /// The round-trip time falls back to the handshake exchanges when the echo probe yields nothing, so a
    /// non-null value does not mean the echo probe succeeded. <see cref="SenkushaResult.ConfirmedMtu"/> is null
    /// exactly when the MTU probe did not confirm. There is no bandwidth leg: none has been observed.
    /// </para>
    /// </summary>
    /// <param name="candidateMtu">
    /// The MTU to verify, normally the interface-derived estimate. The probe confirms or refutes this one size;
    /// it does not search.
    /// </param>
    public async Task<SenkushaResult> RunAsync(
        TimeSpan handshakeTimeout,
        int handshakeAttempts,
        int candidateMtu,
        CancellationToken cancellationToken)
    {
        var connection = new TakionAssociation(_socket, _console);
        await connection.ConnectAsync(handshakeTimeout, handshakeAttempts, cancellationToken).ConfigureAwait(false);

        _reliable = new TakionReliableChannel(_socket, _console, connection.LocalTag, connection.RemoteTag);
        _reliable.StartFed();

        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_loopCts.Token));

        // Protocol-version negotiation (channel 0x15).
        var protocolRequest = new ControlMessage
        {
            Type = ControlMessage.Types.MessageType.ProtocolVersionRequest,
            ProtocolVersionRequest = new ProtocolVersionRequestPayload { SupportedVersions = { SenkushaVersion } },
        };
        // Timed as an RTT sample: the console does almost no work to answer it.
        long versionSentAt = Stopwatch.GetTimestamp();
        await _reliable.SendMessageAsync(TakionDataChunk.ChannelProtocolVersion, protocolRequest, cancellationToken).ConfigureAwait(false);
        if (await ReceiveUntilAsync(ControlMessage.Types.MessageType.ProtocolVersionAck, cancellationToken).ConfigureAwait(false) is null)
        {
            return SenkushaResult.Failed;
        }

        var samples = new List<double> { Stopwatch.GetElapsedTime(versionSentAt).TotalMilliseconds };

        // Keyless SESSION_REQUEST (empty session key / launch spec / encrypted key) -> SESSION_REPLY (channel 0x01).
        // encryptedKey is present and empty (`22 00`) [W]. Assigning ByteString.Empty sets the proto2 presence
        // bit, so the field is written.
        ControlMessage big = KeylessSessionRequest();
        long requestSentAt = Stopwatch.GetTimestamp();
        await _reliable.SendMessageAsync(TakionDataChunk.ChannelSession, big, cancellationToken).ConfigureAwait(false);
        if (await ReceiveUntilAsync(ControlMessage.Types.MessageType.SessionReply, cancellationToken).ConfigureAwait(false) is null)
        {
            return SenkushaResult.Failed;
        }

        // RoundTripToDeclare takes the minimum, so this slower sample cannot inflate the result.
        samples.Add(Stopwatch.GetElapsedTime(requestSentAt).TotalMilliseconds);

        // Echo probe, after SESSION_REPLY and before DISCONNECT. Its result replaces the handshake samples.
        double? echoRtt = await RunEchoProbeAsync(cancellationToken).ConfigureAwait(false);
        if (echoRtt is double measured)
        {
            samples.Clear();
            samples.Add(measured);
        }

        // MTU probes: downstream first, then upstream. Null means the caller keeps the interface-derived estimate.
        int? confirmedMtu = await RunMtuProbeAsync(candidateMtu, cancellationToken).ConfigureAwait(false);

        // Best-effort disconnect; the console tolerates a dropped connection too.
        try
        {
            var disconnect = new ControlMessage
            {
                Type = ControlMessage.Types.MessageType.Disconnect,
                DisconnectPayload = new DisconnectPayload { Reason = "Client Disconnecting" },
            };
            await _reliable.SendMessageAsync(TakionDataChunk.ChannelSession, disconnect, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ignored: the bring-up already succeeded.
        }

        return new SenkushaResult(true, LinkMetrics.RoundTripToDeclare(samples), confirmedMtu);
    }

    /// <summary>
    /// Measures RTT with the echo probe: enable echoing, send ten pings, time each round trip, disable it.
    /// Returns null on any failure or timeout.
    /// </summary>
    private async Task<double?> RunEchoProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(EchoProbeBudget);
            CancellationToken token = probeCts.Token;

            await SendEchoCommandAsync(enabled: true, token).ConfigureAwait(false);

            var samples = new List<double>(SenkushaEchoProbe.PingCount);
            for (byte sequence = 0; sequence < SenkushaEchoProbe.PingCount; sequence++)
            {
                long microseconds = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);
                byte[] ping = SenkushaEchoProbe.Build(sequence, microseconds);

                long sentAt = Stopwatch.GetTimestamp();
                await _socket.SendAsync(ping, _console, token).ConfigureAwait(false);

                if (await WaitForEchoAsync(sequence, token).ConfigureAwait(false))
                {
                    samples.Add(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds);
                }
            }

            await SendEchoCommandAsync(enabled: false, token).ConfigureAwait(false);

            // At least half the pings must be echoed for the result to count.
            return samples.Count * 2 >= SenkushaEchoProbe.PingCount
                ? LinkMetrics.RoundTripToDeclare(samples)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Await the echo of one specific ping, ignoring any that arrive out of order.</summary>
    private async Task<bool> WaitForEchoAsync(byte sequence, CancellationToken cancellationToken)
    {
        using var perPing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        perPing.CancelAfter(EchoReplyTimeout);

        try
        {
            while (await _echoes.Reader.WaitToReadAsync(perPing.Token).ConfigureAwait(false))
            {
                while (_echoes.Reader.TryRead(out byte echoed))
                {
                    if (echoed == sequence)
                    {
                        return true;
                    }

                    // A late echo of an earlier ping: dropped, not credited to this one.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // No echo for this ping within its window.
        }

        return false;
    }

    private Task SendEchoCommandAsync(bool enabled, CancellationToken cancellationToken)
    {
        var message = new ControlMessage
        {
            Type = ControlMessage.Types.MessageType.BandwidthProbe,
            BandwidthProbePayload = new Avstream.Bandwidth.BandwidthProbePayload
            {
                Command = Avstream.Bandwidth.BandwidthProbePayload.Types.Command.EchoCommand,
                EchoCommand = new Avstream.Bandwidth.EchoCommand { State = enabled },
            },
        };

        return _reliable!.SendMessageAsync(TakionDataChunk.ChannelBandwidth, message, cancellationToken);
    }

    /// <summary>
    /// Verifies an MTU in both directions. Returns the confirmed MTU, or null if either direction failed.
    ///
    /// <para>
    /// Downstream: we send <c>MTU_COMMAND{id, mtuReq, num}</c>, the console sends that many datagrams of that
    /// size, then replies with <c>mtuSent</c>. A datagram of the requested size arriving is the result; its
    /// contents are not examined.
    /// </para>
    ///
    /// <para>
    /// Upstream: <c>CLIENT_MTU_COMMAND{state=true}</c> puts the console in echo mode for one large packet, we
    /// send it in the echo format at the requested size, and the console returns it. Then
    /// <c>CLIENT_MTU_COMMAND{state=false}</c> closes the test. The vendor tests a smaller size upstream than
    /// downstream (1254 vs 1454).
    /// </para>
    /// </summary>
    private async Task<int?> RunMtuProbeAsync(int candidateMtu, CancellationToken cancellationToken)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(MtuProbeBudget);
            CancellationToken token = probeCts.Token;

            if (!await ProbeDownstreamMtuAsync(candidateMtu, token).ConfigureAwait(false))
            {
                return null;
            }

            // Upstream is tested at the size we will declare, not the vendor's smaller one.
            return await ProbeUpstreamMtuAsync(candidateMtu, token).ConfigureAwait(false)
                ? candidateMtu
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<bool> ProbeDownstreamMtuAsync(int mtu, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _mtuProbesReceived, 0);

        await SendProbeAsync(
            new Avstream.Bandwidth.BandwidthProbePayload
            {
                Command = Avstream.Bandwidth.BandwidthProbePayload.Types.Command.MtuCommand,
                MtuCommand = new Avstream.Bandwidth.MtuCommand
                {
                    Id = 1,
                    MtuReq = (uint)mtu,
                    Num = MtuProbeCount,
                },
            },
            cancellationToken).ConfigureAwait(false);

        // The reply reports what the console sent, not what arrived. Awaited so the exchange ends before the
        // upstream half begins.
        await ReceiveProbeReplyAsync(
            Avstream.Bandwidth.BandwidthProbePayload.Types.Command.MtuCommand, cancellationToken).ConfigureAwait(false);

        return Interlocked.Read(ref _mtuProbesReceived) > 0;
    }

    private async Task<bool> ProbeUpstreamMtuAsync(int mtu, CancellationToken cancellationToken)
    {
        int payloadLength = SenkushaEchoProbe.PayloadForMtu(mtu);
        if (payloadLength <= 0)
        {
            return false;
        }

        await SendProbeAsync(ClientMtu(id: 1, mtu, state: true), cancellationToken).ConfigureAwait(false);

        // The console is now in client-MTU mode and must be taken out of it on every exit path.
        try
        {
            await ReceiveProbeReplyAsync(
                Avstream.Bandwidth.BandwidthProbePayload.Types.Command.ClientMtuCommand, cancellationToken)
                .ConfigureAwait(false);

            // Sequence 0: a single-packet test, not a continuation of the ping run.
            long micros = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000);
            // Padded with the vendor's fill byte, not zeros: a link that compresses a zero-filled payload would
            // pass a size the path cannot carry.
            byte[] probe = SenkushaEchoProbe.Build(
                0, micros, payloadLength, SenkushaEchoProbe.MtuPaddingByte);

            await _socket.SendAsync(probe, _console, cancellationToken).ConfigureAwait(false);

            return await WaitForEchoAsync(0, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Not the caller's token: it is usually already cancelled here, and this send must still go out.
            using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                await SendProbeAsync(ClientMtu(id: 2, mtu, state: false), closeCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }
    }

    private static Avstream.Bandwidth.BandwidthProbePayload ClientMtu(uint id, int mtu, bool state)
        => new()
        {
            Command = Avstream.Bandwidth.BandwidthProbePayload.Types.Command.ClientMtuCommand,
            ClientMtuCommand = new Avstream.Bandwidth.ClientMtuCommand
            {
                Id = id,
                MtuReq = (uint)mtu,
                State = state,
                MtuDown = (uint)mtu,
            },
        };

    private Task SendProbeAsync(
        Avstream.Bandwidth.BandwidthProbePayload payload, CancellationToken cancellationToken)
        => _reliable!.SendMessageAsync(
            TakionDataChunk.ChannelBandwidth,
            new ControlMessage
            {
                Type = ControlMessage.Types.MessageType.BandwidthProbe,
                BandwidthProbePayload = payload,
            },
            cancellationToken);

    /// <summary>
    /// Awaits a BANDWIDTH_PROBE reply carrying a specific command. Every probe reply shares one message type, so
    /// the command is what tells the downstream reply from the upstream one.
    /// </summary>
    private async Task<bool> ReceiveProbeReplyAsync(
        Avstream.Bandwidth.BandwidthProbePayload.Types.Command command, CancellationToken cancellationToken)
    {
        using var perReply = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        perReply.CancelAfter(MtuReplyTimeout);

        try
        {
            while (!perReply.Token.IsCancellationRequested)
            {
                ControlMessage message = await _reliable!
                    .ReceiveMessageAsync(perReply.Token).ConfigureAwait(false);

                if (message.Type == ControlMessage.Types.MessageType.BandwidthProbe
                    && message.BandwidthProbePayload?.Command == command)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // No reply in the window. Not fatal.
        }

        return false;
    }

    private async Task<ControlMessage?> ReceiveUntilAsync(ControlMessage.Types.MessageType type, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ControlMessage message;
            try
            {
                message = await _reliable!.ReceiveMessageAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (message.Type == type)
            {
                return message;
            }
        }

        return null;
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (!result.RemoteEndPoint.Equals(_console) || result.Buffer.Length == 0)
                {
                    continue;
                }

                byte baseType = (byte)(result.Buffer[0] & 0x0f);
                if (baseType == TakionMessageHeader.BaseTypeControl)
                {
                    await _reliable!.HandlePacketAsync(result.Buffer, cancellationToken).ConfigureAwait(false);
                }
                else if (SenkushaEchoProbe.TryReadEcho(result.Buffer, out byte sequence))
                {
                    // An echoed ping, for the RTT probe.
                    _echoes.Writer.TryWrite(sequence);
                }
                else if (baseType == TakionMessageHeader.BaseTypeSenkushaMtu)
                {
                    // The console's downstream MTU probe. Only its arrival is counted.
                    Interlocked.Increment(ref _mtuProbesReceived);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }

        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        if (_reliable is not null)
        {
            await _reliable.DisposeAsync().ConfigureAwait(false);
        }

        _loopCts?.Dispose();
    }

    /// <summary>The keyless SESSION_REQUEST the bring-up sends: empty session key, launch spec and encrypted key.</summary>
    internal static ControlMessage KeylessSessionRequest() => new()
    {
        Type = ControlMessage.Types.MessageType.SessionRequest,
        SessionRequestPayload = new SessionRequestPayload
        {
            ClientVersion = SenkushaVersion,
            SessionKey = string.Empty,
            LaunchSpecJson = string.Empty,
            EncryptedKey = ByteString.Empty,
        },
    };
}
