using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Avstream;
using Google.Protobuf;
using Ripcord.Core.Net.Udp;

namespace Ripcord.Protocol.Halyard.Takion;

/// <summary>
/// Reliable control-message delivery over an established Takion connection (spec §8), using the handshake's
/// verification tags and initial sequence numbers:
/// <list type="bullet">
///   <item><description><b>Send</b>: serialize a <c>ControlMessage</c>, fragment it across DATA chunks
///   (ending bit on the last), assign consecutive TSNs starting at the local tag, transmit, and hold each
///   for retransmission until it is SACKed.</description></item>
///   <item><description><b>Receive</b>: accept in-order DATA, cumulative-SACK it and reassemble fragments
///   into whole messages; drop and re-SACK out-of-order DATA (§8.2).</description></item>
/// </list>
/// The caller reads delivered messages via <see cref="ReceiveMessageAsync"/>.
/// </summary>
public sealed class TakionReliableChannel : IAsyncDisposable
{
    private const int MaxPayloadPerChunk = 1000; // leaves room under a 1400-byte MTU for headers

    private readonly UdpChannel _channel;
    private readonly IPEndPoint _remote;
    private readonly uint _localTag;
    private readonly uint _remoteTag;
    private readonly TimeSpan _retransmitInterval;

    private readonly TakionMessageReassembler _reassembler = new();
    private readonly Channel<ControlMessage> _inbound = System.Threading.Channels.Channel.CreateUnbounded<ControlMessage>();
    private readonly Lock _gate = new();
    private readonly SortedDictionary<uint, byte[]> _unacked = [];

    // RTT estimation: a send timestamp per outstanding TSN. A retransmitted TSN is not sampled (Karn's
    // algorithm).
    private readonly Dictionary<uint, long> _sendTimestamps = [];
    private readonly HashSet<uint> _retransmitted = [];
    private double _smoothedRttMs;
    private long _rttSampleCount;

    private Action<byte[]>? _sealer; // seals outgoing control DATA (GMAC) once the stream keys are established
    private uint _nextSendTsn;   // next TSN to assign to an outgoing DATA chunk
    private uint _expectedRecvTsn; // next in-order TSN we expect from the peer
    private bool _haveExpected;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private Task? _retransmitLoop;

    public TakionReliableChannel(UdpChannel channel, IPEndPoint remote, uint localTag, uint remoteTag, TimeSpan? retransmitInterval = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        _localTag = localTag;
        _remoteTag = remoteTag;
        _nextSendTsn = localTag;      // the local initial TSN == the local verification tag
        _retransmitInterval = retransmitInterval ?? TimeSpan.FromMilliseconds(300);
    }

