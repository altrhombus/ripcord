using System.Net;
using System.Net.Sockets;
using System.Text;
using Ripcord.Engine.Native;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// PIN pairing on the Rust engine (seam 2, docs/engine-plan.md, Phase 4): <c>ripcord_regist_pin</c> arms the
/// console with its search probe, sends the encrypted <c>/sess/rgst</c> over TCP 9295 and opens the reply.
/// What only the host knows goes in: the console's address, this PC's address toward it, the account id as
/// decimal, the PIN and the OS's random. The pairing UI and the credential store stay the dotnet client's: the
/// record comes back serialized as the managed <c>HalyardConsoleRegistrar</c>'s does, so the store, the wake
/// and every session read it unchanged.
///
/// <para>
/// <b>v1 or v2.</b> The managed registrar sends the v2 <c>RP-Hmac</c> on every PS5 PIN pairing, and so does this
/// one by default (<see cref="PairPs5AsV2ByDefault"/>): a PS5 answered the engine's <c>RP-Hmac</c> with
/// <c>RP-SupportGcm</c> on 2026-12-16. Asked for v1, a PS5 pairs as v1 and its <c>SupportsGcm</c> is false. A
/// pairing that records <c>SupportsGcm</c> still streams as v1 in the dotnet client today, because its session
/// opens v2 only behind <c>RIPCORD_V2_HANDSHAKE</c>; the same console streamed over such a pairing that day.
/// </para>
///
/// <para>
/// <b>Threading.</b> The engine call blocks, about two seconds arming the console and then the exchange, so it
/// runs on its own thread and takes no handle: nothing here needs the dispatcher, and two pairings at once are
/// two independent calls. Cancellation can't stop the call once it has started. The returned task ends at
/// once, and the call's record, when one arrives, is wiped unseen.
/// </para>
/// </summary>
public sealed class NativeConsoleRegistrar : IConsoleRegistrar
{
    /// <summary>
    /// Whether a PS5 PIN pairing asks for v2 when the caller doesn't say. True since 2026-12-16, when a PS5
    /// answered the engine's <c>RP-Hmac</c> with <c>RP-SupportGcm</c> (seam 2's hardware checklist, step 3), as
    /// the managed registrar always asks.
    /// </summary>
    public const bool PairPs5AsV2ByDefault = true;

    /// <summary>The PIN route's TCP port, and its arm probe's UDP port.</summary>
    private const int RegistrationPort = 9295;

    private readonly bool _pairPs5AsV2;
    private readonly ushort _port;
    private readonly bool _armBroadcast;

    /// <param name="pairPs5AsV2">Ask a PS5 to pair as v2; null takes <see cref="PairPs5AsV2ByDefault"/>.</param>
    public NativeConsoleRegistrar(bool? pairPs5AsV2 = null)
        : this(pairPs5AsV2, port: 0, armBroadcast: true)
    {
    }

    /// <param name="port">The console's registration port: 0 is 9295, and only a loopback test changes it.</param>
    /// <param name="armBroadcast">Also broadcast the arm probe, as a real pairing does. Off in a loopback test.</param>
    internal NativeConsoleRegistrar(bool? pairPs5AsV2, ushort port, bool armBroadcast)
    {
        _pairPs5AsV2 = pairPs5AsV2 ?? PairPs5AsV2ByDefault;
        _port = port;
        _armBroadcast = armBroadcast;
    }

    public RegistrarAvailability CheckAvailability(ConsoleFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);
        if (!NativeEngine.IsAvailable(out string? reason))
        {
            return new RegistrarAvailability(false, $"Registration cipher is not available: {reason}.");
        }

