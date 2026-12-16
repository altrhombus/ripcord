using System.Net;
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
