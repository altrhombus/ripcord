using System.Net;
using System.Net.Sockets;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V2;
using Ripcord.Protocol.Halyard.Session;

namespace Ripcord.Protocol.Halyard.Discovery;

/// <summary>
/// The first-time registration flow (spec §2.0): POST the PIN-authenticated registration request to the
/// console over HTTP/1.1 on TCP 9295 and decrypt the pairing record (registkey + companion) from the reply.
/// The HTTP structure is <see cref="HalyardRegistrationMessage"/>; the body crypto is the injected
/// <see cref="IHalyardRegistrationCipher"/> (one transport key K = f(request-context, passcode) protects both
/// directions). The client sends its per-pairing material inside the request context in wrapped form, so the
/// console recovers it and derives the same field IV.
///
/// <para>
/// Precondition: the registration search. The flow begins with a UDP <c>SRC3</c> probe to :9295 (PS5;
/// <c>SRC2</c> for PS4), which the console may answer with <c>RES3</c>/<c>RES2</c>. [X] Whether a correct POST
/// without it is rejected, with <c>RP-Application-Reason: 80108bff</c>, has not been isolated on hardware. The
/// sequence is search, brief settle, POST.
/// </para>
/// </summary>
/// <param name="transport">
/// How the request reaches the console. Defaults to the PIN route's TCP 9295; the account route supplies the
/// UDP 9303 transport instead (<see cref="IHalyardRegistrationTransport"/>).
/// </param>
public sealed class HalyardRegistrationClient(
    IHalyardRegistrationCipher cipher,
    IHalyardRegistrationTransport? transport = null) : IHalyardRegistration
{
    private readonly IHalyardRegistrationCipher _cipher = cipher;
    private readonly IHalyardRegistrationTransport _transport = transport ?? new HalyardTcpRegistrationTransport();

    public Task PrepareAsync(CancellationToken cancellationToken)
        => _transport.PrepareAsync(cancellationToken);

    public async Task<HalyardRegistrationResult> RegisterAsync(
        HalyardRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        if (!_cipher.IsAvailable)
            return Fail("Registration cipher is not available (the captures-folder tables are not injected).");

        // v2 PIN pairing (PS5): add the RP-Hmac header derived from the bundled K16_reg, which is what makes the
        // console pair us as v2-capable (and advertise RP-SupportGcm back). Only the PIN route (no account seed)
        // on a PS5, and only when K16_reg is bundled; everything else registers exactly as v1.
        if (request.AccountSeed.Length != 16
            && request.Platform == HalyardConsolePlatform.Ps5
            && HalyardInteropConstants.RegistrationAuthKey() is { } k16Reg)
        {
            try
            {
                uint pin = HalyardV2Registration.ParsePin(request.Passcode);
                request = request with
                {
                    RegistrationHmacBase64 =
                        Convert.ToBase64String(HalyardV2Registration.ComputeRegistrationHmac(k16Reg, pin)),
                };
            }
            catch (ArgumentException)
            {
                // A non-numeric passcode can't key the v2 RP-Hmac; register as v1 (no header) rather than fail.
            }
        }

        // The UDP search probe (SRC3/SRC2) goes first, as the vendor's does. [X] Whether the console rejects a
        // POST without it, as 80108bff, has not been isolated. Shared with the session connect path.
        try
        {
            await HalyardControlSearch.ProbeAsync(
                request.ConsoleHost, request.Platform == HalyardConsolePlatform.Ps5, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (SocketException) { /* best-effort: the SRC probe arms the console even if the reply is lost */ }

        // Build the request: a random context + random material, with the material transmitted in wrapped
        // form (scattered into the context). The exchange keeps what is needed to decrypt the response.
        byte[] fieldPlain = HalyardRegistrationMessage.BuildRequestFieldPlaintext(request);
        HalyardRegistrationExchange exchange = request.AccountSeed.Length == 16
            ? _cipher.BuildAccountRequest(request.AccountSeed.Span, fieldPlain)   // account ("web") route
            : _cipher.BuildRequest(request.Passcode, fieldPlain);                 // PIN route

        byte[] response;
        try
        {
            response = await _transport
                .ExchangeAsync(request, exchange.RequestBody, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            return Fail($"Could not reach the console for registration: {ex.Message}");
        }

        if (!HalyardRegistrationMessage.TrySplitResponse(
                response, out int status, out byte[] respBody, out string? reason))
        {
            // The console's own application reason when it gives one (TrySplitResponse). Without it a
            // wrong-transport 403 looks like a wrong-key failure.
            return Fail(reason is null
                ? $"Registration was rejected by the console (HTTP {status})."
                : $"Registration was rejected by the console (HTTP {status}, RP-Application-Reason {reason}).");
        }

        byte[] decrypted = _cipher.DecryptResponse(exchange, respBody);
        if (!HalyardRegistrationMessage.TryParsePairingRecord(decrypted, out HalyardPairingRecord? record))
            return Fail("Registration response did not contain a valid pairing record.");

        // Remember whether the console advertised the v2 control plane, so the first session (no rolled token
        // yet) knows to open as v2. The token starts empty from a fresh pairing, which is the bootstrap signal.
        bool supportsGcm = HalyardRegistrationMessage.ResponseAdvertisesGcm(response);
        return new HalyardRegistrationResult(true, null, record! with { SupportsGcm = supportsGcm });
    }


    private static HalyardRegistrationResult Fail(string reason) => new(false, reason, null);
}