        // The engine's registration tables are generated from the bundle at build time; there is no other
        // source to fall back on, as the managed resolver's captures-folder override is.
        return NativeMethods.ripcord_interop_constants_bundled()
            ? new RegistrarAvailability(true, "the Rust engine's bundled interop constants")
            : new RegistrarAvailability(
                false, "Registration cipher is not available: the Rust engine was built without the interop constants.");
    }

    public async Task<ConsoleRegistrationResult> RegisterAsync(
        ConsoleRegistration registration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        cancellationToken.ThrowIfCancellationRequested();

        RegistrarAvailability availability = CheckAvailability(registration.Family);
        if (!availability.Available)
        {
            return Fail(availability.Detail);
        }

        string digits = string.Concat(registration.Passcode.Where(c => !char.IsWhiteSpace(c)));
        if (digits.Length != 8 || !digits.All(char.IsAsciiDigit) || !uint.TryParse(digits, out uint passcode))
        {
            return Fail("The PIN is the 8 digits the console shows under Pair Device.");
        }

        if (!NormaliseAccountId(registration.AccountId, out string accountId, out string? refusal))
        {
            return Fail($"The account id is not usable: {refusal}");
        }

        IPAddress? console = await ResolveAsync(registration.Host, cancellationToken).ConfigureAwait(false);
        if (console is null)
        {
            return Fail($"Could not reach the console for registration: {registration.Host} is not an IPv4 address or a name that resolves to one.");
        }

        string clientAddress;
        try
        {
            clientAddress = LocalAddressToward(console, _port == 0 ? RegistrationPort : _port);
        }
        catch (SocketException ex)
        {
            return Fail($"Could not reach the console for registration: no route to it ({ex.Message}).");
        }

        bool isPs5 = registration.Family != ConsoleFamily.Ps4;
        bool v2 = isPs5 && _pairPs5AsV2;
        Task<ConsoleRegistrationResult> call = Task.Factory.StartNew(
            () => Register(console, isPs5, accountId, passcode, clientAddress, v2),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        return await call.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private unsafe ConsoleRegistrationResult Register(
        IPAddress console, bool isPs5, string accountId, uint passcode, string clientAddress, bool v2)
    {
        byte[] address = console.GetAddressBytes();
        byte[] account = NulTerminated(accountId);
        byte[] client = NulTerminated(clientAddress);
        RipcordRandom random = EngineRandom.Table;
        RipcordRegistResult result = default;
        try
        {
            RipcordStatus status;
            fixed (byte* a = address, id = account, c = client)
            {
                status = NativeMethods.ripcord_regist_pin(
                    a, isPs5, id, passcode, c, _port, !_armBroadcast, v2, &random, &result);
            }

            if (status != RipcordStatus.Ok)
            {
                return Fail($"The engine refused the registration call: {status}.");
            }

            return result.status == RegistStatus.Ok
                ? new ConsoleRegistrationResult(true, null, Record(ref result.record).Serialize())
                : Fail(Describe(ref result));
        }
        finally
        {
            // The registration key and companion are long-term secrets: nothing keeps a copy but the record.
            result = default;
        }
    }

    /// <summary>The engine's record as the dotnet client's pairing record.</summary>
    internal static unsafe HalyardPairingRecord Record(ref RipcordPairingRecord r)
    {
        int length = (int)Math.Min(r.registration_key_length, 64);
        fixed (byte* key = r.registration_key, companion = r.companion)
        {
            return new HalyardPairingRecord(
                new ReadOnlySpan<byte>(key, length).ToArray(),
                new ReadOnlySpan<byte>(companion, 16).ToArray(),
                r.key_type,
                r.is_ps5 ? HalyardConsolePlatform.Ps5 : HalyardConsolePlatform.Ps4)
            {
                SupportsGcm = r.supports_gcm,
            };
        }
    }

    /// <summary>
    /// A failed registration in the managed registrar's words where the cause is the same, so
    /// <c>FailureCopy.ForPairing</c> gives the person the same sentence whichever engine paired.
    /// </summary>
    internal static unsafe string Describe(ref RipcordRegistResult r)
    {
        string probe = r.saw_arm_reply ? "the console answered the search probe" : "the console never answered the search probe";
        fixed (byte* reasonBytes = r.console_reason)
        {
            string reason = Text(reasonBytes, 32);
            return r.status switch
            {
                RegistStatus.Refused => reason.Length == 0
                    ? $"Registration was rejected by the console (HTTP {r.http_status})."
                    : $"Registration was rejected by the console (HTTP {r.http_status}, RP-Application-Reason {reason}).",
                RegistStatus.BadRecord or RegistStatus.Malformed =>
                    "Registration response did not contain a valid pairing record (a wrong PIN reads this way).",
                RegistStatus.Connect => $"Could not reach the console for registration: TCP {RegistrationPort} was refused or unreachable, and {probe}.",
                RegistStatus.Send => $"Could not reach the console for registration: the connection dropped while sending, and {probe}.",
                RegistStatus.NoReply => $"Could not reach the console for registration: it accepted the connection and never answered, and {probe}.",
                RegistStatus.NoRandom => "This PC's random number generator refused a draw, so nothing was sent.",
                RegistStatus.Transport => "Could not register over the account route's association: the console stopped answering on it.",
                RegistStatus.BadParams => "Registration cipher is not available: the engine could not build the request for this console family.",
                _ => $"Pairing failed (the engine's status {r.status}).",
            };
        }
    }

    /// <summary>The engine's account-id rule: a 64-bit id, typed in decimal, hex or the like, as decimal.</summary>
    internal static unsafe bool NormaliseAccountId(string typed, out string normalised, out string? refusal)
    {
        byte[] input = NulTerminated(typed);
        Span<byte> output = stackalloc byte[32];
        Span<byte> reason = stackalloc byte[128];
        uint code;
        fixed (byte* i = input, o = output, r = reason)
        {
            code = NativeMethods.ripcord_account_id_normalise(i, o, (nuint)output.Length, r, (nuint)reason.Length);
            normalised = Text(o, output.Length);
            refusal = code == AccountIdOk ? null : Text(r, reason.Length);
        }

        return code == AccountIdOk;
    }

    private static async Task<IPAddress?> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return literal.AddressFamily == AddressFamily.InterNetwork ? literal : null;
        }

        try
        {
            IPAddress[] all = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);
            return all.FirstOrDefault();
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// This PC's address on the interface that routes to the console: what the registration's HOST header
    /// carries. Connecting a UDP socket asks the routing table and sends nothing.
    /// </summary>
    internal static string LocalAddressToward(IPAddress console, int port)
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(new IPEndPoint(console, port));
        return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
    }

    internal static byte[] NulTerminated(string text) => [.. Encoding.UTF8.GetBytes(text), 0];

    private static unsafe string Text(byte* field, int capacity)
    {
        var span = new ReadOnlySpan<byte>(field, capacity);
        int end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }

    private static ConsoleRegistrationResult Fail(string reason) => new(false, reason, null);

    /// <summary><c>RIPCORD_ACCOUNT_ID_OK</c>: the bindings carry the ABI's functions and structs, not its constants.</summary>
    private const uint AccountIdOk = 0;

    /// <summary>The ABI's <c>RIPCORD_REGIST_*</c> (ripcord-ffi/src/pairing.rs).</summary>
    internal static class RegistStatus
    {
        public const uint Ok = 0;
        public const uint BadParams = 1;
        public const uint NoRandom = 2;
        public const uint Connect = 3;
        public const uint Send = 4;
        public const uint NoReply = 5;
        public const uint Malformed = 6;
        public const uint Refused = 7;
        public const uint BadRecord = 8;
        public const uint Transport = 9;
    }
}
