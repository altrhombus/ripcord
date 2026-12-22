using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Avstream;
using Ripcord.Core.Net.Udp;
using Ripcord.Core.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Streaming;

namespace Ripcord.Protocol.Halyard.Takion;

/// <summary>
/// Runs the full v1 stream over one UDP socket: the Takion connection handshake, then a single receive loop
/// that demultiplexes by base type. Control packets (base type 0x00) drive the reliable control channel; A/V
/// packets (0x02 video, 0x03 audio) go to the stream demuxer, which authenticates and decrypts them through
/// the crypto seam. The SESSION_REQUEST/REPLY exchange runs over the reliable channel to establish the stream
/// keys. The caller supplies the already-built (out1-encrypted) launchSpec and handshakeKey.
/// </summary>
public sealed class HalyardTakionStream : IAsyncDisposable
{
    private readonly UdpChannel _socket;
    private readonly IPEndPoint _console;
    private readonly IHalyardSessionCrypto _crypto;
    private readonly HalyardStreamDemuxer _demuxer;

    private TakionReliableChannel? _reliable;
    private CancellationTokenSource? _loopCts;
    private Task? _receiveLoop;
    private Task? _avProcessorLoop;
    private Task? _controlLoop;
    private Task? _lossReportLoop;

    // Bound on A/V datagrams (not frames) queued from the receive loop to the processing loop. When full, the
    // oldest is shed to stay near-live; FEC and the IDR request recover the picture. Control packets are not
    // queued: they stay inline on the receive loop, reliable and in order. Normal depth is 0. A depth at
    // capacity means the processing loop is slower than the wire and the loss the demuxer reports is ours:
    // check the per-packet crypto cost (AesGcmCore.GfMul) before the link.
    private const int AvQueueCapacity = 512;
    private Channel<byte[]>? _avQueue;

    /// <summary>
    /// Datagrams waiting in the A/V receive queue. Normally about 0; a depth near
    /// <see cref="AvQueueCapacity"/> means the processor is behind and loss is originating here, not on the wire.
    /// </summary>
    public int AvQueueDepth => _avQueue is { Reader: { CanCount: true } reader } ? reader.Count : 0;

    /// <summary>
    /// Smoothed round-trip time in milliseconds, measured from control DATA to SACK on the reliable channel;
    /// 0 until the first clean sample.
    /// </summary>
    public double RoundTripTimeMs => _reliable?.RoundTripTimeMs ?? 0;

    private long _lastConsoleActivityTicks;

    /// <summary>
    /// Milliseconds since anything at all arrived from the console, or null if nothing ever has. Not the same
    /// as "since the last video frame": a static scene stops frames while the console is healthy.
    /// </summary>
    public double? MillisecondsSinceConsoleActivity
    {
        get
        {
            long ticks = Volatile.Read(ref _lastConsoleActivityTicks);
            return ticks == 0 ? null : (DateTime.UtcNow.Ticks - ticks) / (double)TimeSpan.TicksPerMillisecond;
        }
    }

    /// <summary>Clean RTT samples folded into the estimate; 0 means the metric is not being fed.</summary>
    public long RoundTripSampleCount => _reliable?.RoundTripSampleCount ?? 0;

    // Wire throughput: bytes accumulate on the receive loop and the loss-report loop converts them to a rate.
    private long _receivedAvBytes;
    private long _lastBitrateSampleTicks;
    private int _measuredBitrateKbps;

    /// <summary>
    /// Measured incoming A/V bitrate in kbps over the last report window; 0 before the first sample. The rate
    /// on the wire, not the bitrate requested.
    /// </summary>
    public int MeasuredBitrateKbps => Volatile.Read(ref _measuredBitrateKbps);

    private int _consoleTargetKbps;

    /// <summary>
    /// The bitrate the console says it is aiming for, from its CONNECTION_QUALITY reports, in kbps; 0 before the
    /// first. The message runs console to client: the vendor client sends none, and the console ignores one sent
    /// to it. The target arrives in bits per second.
    /// </summary>
    public int ConsoleTargetBitrateKbps => Volatile.Read(ref _consoleTargetKbps);

