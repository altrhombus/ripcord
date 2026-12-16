using Ripcord.Engine.Native;
using Ripcord.Presentation;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Xunit;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// Seam 2 on the Rust engine: PIN pairing through <see cref="NativeConsoleRegistrar"/> against the engine's
/// scripted registration console on loopback. Nothing leaves the machine. What a real console does with the
/// engine's v2 <c>RP-Hmac</c> no scripted console can settle; a PS5 answered it on 2026-12-16 (seam 2's
/// hardware checklist).
/// </summary>
public class NativeRegistrarTests
{
    private const string AccountId = "1234567890123456789";

    private static NativeConsoleRegistrar Registrar(ScriptedRegistConsole console, bool? v2 = null)
        => new(v2, console.Port, armBroadcast: false);

    private static ConsoleRegistration Pairing(ConsoleFamily? family = null, string pin = ScriptedRegistConsole.Pin, string accountId = AccountId)
        => new("127.0.0.1", accountId, pin, family ?? ConsoleFamily.Ps5);

    private static HalyardPairingRecord Paired(ConsoleRegistrationResult result)
    {
        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Null(result.FailureReason);
        Assert.True(HalyardPairingRecord.TryDeserialize(result.CredentialRecord!, out HalyardPairingRecord? record));
        return record!;
    }

    [Fact]
    public void ItIsAvailableWhenTheEngineCarriesTheConstants()
    {
        RegistrarAvailability availability = new NativeConsoleRegistrar().CheckAvailability(ConsoleFamily.Ps5);
        Assert.Equal(NativeMethods.ripcord_interop_constants_bundled(), availability.Available);
        Assert.False(string.IsNullOrWhiteSpace(availability.Detail));
    }

    [Fact]
    public async Task APs5AsksForV2ByDefault()
    {
        // As the managed registrar does, since a PS5 answered the engine's RP-Hmac on 2026-12-16.
        Assert.True(NativeConsoleRegistrar.PairPs5AsV2ByDefault);
        bool bundled = NativeMethods.ripcord_interop_constants_bundled();
        using var console = new ScriptedRegistConsole(v2: true);
        HalyardPairingRecord record = Paired(await Registrar(console).RegisterAsync(Pairing(), CancellationToken.None));

        Assert.Equal(bundled, record.SupportsGcm);
        Assert.Equal(bundled ? ScriptedRegistConsole.Hmac.Verified : ScriptedRegistConsole.Hmac.Absent, console.Read().Hmac);
    }

    [Fact]
    public async Task APs5AskedForV1PairsAsV1()
    {
        using var console = new ScriptedRegistConsole(v2: true);
        HalyardPairingRecord record = Paired(await Registrar(console, v2: false).RegisterAsync(Pairing(), CancellationToken.None));

        Assert.Equal(Enumerable.Repeat((byte)0xab, 8), record.RegistrationKey);
        Assert.Equal(ScriptedRegistConsole.Companion, record.Companion);
        Assert.Equal(HalyardConsolePlatform.Ps5, record.Platform);
        Assert.False(record.SupportsGcm, "no RP-Hmac was sent, so the console paired us as v1");
        Assert.Empty(record.RolledToken);

        ScriptedRegistConsole.Report report = console.Read();
        Assert.Equal(1, report.RegistRequests);
        Assert.Equal(ScriptedRegistConsole.Hmac.Absent, report.Hmac);
        Assert.True(report.ArmProbes >= 1, "the console is armed before the request");
    }

    [Fact]
    public async Task APs5AskedForV2SendsRpHmacAndKeepsRpSupportGcm()
    {
        bool bundled = NativeMethods.ripcord_interop_constants_bundled();
        using var console = new ScriptedRegistConsole(v2: true);
        HalyardPairingRecord record = Paired(await Registrar(console, v2: true).RegisterAsync(Pairing(), CancellationToken.None));

        // The flag the first session reads to open as v2, kept through the store's serialization.
        Assert.Equal(bundled, record.SupportsGcm);
        Assert.Equal(bundled ? ScriptedRegistConsole.Hmac.Verified : ScriptedRegistConsole.Hmac.Absent, console.Read().Hmac);
    }

    [Fact]
    public async Task APs4PairsAsV1EvenWhenV2IsAskedFor()
    {
        using var console = new ScriptedRegistConsole(isPs5: false);
        HalyardPairingRecord record = Paired(await Registrar(console, v2: true).RegisterAsync(Pairing(ConsoleFamily.Ps4), CancellationToken.None));

        Assert.Equal(HalyardConsolePlatform.Ps4, record.Platform);
        Assert.False(record.SupportsGcm);
        Assert.Equal(ScriptedRegistConsole.Hmac.Absent, console.Read().Hmac);
    }

    /// <summary>The failures read as the managed registrar's do, so the pairing screen says the same thing.</summary>
    [Fact]
    public async Task AWrongPinReadsAsABadAnswer()
    {
        using var console = new ScriptedRegistConsole();
        ConsoleRegistrationResult result = await Registrar(console).RegisterAsync(Pairing(pin: "11111111"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Null(result.CredentialRecord);
        Assert.Equal(Strings.Failure_PairingBadAnswer, FailureCopy.ForPairing(result.FailureReason).Message);
    }

    [Fact]
    public async Task ARefusalCarriesTheConsolesReason()
    {
        using var console = new ScriptedRegistConsole(refuse: true);
        ConsoleRegistrationResult result = await Registrar(console).RegisterAsync(Pairing(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("Registration was rejected by the console (HTTP 403, RP-Application-Reason 80108b10).", result.FailureReason);
        Assert.Equal(Strings.Failure_PairingCodeRejected, FailureCopy.ForPairing(result.FailureReason).Message);
    }

    [Fact]
    public async Task NoConsoleReadsAsUnreachable()
    {
        ushort port;
        using (var gone = new ScriptedRegistConsole())
        {
            port = gone.Port;
        }

        ConsoleRegistrationResult result = await new NativeConsoleRegistrar(null, port, armBroadcast: false)
            .RegisterAsync(Pairing(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("never answered the search probe", result.FailureReason);
        Assert.Equal(Strings.Failure_PairingUnreachable, FailureCopy.ForPairing(result.FailureReason).Message);
    }

    [Theory]
    [InlineData("1234")]
    [InlineData("1234abcd")]
    [InlineData("")]
    public async Task APinThatIsNotEightDigitsIsNeverSent(string pin)
    {
        using var console = new ScriptedRegistConsole();
        ConsoleRegistrationResult result = await Registrar(console).RegisterAsync(Pairing(pin: pin), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("8 digits", result.FailureReason);
        Assert.Equal(0, console.Read().RegistRequests);
    }

    [Fact]
    public async Task ASpacedPinIsReadAsItsDigits()
    {
        using var console = new ScriptedRegistConsole();
        Paired(await Registrar(console).RegisterAsync(Pairing(pin: "1234 5678"), CancellationToken.None));
    }

    [Fact]
    public async Task AnAccountIdTheEngineCannotReadIsNeverSent()
    {
        using var console = new ScriptedRegistConsole();
        ConsoleRegistrationResult result = await Registrar(console).RegisterAsync(Pairing(accountId: ""), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.StartsWith("The account id is not usable: ", result.FailureReason);
        Assert.Equal(0, console.Read().RegistRequests);
    }

    [Fact]
    public async Task ACancelledPairingNeverStarts()
    {
        using var console = new ScriptedRegistConsole();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Registrar(console).RegisterAsync(Pairing(), cancelled.Token));
        Assert.Equal(0, console.Read().ArmProbes);
    }
}
