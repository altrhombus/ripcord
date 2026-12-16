using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Core.Security;
using Ripcord.Engine.Native;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Discovery;

namespace Ripcord.Protocol.Halyard.Native.Tests;

/// <summary>
/// The engine's scripted discovery console (<c>ripcord_loopback_discovery_console_*</c>, test-support only): a
/// console's discovery port on a loopback socket that answers its family's SRCH, as awake or resting, and wakes
/// on a WAKEUP. One per family, so a test can point both implementations at the same pair.
/// </summary>
internal sealed unsafe class ScriptedDiscoveryConsole : IDisposable
{
    private RipcordLoopbackDiscoveryConsole* _console;

    public ScriptedDiscoveryConsole(bool isPs5, bool awake, bool answers = true)
    {
        ushort port;
        _console = NativeMethods.ripcord_loopback_discovery_console_start(isPs5, awake, answers, &port);
        if (_console == null)
        {
            throw new InvalidOperationException("the scripted discovery console did not start");
        }

        Port = port;
    }

    public int Port { get; }

    public Report Read()
    {
        RipcordDiscoveryConsoleReport r;
        if (NativeMethods.ripcord_loopback_discovery_console_report(_console, &r) != RipcordStatus.Ok)
        {
            throw new InvalidOperationException("no report");
        }

        return new Report((int)r.probes, (int)r.wakes, r.awake, new ReadOnlySpan<byte>(r.last_wake, (int)r.last_wake_length).ToArray());
    }

    /// <summary>Waits briefly for a datagram the console may not have read yet.</summary>
    public Report ReadWhen(Func<Report, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        Report report = Read();
        while (!done(report) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(5);
            report = Read();
        }

        return report;
    }

    public void Dispose()
    {
        if (_console != null)
        {
            NativeMethods.ripcord_loopback_discovery_console_stop(_console);
            _console = null;
        }
    }

    public sealed record Report(int Probes, int Wakes, bool Awake, byte[] LastWake);
}

/// <summary>A scripted console of each family, and the endpoints that point at them.</summary>
internal sealed class ScriptedLan : IDisposable
{
    public ScriptedLan(bool ps5Awake = true, bool ps4Awake = false, bool ps5Answers = true, bool ps4Answers = true)
    {
        Ps5 = new ScriptedDiscoveryConsole(isPs5: true, ps5Awake, ps5Answers);
        Ps4 = new ScriptedDiscoveryConsole(isPs5: false, ps4Awake, ps4Answers);

        // The vendor's fixed source ports (9303, 987) are left to ephemeral ones here: a test binding 987 would
        // want an administrator on some systems, and the source port is not what these tests are about.
        Endpoints = new HalyardLanEndpoints(
            IPAddress.Loopback,
            HalyardDiscoveryProfile.Ps5 with { DiscoveryPort = Ps5.Port, WakeSourcePort = 0, WakeSearchSourcePort = 0 },
            HalyardDiscoveryProfile.Ps4 with { DiscoveryPort = Ps4.Port, WakeSourcePort = 0, WakeSearchSourcePort = 0 });
    }

    public ScriptedDiscoveryConsole Ps5 { get; }

    public ScriptedDiscoveryConsole Ps4 { get; }

    public HalyardLanEndpoints Endpoints { get; }

    public static ICredentialProtector Protector { get; } = new PlaintextCredentialProtector();

    /// <summary>A paired console at loopback, with a registration key of eight hex digits.</summary>
    public static PairedConsole Paired(string platform, string registrationKey = "1a2b3c4d")
    {
        var record = new HalyardPairingRecord(
            System.Text.Encoding.ASCII.GetBytes(registrationKey),
            new byte[16],
            KeyType: 2,
            Platform: platform == "Ps4" ? HalyardConsolePlatform.Ps4 : HalyardConsolePlatform.Ps5);
        return new PairedConsole(
            Id: $"scripted-{platform}",
            Name: $"Scripted {platform}",
            Host: "127.0.0.1",
            Platform: platform,
            CredentialBlob: PairedConsoleBlob.Encode(record.Serialize(), Protector));
    }

    public void Dispose()
    {
        Ps5.Dispose();
        Ps4.Dispose();
    }
}

/// <summary>
/// The engine's scripted registration console (<c>ripcord_loopback_regist_console_*</c>, test-support only): a
/// console's TCP 9295 and arm probe on loopback, answering <c>/sess/rgst</c> under the PIN 12345678 with the
/// scripted registration key (eight bytes of 0xab) and companion.
/// </summary>
internal sealed unsafe class ScriptedRegistConsole : IDisposable
{
    public const string Pin = "12345678";