    // Loss reports: a raw sealed Takion packet (base type 5, 15 bytes) carrying received/lost unit counts,
    // which the console's rate controller uses. Always the 15-byte form, whichever crypto is in use;
    // HalyardV2SessionCrypto.SealLossReport seals only the 23-byte form and leaves a shorter packet untouched.
    // The vendor client sends one about every 200 ms (spec §3).
    private static readonly TimeSpan LossReportInterval = TimeSpan.FromMilliseconds(200);
    private const byte LossReportType = 0x05;
    private const int LossReportSize = 15;

    /// <summary>Minimum spacing between IDR requests. One IDR recovers the whole reference chain.</summary>
    private const long IdrRequestThrottleMs = 200;
    private long _lastIdrRequestTick;

    /// <summary>
    /// Raised once per <see cref="LossReportInterval"/> with the (received, lost) A/V unit counts for that
    /// window, the same numbers reported to the console.
    /// </summary>
    public event Action<long, long>? PacketStatsSampled;

    /// <summary>
    /// Raised once when the console sends a Takion DISCONNECT, with its reason (empty when it gave none). A
    /// rejected launchSpec is announced this way. The control loop stops after it.
    /// </summary>
    public event Action<string>? ConsoleDisconnected;

    public HalyardTakionStream(UdpChannel socket, IPEndPoint console, IHalyardSessionCrypto crypto, HalyardStreamDemuxer demuxer)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _console = console ?? throw new ArgumentNullException(nameof(console));
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        _demuxer = demuxer ?? throw new ArgumentNullException(nameof(demuxer));
    }

    public bool IsStreamEstablished => _crypto.IsStreamEstablished;

    /// <summary>
    /// Runs the handshake, starts the receive loop and negotiates the stream keys. The result reports success
    /// once the stream crypto is established. Throws <see cref="TimeoutException"/> if the Takion handshake is
    /// not answered.
    /// </summary>
    public async Task<TakionSessionResult> StartAsync(
        TakionSessionRequest request,
        TimeSpan handshakeTimeout,
        int handshakeAttempts,
        CancellationToken cancellationToken)
    {
        // 1. Takion connection handshake (INIT/INIT_ACK/COOKIE_ECHO).
        var connection = new TakionAssociation(_socket, _console);
        await connection.ConnectAsync(handshakeTimeout, handshakeAttempts, cancellationToken).ConfigureAwait(false);

        // 2. Reliable control channel in fed mode: the loop below routes control packets to it.
        _reliable = new TakionReliableChannel(_socket, _console, connection.LocalTag, connection.RemoteTag);
        _reliable.StartFed();

        // 3. Receive loop, plus an A/V processing loop that drains the bounded queue (see AvQueueCapacity).
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _avQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(AvQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest, // shed oldest under overload to stay near-live
            SingleReader = true,
            SingleWriter = true,
        });
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_loopCts.Token));
        _avProcessorLoop = Task.Run(() => AvProcessorLoopAsync(_loopCts.Token));

        // 4. Stream key agreement over the reliable channel.
        var negotiator = new TakionSessionNegotiator(_reliable, _crypto);
        TakionSessionResult result = await negotiator.NegotiateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return result;
        }

        // 5. With the stream keys established, the console drops control DATA that is not GMAC-authenticated.
        //    Enable sealing before sending anything further.
        _reliable.EnableSealing(packet => _crypto.SealControlMessage(packet));

        // Loss feedback (CORRUPT_FRAME, then an IDR request) is sealed, so wire it after sealing is on.
        _demuxer.VideoLossDetected += OnVideoLossDetected;

        // 6. The console sends STREAM_INFO and does not start A/V until it is acked; otherwise it disconnects
        //    with "streaminfoack fail". Ack it, then answer the console's heartbeats.
        await AckStreamInfoAsync(cancellationToken).ConfigureAwait(false);
        _controlLoop = Task.Run(() => StreamControlLoopAsync(_loopCts.Token));
        _lossReportLoop = Task.Run(() => LossReportLoopAsync(_loopCts.Token));
        return result;
    }

    /// <summary>
    /// Converts the bytes accumulated since the previous sample into kbps, over the measured elapsed time.
    /// Called on the loss-report loop's tick.
    /// </summary>
    private void SampleMeasuredBitrate()
    {
        long bytes = Interlocked.Exchange(ref _receivedAvBytes, 0);
        long now = Stopwatch.GetTimestamp();
        long previous = _lastBitrateSampleTicks;
        _lastBitrateSampleTicks = now;

        if (previous == 0)
        {
            return; // first tick establishes the baseline only
        }

        double seconds = (now - previous) / (double)Stopwatch.Frequency;
        if (seconds <= 0)
        {
            return;
        }

        Volatile.Write(ref _measuredBitrateKbps, (int)Math.Round(bytes * 8 / seconds / 1000.0));
    }

    /// <summary>Wait for the console's STREAM_INFO and reply STREAM_INFO_ACK (channel 9, bare message).</summary>
    private async Task AckStreamInfoAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ControlMessage message = await _reliable!.ReceiveMessageAsync(cancellationToken).ConfigureAwait(false);
            if (message.Type == ControlMessage.Types.MessageType.StreamInfo)
            {
                // STREAM_INFO carries the video parameter sets per resolution, which are not in the video
                // stream. The demuxer prepends the first resolution's to each keyframe.
                var resolutions = message.StreamInfoPayload?.Resolution;
                if (resolutions is { Count: > 0 } && resolutions[0].VideoHeader is { Length: > 0 } vh)
                {
                    _demuxer.SetVideoHeader(vh.Span);
                }

                await SendStreamInfoAckAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (message.Type == ControlMessage.Types.MessageType.Heartbeat)
            {
                await ReplyToHeartbeatAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Task SendStreamInfoAckAsync(CancellationToken cancellationToken)
        => _reliable!.SendMessageAsync(
            TakionDataChunk.ChannelStreamInfo,
            new ControlMessage { Type = ControlMessage.Types.MessageType.StreamInfoAck },
            cancellationToken);

    /// <summary>
    /// Keeps the stream alive after the handshake: answers the console's heartbeats (channel 1), re-acks a
    /// resent STREAM_INFO, records the console's CONNECTION_QUALITY target, and stops on DISCONNECT.
    /// </summary>
    private async Task StreamControlLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ControlMessage message = await _reliable!.ReceiveMessageAsync(cancellationToken).ConfigureAwait(false);
                switch (message.Type)
                {
                    case ControlMessage.Types.MessageType.StreamInfo:
                        await SendStreamInfoAckAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case ControlMessage.Types.MessageType.Heartbeat:
                        // The console starts every heartbeat exchange and the client answers each one.
                        await ReplyToHeartbeatAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case ControlMessage.Types.MessageType.Disconnect:
                        ConsoleDisconnected?.Invoke(message.DisconnectPayload?.Reason ?? "");
                        return;
                    case ControlMessage.Types.MessageType.ConnectionQuality
                        when message.ConnectionQualityPayload is { HasTargetBitrate: true } quality:
                        // The console's own report, about once a second. Its target is in bits per second.
                        Volatile.Write(ref _consoleTargetKbps, (int)Math.Min(quality.TargetBitrate / 1000, int.MaxValue));
                        break;
                    default:
                        break; // bandwidth, cursor, etc.: nothing required yet
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>Demuxer loss callback: sends the feedback without awaiting it.</summary>
    private void OnVideoLossDetected(int startFrame, int endFrame)
        => _ = SendVideoLossFeedbackAsync(startFrame, endFrame);

    private async Task SendVideoLossFeedbackAsync(int startFrame, int endFrame)
    {
        CancellationToken token = _loopCts?.Token ?? CancellationToken.None;
        try
        {
            await _reliable!.SendMessageAsync(
                TakionDataChunk.ChannelSession,
                new ControlMessage
                {
                    Type = ControlMessage.Types.MessageType.CorruptFrame,
                    CorruptPayload = new CorruptFramePayload { Start = (uint)startFrame, End = (uint)endFrame },
                },
                token).ConfigureAwait(false);

            await RequestIdrAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception)
        {
            // Best effort: a feedback failure must not affect the receive path.
        }
    }

    /// <summary>
    /// Asks the console for a fresh IDR, subject to <see cref="IdrRequestThrottleMs"/>. Not awaited; for
    /// callers outside the receive loop.
    /// </summary>
    public void RequestKeyFrame() => _ = RequestIdrAsync(_loopCts?.Token ?? CancellationToken.None);

    /// <summary>
    /// Sends a CONNECTION_QUALITY message (spec type 16) with our measured round-trip time and loss and the
    /// bitrate we would like. Not awaited; a failure is swallowed.
    ///
    /// <para>
    /// <c>targetBitrate</c> goes out as the report's kbps value, unconverted. The console's own reports carry
    /// that field in bits per second, and the console ignores a report sent to it (see
    /// <see cref="ConsoleTargetBitrateKbps"/>).
    /// </para>
    /// </summary>
    public void ReportConnectionQuality(ConnectionQualityReport report)
        => _ = SendConnectionQualityAsync(report, _loopCts?.Token ?? CancellationToken.None);

    /// <summary>
    /// Sends a DISCONNECT on the session channel before teardown, as the vendor does at session end (with an
    /// empty reason). The console acts on the message (for example entering rest mode) instead of waiting out
    /// its AFK timeout. Best effort: a send failure is swallowed. Pass a token with its own short budget.
    /// </summary>
    public async Task SendDisconnectAsync(string reason, CancellationToken cancellationToken)
    {
        TakionReliableChannel? reliable = _reliable;
        if (reliable is null)
        {
            return;
        }

        try
        {
            await reliable.SendMessageAsync(
                TakionDataChunk.ChannelSession,
                new ControlMessage
                {
                    Type = ControlMessage.Types.MessageType.Disconnect,
                    DisconnectPayload = new DisconnectPayload { Reason = reason },
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort: teardown proceeds regardless.
        }
    }

    private async Task SendConnectionQualityAsync(ConnectionQualityReport report, CancellationToken cancellationToken)
    {
        TakionReliableChannel? reliable = _reliable;
        if (reliable is null)
        {
            return;
        }

        try
        {
            await reliable.SendMessageAsync(
                TakionDataChunk.ChannelSession,
                new ControlMessage
                {
                    Type = ControlMessage.Types.MessageType.ConnectionQuality,
                    ConnectionQualityPayload = new ConnectionQualityPayload
                    {
                        TargetBitrate = (uint)Math.Max(0, report.TargetBitrateKbps),
                        Rtt = report.RoundTripTimeMs,
                        LossPercent = report.LossPercent,
                    },
                },
                cancellationToken).ConfigureAwait(false);

            Interlocked.Increment(ref _connectionQualityReportsSent);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception)
        {
            // Best effort: must not affect playback.
        }
    }

    private long _connectionQualityReportsSent;

    /// <summary>How many CONNECTION_QUALITY reports have been sent.</summary>
    public long ConnectionQualityReportsSent => Interlocked.Read(ref _connectionQualityReportsSent);

    /// <summary>Sends an IDR request unless one was sent within <see cref="IdrRequestThrottleMs"/>.</summary>
    private async Task RequestIdrAsync(CancellationToken cancellationToken)
    {
        long now = Environment.TickCount64;
        if (now - _lastIdrRequestTick < IdrRequestThrottleMs || _reliable is null)
        {
            return;
        }

        _lastIdrRequestTick = now;
        try
        {
            await _reliable.SendMessageAsync(
                TakionDataChunk.ChannelSession,
                new ControlMessage { Type = ControlMessage.Types.MessageType.IdrRequest },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        catch (Exception)
        {
            // best-effort
        }
    }

    /// <summary>
    /// Every <see cref="LossReportInterval"/>, sends a sealed loss report with the received/lost unit counts
    /// since the last one. Best effort.
    /// </summary>
    private async Task LossReportLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(LossReportInterval, cancellationToken).ConfigureAwait(false);

                (long received, long lost) = _demuxer.TakePacketStats();
                SampleMeasuredBitrate();
                PacketStatsSampled?.Invoke(received, lost);
                var packet = new byte[LossReportSize];
                packet[0] = LossReportType;
                // Layout (spec §3): packet[1..2] zero [V]; received @3 (u16 BE); lost @5 (u16 BE, non-zero and
                // tracking loss in lossy sessions [W]; its exact unit is [X]); GMAC @7; keystream offset @11.
                // A 23-byte variant of the same base type also exists (sequence @1, 90 kHz timestamp @3,
                // GMAC @15, key position @19), so the size is protocol-version-specific. Only the 15-byte form
                // is built here.
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(3), (ushort)Math.Min(received, ushort.MaxValue));
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(5), (ushort)Math.Min(lost, ushort.MaxValue));

                // Caught per report, so one failed send does not end the loop.
                try
                {
                    _crypto.SealLossReport(packet);
                    await _socket.SendAsync(packet, _console, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // best-effort feedback
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private async Task ReplyToHeartbeatAsync(CancellationToken cancellationToken)
    {
        // A failed reply must not end the control loop.
        try
        {
            await _reliable!.SendMessageAsync(
                TakionDataChunk.ChannelSession,
                new ControlMessage { Type = ControlMessage.Types.MessageType.Heartbeat },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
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

                // Stamped for every accepted datagram, whatever its type: the liveness signal for the console.
                Volatile.Write(ref _lastConsoleActivityTicks, DateTime.UtcNow.Ticks);

                byte baseType = (byte)(result.Buffer[0] & 0x0f);
                if (baseType == TakionMessageHeader.BaseTypeControl)
                {
                    // Control is handled inline: reliable, in order, never dropped.
                    await _reliable!.HandlePacketAsync(result.Buffer, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Counted before queueing or shedding, so the rate is what the console sent.
                    Interlocked.Add(ref _receivedAvBytes, result.Buffer.Length);

                    // A/V (0x02 video, 0x03 audio) and other media go to the processing loop. TryWrite returns
                    // false only once the channel is completed at shutdown.
                    _avQueue!.Writer.TryWrite(result.Buffer);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>
    /// Drains the A/V queue off the receive thread: the demuxer authenticates and decrypts each datagram and
    /// reassembles frames. A bad datagram is swallowed.
    /// </summary>
    private async Task AvProcessorLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (byte[] datagram in _avQueue!.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    _demuxer.Ingest(datagram);
                }
                catch (Exception)
                {
                    // One malformed or undecryptable datagram must not end the loop.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>Send a controller-input packet up the stream socket.</summary>
    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
        => _socket.SendAsync(packet, _console, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _demuxer.VideoLossDetected -= OnVideoLossDetected;

        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync().ConfigureAwait(false);
        }

        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        // Stop the A/V processor: complete the queue so ReadAllAsync ends, then await it.
        _avQueue?.Writer.TryComplete();
        if (_avProcessorLoop is not null)
        {
            try { await _avProcessorLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        if (_controlLoop is not null)
        {
            try { await _controlLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        if (_lossReportLoop is not null)
        {
            try { await _lossReportLoop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
        }

        if (_reliable is not null)
        {
            await _reliable.DisposeAsync().ConfigureAwait(false);
        }

        _loopCts?.Dispose();
    }
}
