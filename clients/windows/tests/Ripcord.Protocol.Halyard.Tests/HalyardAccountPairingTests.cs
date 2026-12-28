using System.Security.Cryptography;
using System.Threading.Channels;
using Ripcord.Cloud.Halyard;
using Ripcord.Cloud.Halyard.Rendezvous;
using Ripcord.Core.Net.WebSockets;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The account ("web"/no-PIN) pairing coordinator against scripted fakes: it generates
/// <c>data1</c>/<c>data2</c>, sends the connect command, receives the console's <c>customData1</c>, recovers
/// the exact seed, and registers with it.
/// </summary>
public sealed class HalyardAccountPairingTests
{
    [Fact]
    public async Task PairAsync_RecoversTheSeedFromCustomData1_AndRegistersWithIt()
    {
        // The "console" publishes this seed for whatever data1/data2 the coordinator sends.
        byte[] consoleSeed = RandomNumberGenerator.GetBytes(16);

        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, consoleSeed);
        var registration = new CapturingRegistration();

        HalyardAccountTransportContext? capturedContext = null;
        var pairing = new HalyardAccountPairing(
            signaling,
            context =>
            {
                capturedContext = context;
                return registration;
            },
            FakeSeedDelivery.Recover);
        var request = new HalyardAccountPairingRequest(
            ConsoleId: "console-1", ConsoleHost: "192.168.1.50", ConsoleDuid: "duid-1",
            AccountId: "acct-1", ClientDeviceId: RandomNumberGenerator.GetBytes(16),
            LocalHashedId: RandomNumberGenerator.GetBytes(20),
            LocalEndpoint: ("192.168.1.9", 51000));

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.NotNull(registration.LastRequest);
        Assert.Equal(consoleSeed, registration.LastRequest!.AccountSeed.ToArray());   // the recovered seed drove registration
        Assert.Empty(registration.LastRequest.Passcode);                               // account route, not PIN
        Assert.True(signaling.CommandSent);                                            // data1/data2 went out

        // We announce ourselves before opening a transport, and the console's own id reaches the factory.
        Assert.Equal(request.LocalHashedId.ToArray(), signaling.OfferedHashedId.ToArray());
        Assert.Equal(signaling.ConsoleHashedId, capturedContext!.ConsoleHashedId.ToArray());
        Assert.Equal(request.LocalHashedId.ToArray(), capturedContext.LocalHashedId.ToArray());