    private RipcordLoopbackRegistConsole* _console;

    /// <param name="v2">A PS5 that answers a verified RP-Hmac with RP-SupportGcm.</param>
    /// <param name="refuse">Refuse every registration with HTTP 403 and RP-Application-Reason 80108b10.</param>
    public ScriptedRegistConsole(bool isPs5 = true, bool v2 = false, bool refuse = false)
    {
        ushort port;
        _console = NativeMethods.ripcord_loopback_regist_console_start(isPs5, v2, refuse, &port);
        if (_console == null)
        {
            throw new InvalidOperationException("the scripted registration console did not start");
        }

        Port = port;
    }

    public ushort Port { get; }

    /// <summary>The companion the console hands out.</summary>
    public static byte[] Companion
    {
        get
        {
            var companion = new byte[16];
            fixed (byte* c = companion)
            {
                NativeMethods.ripcord_loopback_console_companion(c);
            }

            return companion;
        }
    }

    public Report Read()
    {
        RipcordRegistConsoleReport r;
        if (NativeMethods.ripcord_loopback_regist_console_report(_console, &r) != RipcordStatus.Ok)
        {
            throw new InvalidOperationException("no report");
        }

        return new Report((int)r.arm_probes, (int)r.regist_requests, (Hmac)r.hmac);
    }

    public void Dispose()
    {
        if (_console != null)
        {
            NativeMethods.ripcord_loopback_regist_console_stop(_console);
            _console = null;
        }
    }

    public enum Hmac
    {
        Absent = 0,
        Verified = 1,
        Wrong = 2,
    }

    public sealed record Report(int ArmProbes, int RegistRequests, Hmac Hmac);
}

/// <summary>
/// The engine's scripted 9303 console (<c>ripcord_loopback_dgram_console_*</c>, test-support only): the account
/// route's association on a loopback socket, answering <c>/sess/rgst</c> under <see cref="Seed"/>, then
/// <c>/sess/init</c> and <c>/sess/ctrl</c>. It offers no A/V leg.
/// </summary>
internal sealed unsafe class ScriptedAccountConsole : IDisposable
{
    public static readonly byte[] Seed = [.. Enumerable.Repeat((byte)0x40, 16)];
    private static readonly byte[] Nonce = [.. Enumerable.Repeat((byte)0x10, 16)];

    private RipcordLoopbackDgramConsole* _console;

    public ScriptedAccountConsole(bool isPs5 = true)
    {
        ushort port;
        fixed (byte* seed = Seed, nonce = Nonce)
        {
            _console = NativeMethods.ripcord_loopback_dgram_console_start(isPs5, seed, nonce, &port);
        }

        if (_console == null)
        {
            throw new InvalidOperationException("the scripted 9303 console did not start");
        }

        Endpoint = new IPEndPoint(IPAddress.Loopback, port);
        byte[] consoleId = new byte[20];
        byte[] clientId = new byte[20];
        fixed (byte* c = consoleId, k = clientId)
        {
            NativeMethods.ripcord_loopback_dgram_console_ids(c, k);
        }

        ConsoleHashedId = consoleId;
        ClientHashedId = clientId;
    }

    public IPEndPoint Endpoint { get; }

    /// <summary>The id the console names itself by, as its OFFER would carry.</summary>
    public byte[] ConsoleHashedId { get; }

    /// <summary>The id it expects of us, as our OFFER would announce.</summary>
    public byte[] ClientHashedId { get; }

    public Report Read()
    {
        RipcordDgramConsoleReport r;
        if (NativeMethods.ripcord_loopback_dgram_console_report(_console, &r) != RipcordStatus.Ok)
        {
            throw new InvalidOperationException("no report");
        }

        var paths = new List<string>();
        for (int i = 0; i < Math.Min((int)r.request_count, 4); i++)
        {
            paths.Add(r.requests[i] switch { 1 => "/sess/rgst", 2 => "/sess/init", 3 => "/sess/ctrl", _ => "?" });
        }

        return new Report((int)r.inits, (int)r.rgst_requests, r.rgst_field_ok, paths);
    }

    public void Dispose()
    {
        if (_console != null)
        {
            NativeMethods.ripcord_loopback_dgram_console_stop(_console);
            _console = null;
        }
    }

    public sealed record Report(int Inits, int RegistrationRequests, bool RegistrationFieldOk, IReadOnlyList<string> Paths);
}
