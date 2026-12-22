using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// Seam 4's account pairing: a rendezvous client that only registers, against the engine's scripted 9303 console
/// on loopback. The cloud half (signaling, the seed's delivery) is HalyardAccountPairing's and is not run here.
/// </summary>
public class NativeAccountRegistrationTests
{
    private const string AccountId = "1234567890123456";

    [Fact]
    public async Task ItRegistersOverTheAssociationItOpened()
    {
        using var console = new ScriptedAccountConsole();
        var lines = new List<string>();
        await using NativeAccountRegistration registration = Open(lines);
        Assert.InRange(registration.LocalPort, 1, 65535);

        IHalyardRegistration register = registration.For(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId);
        await register.PrepareAsync(CancellationToken.None);
        HalyardRegistrationResult result = await register.RegisterAsync(Request(ScriptedAccountConsole.Seed), CancellationToken.None);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.NotNull(result.Record);
        Assert.Equal(HalyardConsolePlatform.Ps5, result.Record!.Platform);
        Assert.Equal(16, result.Record.Companion.Length);

        ScriptedAccountConsole.Report report = console.Read();
        Assert.Equal(1, report.RegistrationRequests);
        Assert.True(report.RegistrationFieldOk, "the console read our field under the seed's key");
        Assert.Equal(["/sess/rgst"], report.Paths);
    }

    [Fact]
    public async Task AWrongSeedIsRefusedInWords()
    {
        using var console = new ScriptedAccountConsole();
        await using NativeAccountRegistration registration = Open([]);
        IHalyardRegistration register = registration.For(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId);
        await register.PrepareAsync(CancellationToken.None);

        byte[] wrong = [.. Enumerable.Repeat((byte)0x41, 16)];
        HalyardRegistrationResult result = await register.RegisterAsync(Request(wrong), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Null(result.Record);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Fact]
    public async Task NoSeedAndABadAccountIdAreRefusedBeforeTheEngine()
    {
        using var console = new ScriptedAccountConsole();
        await using NativeAccountRegistration registration = Open([]);
        IHalyardRegistration register = registration.For(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId);

        HalyardRegistrationResult noSeed = await register.RegisterAsync(Request(ReadOnlyMemory<byte>.Empty), CancellationToken.None);
        Assert.Contains("seed", noSeed.FailureReason);

        HalyardRegistrationResult badAccount = await register.RegisterAsync(
            Request(ScriptedAccountConsole.Seed) with { AccountId = "not an account" }, CancellationToken.None);
        Assert.False(badAccount.Succeeded);

        Assert.Equal(0, console.Read().RegistrationRequests);
    }

    [Fact]
    public async Task ADisposedRegistrationRefusesToRun()
    {
        using var console = new ScriptedAccountConsole();
        NativeAccountRegistration registration = Open([]);
        IHalyardRegistration register = registration.For(console.Endpoint, console.ClientHashedId, console.ConsoleHashedId);
        await registration.DisposeAsync();
        await registration.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => register.PrepareAsync(CancellationToken.None));
    }

    [Fact]
    public void SignalingIdsMustBeTwentyBytes()
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, 9303);
        NativeAccountRegistration registration = Open([]);
        try
        {
            Assert.Throws<ArgumentException>(() => registration.For(endpoint, new byte[19], new byte[20]));
            Assert.Throws<ArgumentException>(() => registration.For(new IPEndPoint(IPAddress.IPv6Loopback, 9303), new byte[20], new byte[20]));
        }
        finally
        {
            registration.DisposeAsync().AsTask().Wait();
        }
    }

    // ---- the leg's reflexive address, for pairing with a console on another network ---------------

    [Fact]
    public async Task GivenStunServers_TheLegReportsWhereTheNatPutsIt()
    {
        // Two servers that agree: the NAT maps consistently, so a console elsewhere can use the address.
        using var first = new LoopbackStunServer(Mapped);
        using var second = new LoopbackStunServer(Mapped);

        await using NativeAccountRegistration registration = NativeAccountRegistration.Open(
            HalyardConsolePlatform.Ps5, trace: null, IPAddress.Loopback, stageTimeoutMs: 3000,
            [first.Endpoint, second.Endpoint]);

        Assert.Equal((Mapped.Address.ToString(), Mapped.Port), registration.Reflexive);
        Assert.True(registration.EndpointIndependent);
        Assert.True(first.Answered > 0);
    }

    [Fact]
    public async Task WithNoStunServers_ItAsksNobody_AndHasNoReflexiveAddress()
    {
        // A console on this network: the local candidate is all it uses.
        await using NativeAccountRegistration registration = Open([]);

        Assert.Null(registration.Reflexive);
        Assert.Null(registration.EndpointIndependent);
    }

    // A documentation address (RFC 5737), standing in for a NAT's public side.
    private static readonly IPEndPoint Mapped = new(IPAddress.Parse("203.0.113.7"), 40000);

    /// <summary>
    /// A STUN server on loopback that answers every Binding request with one XOR-MAPPED-ADDRESS (RFC 5389
    /// sections 6 and 15.2), whatever the asker's real address.
    /// </summary>
    private sealed class LoopbackStunServer : IDisposable
    {
        private const uint MagicCookie = 0x2112A442;
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private int _answered;

        public LoopbackStunServer(IPEndPoint mapped)
        {
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    UdpReceiveResult request;
                    try
                    {
                        request = await _socket.ReceiveAsync(_stop.Token);
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    byte[] q = request.Buffer;
                    if (q.Length < 20 || BinaryPrimitives.ReadUInt16BigEndian(q) != 0x0001)
                    {
                        continue;
                    }

                    var answer = new byte[32];
                    BinaryPrimitives.WriteUInt16BigEndian(answer, 0x0101);
                    BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(2), 12);
                    q.AsSpan(4, 16).CopyTo(answer.AsSpan(4));
                    BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(20), 0x0020);
                    BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(22), 8);
                    answer[25] = 0x01;
                    BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(26), (ushort)(mapped.Port ^ (MagicCookie >> 16)));
                    uint address = BinaryPrimitives.ReadUInt32BigEndian(mapped.Address.GetAddressBytes());
                    BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(28), address ^ MagicCookie);

                    Interlocked.Increment(ref _answered);
                    await _socket.SendAsync(answer, request.RemoteEndPoint);
                }
            });
        }

        public IPEndPoint Endpoint => (IPEndPoint)_socket.Client.LocalEndPoint!;

        public int Answered => Volatile.Read(ref _answered);

        public void Dispose()
        {
            _stop.Cancel();
            _socket.Dispose();
            _stop.Dispose();
        }
    }

    private static NativeAccountRegistration Open(List<string> lines)
        => NativeAccountRegistration.Open(HalyardConsolePlatform.Ps5, line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }
        }, IPAddress.Loopback, stageTimeoutMs: 3000);

    private static HalyardRegistrationRequest Request(ReadOnlyMemory<byte> seed)
        => new("console", "127.0.0.1", AccountId, Passcode: string.Empty, ClientDeviceId: new byte[32], Platform: HalyardConsolePlatform.Ps5)
        {
            AccountSeed = seed,
        };
}