    /// <summary>
    /// Starts the receive and retransmit loops, for a channel that has the socket to itself. Call once, after
    /// the handshake is established.
    /// </summary>
    public void Start()
    {
        _cts = new CancellationTokenSource();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _retransmitLoop = Task.Run(() => RetransmitLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Starts only the retransmit loop. The caller owns the socket and feeds control packets via
    /// <see cref="HandlePacketAsync"/>.
    /// </summary>
    public void StartFed()
    {
        _cts = new CancellationTokenSource();
        _retransmitLoop = Task.Run(() => RetransmitLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Processes one control packet (a SACK or a DATA chunk) received by the caller's loop. Never throws for a
    /// bad packet; it is counted in <see cref="DroppedPacketCount"/>.
    /// </summary>
    public async Task HandlePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        try
        {
            // Our association only: the console echoes our tag in every packet. Inbound control DATA is not
            // authenticated, so this check is what keeps other senders out of the reassembler.
            if (!TakionMessageHeader.TryParse(packet.Span, out var header) || header.VerificationTag != _localTag)
            {
                Interlocked.Increment(ref _droppedPackets);
                return;
            }

            if (TakionSackChunk.TryParse(packet.Span, out var sack))
            {
                HandleSack(sack.CumulativeTsnAck);
                return;
            }

            if (TakionDataChunk.TryParse(packet, out var data))
            {
                await HandleDataAsync(data, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Interlocked.Increment(ref _droppedPackets);
        }
    }

    private long _droppedPackets;

    /// <summary>
    /// Control packets dropped: not our association, or one that failed while being handled.
    /// </summary>
    public long DroppedPacketCount => Interlocked.Read(ref _droppedPackets);

    /// <summary>DATA chunks awaiting acknowledgement.</summary>
    public int UnackedCount { get { lock (_gate) return _unacked.Count; } }

    /// <summary>
    /// Smoothed round-trip time in milliseconds, from control DATA to SACK; 0 before the first clean sample.
    /// Sub-millisecond on a wired LAN.
    /// </summary>
    public double RoundTripTimeMs { get { lock (_gate) return _smoothedRttMs; } }

    /// <summary>
    /// Clean RTT samples folded into the estimate. Zero means <see cref="RoundTripTimeMs"/> is not yet fed.
    /// </summary>
    public long RoundTripSampleCount { get { lock (_gate) return _rttSampleCount; } }

    /// <summary>EWMA weight for a new RTT sample (RFC 6298 uses 1/8 for SRTT).</summary>
    private const double RttSmoothingAlpha = 0.125;

    /// <summary>
    /// Installs a sealer applied in place to every outgoing control packet, DATA and SACK. Call after the
    /// stream key agreement; packets sent before it (INIT, COOKIE, SESSION_REQUEST) go out unauthenticated, as
    /// the console expects.
    /// </summary>
    public void EnableSealing(Action<byte[]> sealer)
    {
        lock (_gate)
        {
            _sealer = sealer ?? throw new ArgumentNullException(nameof(sealer));
        }
    }

    /// <summary>Sends a control message reliably on <paramref name="channel"/>, fragmenting as needed.</summary>
    public async Task SendMessageAsync(ushort channel, ControlMessage message, CancellationToken cancellationToken)
    {
        byte[] body = message.ToByteArray();
        int offset = 0;
        do
        {
            int take = Math.Min(MaxPayloadPerChunk, body.Length - offset);
            bool end = offset + take >= body.Length;
            bool first = offset == 0;
            uint tsn;
            byte[] packet;
            lock (_gate)
            {
                tsn = _nextSendTsn++;
                packet = TakionDataChunk.Build(_remoteTag, tsn, channel, body.AsSpan(offset, take), endOfMessage: end, firstFragment: first);
                // Sealed once here, so a retransmit resends the identical sealed bytes.
                _sealer?.Invoke(packet);
                _unacked[tsn] = packet;
                _sendTimestamps[tsn] = Stopwatch.GetTimestamp();
            }

            await _channel.SendAsync(packet, _remote, cancellationToken).ConfigureAwait(false);
            offset += take;
        }
        while (offset < body.Length);
    }

    /// <summary>Awaits the next reassembled inbound control message.</summary>
    public ValueTask<ControlMessage> ReceiveMessageAsync(CancellationToken cancellationToken)
        => _inbound.Reader.ReadAsync(cancellationToken);

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (!result.RemoteEndPoint.Equals(_remote))
                {
                    continue;
                }

                await HandlePacketAsync(result.Buffer, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private void HandleSack(uint cumulativeTsnAck)
    {
        lock (_gate)
        {
            long now = Stopwatch.GetTimestamp();

            // Remove everything acknowledged up to and including the cumulative TSN. Every outstanding chunk
            // is compared by serial number: across a TSN wrap the dictionary's lowest key is not the oldest.
            List<uint>? acked = null;
            foreach (uint tsn in _unacked.Keys)
            {
                if (TsnLessOrEqual(tsn, cumulativeTsnAck))
                {
                    (acked ??= []).Add(tsn);
                }
            }

            foreach (uint tsn in acked ?? [])
            {
                _unacked.Remove(tsn);

                // Fold this chunk's round trip into the estimate, unless it was retransmitted (Karn).
                if (_sendTimestamps.Remove(tsn, out long sentAt) && !_retransmitted.Remove(tsn))
                {
                    double sampleMs = (now - sentAt) * 1000.0 / Stopwatch.Frequency;

                    // Seed from the first sample, then smooth. The seed test is on the count, not the value.
                    _smoothedRttMs = _rttSampleCount == 0
                        ? sampleMs
                        : ((1 - RttSmoothingAlpha) * _smoothedRttMs) + (RttSmoothingAlpha * sampleMs);
                    _rttSampleCount++;
                }
            }
        }
    }

    private async Task HandleDataAsync(TakionDataChunk.Parsed data, CancellationToken cancellationToken)
    {
        bool inOrder;
        lock (_gate)
        {
            if (!_haveExpected)
            {
                _expectedRecvTsn = data.Seq; // the peer's initial TSN
                _haveExpected = true;
            }
            inOrder = data.Seq == _expectedRecvTsn;
            if (inOrder)
            {
                _expectedRecvTsn++;
            }
        }

        if (inOrder)
        {
            byte[]? complete = _reassembler.Accept(data);

            // Deliver before sending the SACK: the TSN has already advanced, so a retransmitted copy is
            // re-acked as old and never redelivered, and a failed SACK send would otherwise lose the message.
            if (complete is not null && TryParseControlMessage(complete, out ControlMessage? message))
            {
                _inbound.Writer.TryWrite(message!);
            }

            // Cumulative-ack the highest in-order TSN received.
            await SendSackAsync(data.Seq, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Out of order: re-ack the last in-order TSN so the peer retransmits the gap.
            uint lastInOrder;
            lock (_gate) lastInOrder = _expectedRecvTsn - 1;
            await SendSackAsync(lastInOrder, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends a SACK, sealed once the stream keys are up. The console ignores an unauthenticated SACK after
    /// key agreement.
    /// </summary>
    private Task SendSackAsync(uint cumulativeTsn, CancellationToken cancellationToken)
    {
        byte[] sack = TakionSackChunk.Build(_remoteTag, cumulativeTsn);
        _sealer?.Invoke(sack);
        return _channel.SendAsync(sack, _remote, cancellationToken).AsTask();
    }

    private async Task RetransmitLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(_retransmitInterval, cancellationToken).ConfigureAwait(false);

                byte[][] toResend;
                lock (_gate)
                {
                    toResend = _unacked.Values.ToArray();

                    // Retransmitted chunks are no longer RTT samples (Karn).
                    foreach (uint tsn in _unacked.Keys)
                    {
                        _retransmitted.Add(tsn);
                    }
                }

                // Caught per packet, so one failed send does not end the loop. Still unacked, it goes again.
                foreach (byte[] packet in toResend)
                {
                    try
                    {
                        await _channel.SendAsync(packet, _remote, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private static bool TryParseControlMessage(byte[] body, out ControlMessage? message)
    {
        try
        {
            message = ControlMessage.Parser.ParseFrom(body);
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            message = null;
            return false;
        }
    }

    // Serial-number comparison (RFC 1982) so a wrapped TSN space compares correctly.
    private static bool TsnLessOrEqual(uint a, uint b) => a == b || (int)(a - b) < 0;

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        foreach (Task? loop in new[] { _receiveLoop, _retransmitLoop })
        {
            if (loop is not null)
            {
                try { await loop.ConfigureAwait(false); } catch { /* ignore shutdown races */ }
            }
        }

        _cts?.Dispose();
        _inbound.Writer.TryComplete();
    }
}