        // The negotiation is answered in full: an ack for the console's OFFER and an ACCEPT naming its stream
        // id. Stopping after our own OFFER leaves the console silent.
        //
        // The ack is posted from a background task, so wait for it instead of reading the counter.
        await signaling.ResultSent.Task.WaitAsync(cts.Token);
        Assert.Equal(1, signaling.ResultsSent);
        Assert.Equal(consoleSid, signaling.AcceptedPeerSid);
    }

    /// <summary>
    /// A PS4: woken by its own call under the account's online ID, not by a command, and messaged by the id
    /// it joined with.
    /// </summary>
    [Fact]
    public async Task PairAsync_WakesAPs4ByItsOwnCall_AndMessagesItByTheIdItJoinedWith()
    {
        byte[] consoleSeed = RandomNumberGenerator.GetBytes(16);

        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, consoleSeed) { Legacy = true };
        var registration = new CapturingRegistration();
        var pairing = new HalyardAccountPairing(signaling, _ => registration, FakeSeedDelivery.Recover);
        var request = new HalyardAccountPairingRequest(
            ConsoleId: "192.168.1.50", ConsoleHost: "192.168.1.50", ConsoleDuid: string.Empty,
            AccountId: "acct-1", ClientDeviceId: RandomNumberGenerator.GetBytes(16),
            Platform: HalyardConsolePlatform.Ps4,
            LocalHashedId: RandomNumberGenerator.GetBytes(20),
            LocalEndpoint: ("192.168.1.9", 51000),
            OnlineId: "online-1");

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(consoleSeed, registration.LastRequest!.AccountSeed.ToArray());
        Assert.False(signaling.CommandSent);
        Assert.Equal("online-1", signaling.WokenByOnlineId);

        await signaling.ResultSent.Task.WaitAsync(cts.Token);
        lock (signaling.AddressedTo)
        {
            Assert.NotEmpty(signaling.AddressedTo);
            Assert.All(signaling.AddressedTo, to => Assert.Equal("duid-ps4", to));
        }
    }

    /// <summary>The wake is addressed by the online ID; without one there is nobody to wake, and it says so.</summary>
    [Fact]
    public async Task PairAsync_RefusesToWakeAPs4_WithoutTheAccountsOnlineId()
    {
        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, RandomNumberGenerator.GetBytes(16)) { Legacy = true };
        var pairing = new HalyardAccountPairing(signaling, _ => new CapturingRegistration(), FakeSeedDelivery.Recover);
        var request = new HalyardAccountPairingRequest(
            ConsoleId: "192.168.1.50", ConsoleHost: "192.168.1.50", ConsoleDuid: string.Empty,
            AccountId: "acct-1", ClientDeviceId: RandomNumberGenerator.GetBytes(16),
            Platform: HalyardConsolePlatform.Ps4,
            LocalHashedId: RandomNumberGenerator.GetBytes(20),
            LocalEndpoint: ("192.168.1.9", 51000));

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.False(result.Succeeded);
        Assert.Contains("online ID", result.FailureReason);
        Assert.Null(signaling.WokenByOnlineId);
    }

    [Fact]
    public async Task PairAsync_TimesOutCleanly_WhenNoSeedIsPublished()
    {
        var socket = new ScriptedSocket();                       // never publishes customData1
        var signaling = new SilentSignaling();
        var registration = new CapturingRegistration();

        var pairing = new HalyardAccountPairing(signaling, _ => registration,
            FakeSeedDelivery.Recover, new HalyardAccountPairingOptions { SeedTimeout = TimeSpan.FromMilliseconds(150) });
        var request = new HalyardAccountPairingRequest("c", "h", "d", "a", RandomNumberGenerator.GetBytes(16));

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.False(result.Succeeded);
        Assert.Contains("customData1", result.FailureReason);
        Assert.Null(registration.LastRequest);                   // never reached registration
    }

    [Fact]
    public async Task PairAsync_WhenNoPublishedSeedCanBeRead_SaysSo()
    {
        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, RandomNumberGenerator.GetBytes(16));
        var registration = new CapturingRegistration();

        var pairing = new HalyardAccountPairing(signaling, _ => registration,
            (_, _, _, _) => null, new HalyardAccountPairingOptions { SeedTimeout = TimeSpan.FromMilliseconds(150) });
        var request = new HalyardAccountPairingRequest("c", "h", "d", "a", RandomNumberGenerator.GetBytes(16));

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.False(result.Succeeded);
        Assert.Contains("could be decrypted", result.FailureReason);
        Assert.Null(registration.LastRequest);
    }

    [Fact]
    public async Task PairAsync_WhenTheConsoleNeverJoins_SaysSoRatherThanBlamingTheSeed()
    {
        // A console that never joined is reported as that, not as a seed timeout. The join is only waited
        // for when LocalHashedId is set.
        var socket = new ScriptedSocket();                       // never joins, never publishes
        var signaling = new SilentSignaling();
        var registration = new CapturingRegistration();

        var pairing = new HalyardAccountPairing(
            signaling,
            _ => registration,
            FakeSeedDelivery.Recover,
            new HalyardAccountPairingOptions
            {
                OfferTimeout = TimeSpan.FromMilliseconds(150),
                SeedTimeout = TimeSpan.FromMilliseconds(150),
            });

        var request = new HalyardAccountPairingRequest(
            "c", "h", "d", "a", RandomNumberGenerator.GetBytes(16),
            LocalHashedId: RandomNumberGenerator.GetBytes(20));

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.False(result.Succeeded);
        Assert.Contains("never joined", result.FailureReason);
        Assert.Null(registration.LastRequest);
    }

    [Fact]
    public async Task PairAsync_WhenTheConsoleNeverJoins_FailsWithoutWaitingForTheSeedToo()
    {
        // The rendezvous stops at the join timeout and does not go on to wait for a seed. The seed timeout
        // here is far longer than the test's own deadline.
        var pairing = new HalyardAccountPairing(
            new SilentSignaling(),
            _ => new CapturingRegistration(),
            FakeSeedDelivery.Recover,
            new HalyardAccountPairingOptions
            {
                OfferTimeout = TimeSpan.FromMilliseconds(150),
                SeedTimeout = TimeSpan.FromMinutes(5),
            });

        var request = new HalyardAccountPairingRequest(
            "c", "h", "d", "a", RandomNumberGenerator.GetBytes(16),
            LocalHashedId: RandomNumberGenerator.GetBytes(20));

        await using var channel = new HalyardPushChannel(new ScriptedSocket());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(request, channel, Server, "token", cts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(HalyardAccountPairing.NeverJoinedReason, result.FailureReason);
    }

    [Fact]
    public async Task PairAsync_MessagesTheConsoleOnlyOnceTheSessionServiceListsIt()
    {
        // The service can lag the join the push channel reported, and an OFFER or ack sent before then gets
        // a 404 "Member not joined session.". Here the service lags the join by two reads.
        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, RandomNumberGenerator.GetBytes(16)) { ListedFromRead = 3 };
        var registration = new CapturingRegistration();
        var pairing = new HalyardAccountPairing(
            signaling, _ => registration, FakeSeedDelivery.Recover,
            new HalyardAccountPairingOptions { MembershipPollInterval = TimeSpan.FromMilliseconds(20) });

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(MessagingRequest(), channel, Server, "token", cts.Token);
        await signaling.ResultSent.Task.WaitAsync(cts.Token);

        Assert.True(result.Succeeded, result.FailureReason);
        List<string> events;
        lock (signaling.Events)
        {
            events = [.. signaling.Events];
        }

        int listed = events.IndexOf("listed");
        Assert.Equal(["read", "read", "listed"], events.Take(3));
        Assert.True(events.IndexOf("offer") > listed, string.Join(",", events));
        Assert.True(events.IndexOf("result") > listed, string.Join(",", events));
    }

    [Fact]
    public async Task PairAsync_GoesOnAnyway_WhenTheSessionServiceNeverListsTheConsole()
    {
        // The wait is bounded: if no read ever shows the console, the route messages it anyway.
        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, RandomNumberGenerator.GetBytes(16)) { ListedFromRead = 0 };
        var registration = new CapturingRegistration();
        var pairing = new HalyardAccountPairing(
            signaling, _ => registration, FakeSeedDelivery.Recover,
            new HalyardAccountPairingOptions
            {
                MembershipPollInterval = TimeSpan.FromMilliseconds(20),
                MembershipTimeout = TimeSpan.FromMilliseconds(120),
            });

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(MessagingRequest(), channel, Server, "token", cts.Token);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Contains("offer", signaling.Events);
        Assert.DoesNotContain("listed", signaling.Events);
    }

    [Fact]
    public async Task PairAsync_TakesTheConsolesFrames_WhenTheyNameOurSession()
    {
        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, RandomNumberGenerator.GetBytes(16)) { FrameSession = "session-1" };
        var pairing = new HalyardAccountPairing(signaling, _ => new CapturingRegistration(), FakeSeedDelivery.Recover);

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(MessagingRequest(), channel, Server, "token", cts.Token);

        Assert.True(result.Succeeded, result.FailureReason);
    }

    [Fact]
    public async Task PairAsync_IgnoresAConsoleThatJoinedAnotherSession()
    {
        // Frames for another session are not ours: this is a console that never joined, reported as such,
        // and nothing is sent to it.
        var socket = new ScriptedSocket();
        var signaling = new FakeSignaling(socket, RandomNumberGenerator.GetBytes(16)) { FrameSession = "the-wake-session" };
        var registration = new CapturingRegistration();
        var pairing = new HalyardAccountPairing(
            signaling, _ => registration, FakeSeedDelivery.Recover,
            new HalyardAccountPairingOptions
            {
                OfferTimeout = TimeSpan.FromMilliseconds(150),
                SeedTimeout = TimeSpan.FromMilliseconds(150),
            });

        await using var channel = new HalyardPushChannel(socket);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        HalyardRegistrationResult result = await pairing.PairAsync(MessagingRequest(), channel, Server, "token", cts.Token);

        Assert.False(result.Succeeded);
        Assert.Contains("never joined", result.FailureReason);
        Assert.Null(registration.LastRequest);
        Assert.DoesNotContain("offer", signaling.Events);
    }

    private static HalyardAccountPairingRequest MessagingRequest() => new(
        ConsoleId: "console-1", ConsoleHost: "192.168.1.50", ConsoleDuid: "duid-1",
        AccountId: "acct-1", ClientDeviceId: RandomNumberGenerator.GetBytes(16),
        LocalHashedId: RandomNumberGenerator.GetBytes(20),
        LocalEndpoint: ("192.168.1.9", 51000));

    // ---- fakes ----

    private static readonly HalyardPushServerInfo Server = new(
        "abc-pushcl.np.communication.playstation.net",
        new HalyardPushKeepAlive(10_000, 40_000, 30_000, 30_000));

    private static string CustomData1Frame(string value) =>
        "{\"version\":\"2.1\",\"method\":3001,\"dataType\":\"psn:sessionManager:sys:rps:customData1:updated\","
        + "\"to\":{\"accountId\":1,\"onlineId\":\"tester\",\"platform\":[\"REMOTE_PLAY\"]},"
        + "\"body\":{\"data\":{\"customData1\":\"" + value + "\"}}}";

    /// <summary>A WebSocket whose frames are enqueued externally (by the fake signaling, on the command).</summary>
    private sealed class ScriptedSocket : IWebSocketChannel
    {
        private readonly Channel<string> _frames = Channel.CreateUnbounded<string>();

        public void Enqueue(string frame) => _frames.Writer.TryWrite(frame);
        public void Close() => _frames.Writer.TryComplete();

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, TimeSpan keepAlive, CancellationToken ct)
            => Task.CompletedTask;

        public async Task<string?> ReceiveAsync(CancellationToken ct)
        {
            try { return await _frames.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (ChannelClosedException) { return null; }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Records the connect command, then plays the console's part: publish a customData1 made for
    /// the client's data1/data2.</summary>
    private sealed class FakeSignaling(ScriptedSocket socket, byte[] seed) : IHalyardSignalingClient
    {
        public bool CommandSent { get; private set; }

        public byte[] ConsoleHashedId { get; } = [.. Enumerable.Range(1, 20).Select(i => (byte)i)];

        public int ConsoleSid => consoleSid;

        public ReadOnlyMemory<byte> OfferedHashedId { get; private set; }

        /// <summary>The <c>sid</c> of every OFFER, in order: one per connection the session offered.</summary>
        public List<int> OfferedStreamIds { get; } = [];

        public Task<string> CreateSessionAsync(string pushContextId, CancellationToken ct)
            => Task.FromResult("session-1");

        public Task SendConnectCommandAsync(
            string consoleDuid, string accountId, string sessionId, string clientType,
            (string Data1, string Data2, string Data3) seeds, CancellationToken ct)
        {
            CommandSent = true;
            return Deliver(seeds.Data1, seeds.Data2);
        }

        /// <summary>A PS4: woken by its own call, joining as "PS4", with an id only its membership names.</summary>
        public bool Legacy { get; init; }

        public string? WokenByOnlineId { get; private set; }

        /// <summary>The console id every message was addressed to, in order.</summary>
        public List<string> AddressedTo { get; } = [];

        public Task WakeLegacyConsoleAsync(
            string onlineId, string sessionId, string clientType, (string Data1, string Data2) seeds,
            CancellationToken ct)
        {
            WokenByOnlineId = onlineId;
            return Deliver(seeds.Data1, seeds.Data2);
        }

        private string ConsoleTag => Legacy ? "PS4" : "PROSPERO";

        private string ConsoleId => Legacy ? "duid-ps4" : "duid-1";

        private Task Deliver(string seedData1, string seedData2)
        {
            // The console joins first: the client's OFFER waits on this.
            socket.Enqueue(Tag(ConsoleJoinedFrame(ConsoleTag)));
            byte[] data1 = Convert.FromBase64String(seedData1);
            byte[] data2 = Convert.FromBase64String(seedData2);
            string customData1 = FakeSeedDelivery.Publish(data1, data2, seed);
            socket.Enqueue(Tag(CustomData1Frame(customData1)));

            // Then its OFFER, which carries where to register and the id that names the console.
            socket.Enqueue(Tag(OfferFrame(ConsoleHashedId, ConsoleSid)));
            socket.Close();   // let the push loop end after delivering both
            return Task.CompletedTask;
        }

        public Task SendOfferAsync(
            string sessionId, string accountId, string consoleDuid,
            IReadOnlyList<HalyardCandidate> candidates, CancellationToken ct,
            ReadOnlyMemory<byte> localHashedId = default, int reqId = 1, int sid = 1)
        {
            OfferedHashedId = localHashedId;
            OfferedStreamIds.Add(sid);
            lock (AddressedTo) { AddressedTo.Add(consoleDuid); }
            Record("offer");
            return Task.CompletedTask;
        }

        /// <summary>
        /// The session the console's frames name (<c>body.data.sessionId</c>), or null for none.
        /// </summary>
        public string? FrameSession { get; init; }

        private string Tag(string frame)
        {
            if (FrameSession is null)
            {
                return frame;
            }

            int at = frame.IndexOf("\"data\":{", StringComparison.Ordinal) + "\"data\":{".Length;
            return frame[..at] + "\"sessionId\":\"" + FrameSession + "\"," + frame[at..];
        }

        /// <summary>
        /// The session read that lists the console first: 1 lists it at once, a larger number makes the service
        /// lag the console's join, and 0 never lists it.
        /// </summary>
        public int ListedFromRead { get; init; } = 1;

        private int _reads;

        /// <summary>What the coordinator did, in order: "read", "listed", "offer", "result".</summary>
        public List<string> Events { get; } = [];

        private void Record(string what)
        {
            lock (Events)
            {
                Events.Add(what);
            }
        }

        public Task<IReadOnlyList<HalyardCloudSession>> GetSessionAsync(string sessionId, CancellationToken ct)
        {
            int read = Interlocked.Increment(ref _reads);
            bool listed = ListedFromRead > 0 && read >= ListedFromRead;
            Record(listed ? "listed" : "read");

            HalyardSessionMember us = new("acct-1", "REMOTE_PLAY", "me");
            HalyardSessionMember console = new("acct-1", ConsoleTag, ConsoleId);
            return Task.FromResult<IReadOnlyList<HalyardCloudSession>>(
                [new HalyardCloudSession(sessionId, listed ? [us, console] : [us])]);
        }


        private int _resultsSent;

        public int ResultsSent => Volatile.Read(ref _resultsSent);

        /// <summary>
        /// Completes on the first RESULT. The coordinator acks from a fire-and-forget task, so await this
        /// before asserting on <see cref="ResultsSent"/>.
        /// </summary>
        public TaskCompletionSource ResultSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int AcceptedPeerSid { get; private set; } = -1;

        public Task SendResultAsync(
            string sessionId, string accountId, string consoleDuid, int reqId, CancellationToken ct)
        {
            Interlocked.Increment(ref _resultsSent);
            lock (AddressedTo) { AddressedTo.Add(consoleDuid); }
            Record("result");
            ResultSent.TrySetResult();
            return Task.CompletedTask;
        }

        public Task SendAcceptAsync(
            string sessionId, string accountId, string consoleDuid, int reqId, int sid, int peerSid,
            HalyardCandidate consoleCandidate, string localAddress, int localPort, CancellationToken ct)
        {
            AcceptedPeerSid = peerSid;
            lock (AddressedTo) { AddressedTo.Add(consoleDuid); }
            return Task.CompletedTask;
        }

        public Task LeaveSessionAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>The members:created the console's join arrives as.</summary>
    private static string ConsoleJoinedFrame(string platform = "PROSPERO")
        => "{\"dataType\":\"psn:sessionManager:sys:rps:members:created\",\"body\":{\"data\":{"
           + "\"members\":[{\"platform\":\"" + platform + "\"}]}}}";

    private const int consoleSid = 24043;

    /// <summary>
    /// A console OFFER as it arrives on the push channel, carrying the id the console will name itself by in
    /// the control prelude and one LOCAL candidate to reach it on.
    /// </summary>
    private static string OfferFrame(byte[] consoleHashedId, int sid)
    {
        string body =
            "{\"action\":\"OFFER\",\"reqId\":1,\"error\":0,\"connRequest\":{\"sid\":" + sid + ",\"peerSid\":0,"
            + "\"skey\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"natType\":2,"
            + "\"candidate\":[{\"type\":\"LOCAL\",\"addr\":\"192.168.1.50\",\"mappedAddr\":\"0.0.0.0\","
            + "\"port\":9303,\"mappedPort\":0}],"
            + "\"localHashedId\":\"" + Convert.ToBase64String(consoleHashedId) + "\"}}";

        string payload = "ver=1.0, type=text, body=" + body;
        return "{\"dataType\":\"psn:sessionManager:sys:rps:sessionMessage:created\",\"body\":{\"data\":{"
               + "\"sessionMessage\":{\"channel\":\"remote_play:1\",\"payload\":"
               + System.Text.Json.JsonSerializer.Serialize(payload) + "}}}}";
    }

    /// <summary>Creates a session and sends the command but never publishes a seed.</summary>
    private sealed class SilentSignaling : IHalyardSignalingClient
    {
        public Task<string> CreateSessionAsync(string pushContextId, CancellationToken ct) => Task.FromResult("s");
        public Task SendConnectCommandAsync(string a, string b, string c, string d, (string, string, string) e, CancellationToken ct) => Task.CompletedTask;
        public Task SendOfferAsync(string a, string b, string c, IReadOnlyList<HalyardCandidate> d, CancellationToken ct, ReadOnlyMemory<byte> localHashedId = default, int reqId = 1, int sid = 1) => Task.CompletedTask;
        public Task SendResultAsync(string a, string b, string c, int reqId, CancellationToken ct) => Task.CompletedTask;
        public Task SendAcceptAsync(string a, string b, string c, int reqId, int sid, int peerSid, HalyardCandidate cand, string addr, int port, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<HalyardCloudSession>> GetSessionAsync(string sessionId, CancellationToken ct) => Task.FromResult<IReadOnlyList<HalyardCloudSession>>([]);
        public Task LeaveSessionAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class CapturingRegistration : IHalyardRegistration
    {
        public HalyardRegistrationRequest? LastRequest { get; private set; }

        public Task<HalyardRegistrationResult> RegisterAsync(HalyardRegistrationRequest request, CancellationToken ct)
        {
            LastRequest = request;
            var record = new HalyardPairingRecord([1, 2, 3, 4], [], 2);
            return Task.FromResult(new HalyardRegistrationResult(true, null, record));
        }
    }

    /// <summary>
    /// A stand-in for the seed delivery, with no cipher: the published text names the data1/data2 it was made
    /// for, and the recovery returns the seed only when handed that same pair. The real recovery is the
    /// engine's, tested against its vectors in the native suite.
    /// </summary>
    private static class FakeSeedDelivery
    {
        public static string Publish(byte[] data1, byte[] data2, byte[] seed)
            => string.Join('.', Convert.ToHexString(data1), Convert.ToHexString(data2), Convert.ToHexString(seed));

        public static byte[]? Recover(HalyardConsolePlatform platform, byte[] data1, byte[] data2, string customData1)
        {
            string[] parts = customData1.Split('.');
            return parts.Length == 3
                && parts[0] == Convert.ToHexString(data1)
                && parts[1] == Convert.ToHexString(data2)
                    ? Convert.FromHexString(parts[2])
                    : null;
        }
    }
}
