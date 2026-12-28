using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Ripcord.Cloud.Halyard;
using Ripcord.Cloud.Halyard.Rendezvous;
using Ripcord.Core.Net;
using Ripcord.Core.Net.WebSockets;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Halyard.Consoles;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Discovery;
using Ripcord.Protocol.Halyard.Native;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.Presentation.Halyard.Pairing;

/// <summary>
/// Account ("web") pairing against a PlayStation console: no code off the console's screen, because the console
/// delivers the registration seed itself, encrypted, over the account service.
///
/// <para>
/// <see cref="HalyardAccountPairing"/> does the exchange: generate the ephemeral key material, listen on the
/// push channel before triggering the console, recover the seed from <c>customData1</c>, register. This seam
/// resolves the crypto from the same chain the code route uses, gathers the three cloud values the coordinator
/// needs (a token, the push server, a socket), and turns both halves' failures into a result, not an exception.
/// </para>
///
/// <para>
/// The push socket is single-use, so it is created per attempt through a factory.
/// </para>
/// </summary>
public sealed class HalyardAccountConsolePairing : IAccountConsolePairing
{
    private readonly HalyardAccountGateway _gateway;
    private readonly IHalyardRegistrationCipherResolver _cipherResolver;
    private readonly Func<IWebSocketChannel> _socketFactory;
    private readonly HalyardAccountPairingOptions _options;
    private readonly Action<HalyardPushChannel>? _observeChannel;
    private readonly Func<HalyardConsolePlatform, IReadOnlyList<IPEndPoint>, NativeAccountRegistration>? _engineAssociation;

    /// <param name="socketFactory">Makes the push WebSocket for one attempt. Defaults to the real client.</param>
    /// <param name="observeChannel">
    /// Called with the push channel for each attempt, after it is built and before it runs, for diagnosis: the
    /// channel raises every raw frame via <see cref="HalyardPushChannel.FrameReceived"/>. Nothing in the app
    /// subscribes; the harness does.
    /// </param>
    /// <param name="engineAssociation">
    /// Opens the Rust engine's registration client, whose bound control leg the OFFER advertises and which then
    /// opens the association and registers. Null keeps the managed 9303 transport. Its second argument is the
    /// STUN servers to ask about the leg: empty for a console on this network, the resolved servers for one
    /// elsewhere.
    /// </param>
    public HalyardAccountConsolePairing(
        HalyardAccountGateway gateway,
        IHalyardRegistrationCipherResolver? cipherResolver = null,
        Func<IWebSocketChannel>? socketFactory = null,
        HalyardAccountPairingOptions? options = null,
        Action<HalyardPushChannel>? observeChannel = null,
        Func<HalyardConsolePlatform, IReadOnlyList<IPEndPoint>, NativeAccountRegistration>? engineAssociation = null)
    {
        _engineAssociation = engineAssociation;
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _cipherResolver = cipherResolver ?? new HalyardRegistrationCipherResolver();
        _socketFactory = socketFactory ?? (() => new ClientWebSocketChannel());
        _options = options ?? new HalyardAccountPairingOptions();
        _observeChannel = observeChannel;
    }

    /// <summary>
    /// Trace which console we are about to command, and what the account says about it. The duid arrives already
    /// resolved by name (<c>CloudConsoleMatch.Resolve</c>), and a duid the account does not list produces a
    /// command the cloud accepts and nothing answers. Only runs when a trace is on, because it costs a cloud
    /// round trip. Never fails the pairing.
    /// </summary>
    private async Task LogTargetAsync(AccountPairingRequest request, CancellationToken cancellationToken)
    {
        if (_options.Log is null)
        {
            return;
        }

        void Log(string line) => _options.Log!(line);

        try
        {
            IReadOnlyList<HalyardConsoleClient> consoles = await _gateway.Cloud
                .ListConsolesAsync(cancellationToken)
                .ConfigureAwait(false);

            Log($"pairing target: platform={request.Family.Key} duid={request.CloudDeviceId}");
            Log($"the account lists {consoles.Count} console(s):");

            foreach (HalyardConsoleClient console in consoles)
            {
                bool isTarget = string.Equals(console.Duid, request.CloudDeviceId, StringComparison.Ordinal);

                // The modes, not only whether the list is non-empty: a console that permits waking from one
                // standby mode and is in the other is not wakeable. The features list is here for the same
                // reason: "remotePlay is enabled" is one entry in it.
                string modes = console.Device.WakeupEnabledPowerModes is { Length: > 0 } w
                    ? string.Join(",", w)
                    : "(none)";

                string features = console.Device.EnabledFeatures is { Length: > 0 } f
                    ? string.Join(",", f)
                    : "(none)";

                Log($"  {(isTarget ? "->" : "  ")} name=<{console.Device.Name?.Length ?? 0} chars> platform={console.Platform} "
                    + $"remotePlay={console.RemotePlayEnabled} duid={console.Duid}");
                Log($"       wakeupEnabledPowerModes=[{modes}]");
                Log($"       enabledFeatures=[{features}]");
            }

            if (!consoles.Any(c => string.Equals(c.Duid, request.CloudDeviceId, StringComparison.Ordinal)))
            {
                Log("NONE of them is the duid being commanded - the name match resolved to something the "
                    + "account does not list, so the command will be accepted and go nowhere");
            }
        }
        catch (Exception ex)
        {
            Log($"could not read the account console list: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// A UDP port nothing is currently using. Bound and released, not held: the socket that will use it is
    /// created later, behind the registration factory.
    /// </summary>
    private static int FreeUdpPort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    /// <summary>
    /// Where the pairing association is aimed: the same decision the ACCEPT names (HalyardConsoleCandidates).
    /// One rule shared with the session and the ACCEPT, so the association and the ACCEPT cannot name
    /// different candidates.
    /// </summary>
    private static IPEndPoint ConsoleEndpoint(HalyardAccountTransportContext context)
        => HalyardConsoleCandidates.Resolve(
               context.ConsoleOffer.Candidates, context.ConsoleHost, HalyardDatagramRegistrationTransport.Port)?.Endpoint
           ?? throw new InvalidOperationException(
               "The console offered no candidate address we can use, and there is no known address to fall back to.");

    /// <summary>The console's LOCAL candidate address, strictly IPv4, or null when it offered none.</summary>
    public static string? LocalCandidate(IReadOnlyList<HalyardSignalingCandidate>? offered)
        => offered?.FirstOrDefault(c =>
                string.Equals(c.Type, "LOCAL", StringComparison.Ordinal)
                && HalyardConsoleCandidates.Choose([c], _ => true) is not null)
            ?.Address;

    public AccountPairingAvailability CheckAvailability(ConsoleFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);

        if (!_gateway.CanSignIn)
        {
            return new AccountPairingAvailability(false,
                "This build has no PlayStation Network client credential, so it can only pair with the code "
                + "shown on the console.");
        }

        HalyardRegistrationCipherResolution resolved = _cipherResolver.Resolve(family.ToHalyardPlatform());
        if (!resolved.Cipher.IsAvailable)
        {
            return new AccountPairingAvailability(false, resolved.Source);
        }

        // The seed arrives field-encrypted under this key, so a source that yielded a cipher but no context key
        // is refused here.
        return resolved.ContextKey.Length == 16
            ? new AccountPairingAvailability(true, resolved.Source)
            : new AccountPairingAvailability(false,
                $"The registration constants from {resolved.Source} carry no field context key, which account "
                + "pairing needs to read the console's reply.");
    }

    public async Task<ConsoleRegistrationResult> PairAsync(
        AccountPairingRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        HalyardConsolePlatform platform = request.Family.ToHalyardPlatform();
        HalyardRegistrationCipherResolution resolved = _cipherResolver.Resolve(platform);
        if (!resolved.Cipher.IsAvailable || resolved.ContextKey.Length != 16)
        {
            return new ConsoleRegistrationResult(false, CheckAvailability(request.Family).Detail, null);
        }

        // A stored session that nothing has restored is a signed-in user, so restore it here.
        if (!await _gateway.EnsureSignedInAsync(cancellationToken).ConfigureAwait(false))
        {
            return new ConsoleRegistrationResult(false,
                "Sign in to your PlayStation Network account to pair without a code.", null);
        }

        await LogTargetAsync(request, cancellationToken).ConfigureAwait(false);

        try
        {
            string token = await _gateway.AccessTokenAsync(cancellationToken).ConfigureAwait(false);
            HalyardPushServerInfo pushServer = await _gateway.Cloud
                .GetPushServerAsync(cancellationToken)
                .ConfigureAwait(false);

            byte[] localHashedId = HalyardLocalHashedId.Fresh();

            // Chosen before the OFFER, because the OFFER must advertise the port the transport will speak from:
            // it is how the console ties the peer that offered to the peer that opens a transport. The managed
            // path picks a port by binding and releasing it. The engine's client binds the leg now, and is
            // disposed with this call, after the registration that used it.
            //
            // A console on another network needs to be told where our NAT puts us, so the engine asks STUN about
            // its leg then (docs/console-flow.md, step 4). On this network it asks nobody.
            IPAddress? consoleAddress = IPAddress.TryParse(request.Host, out IPAddress? parsed) ? parsed : null;
            bool consoleElsewhere = consoleAddress is null
                || !HalyardDatagramRegistrationTransport.SharesSubnetWithLocalInterface(consoleAddress);

            // Without an address there is nothing to aim at but the console's own OFFER, and a console on
            // another network can only answer us at our reflexive address, which only the engine's leg learns.
            if (consoleAddress is null && _engineAssociation is null)
            {
                return new ConsoleRegistrationResult(false,
                    "Pairing with a console on another network needs the Rust engine.", null);
            }
            IReadOnlyList<IPEndPoint> stunServers = consoleElsewhere && _engineAssociation is not null
                ? await StunReflexiveAddress.ResolveServersAsync(cancellationToken).ConfigureAwait(false)
                : [];

            // Opening blocks while STUN answers, and cannot be interrupted. On a thread of its own, a Stop is
            // heard at once, and what the abandoned open makes is freed when it returns.
            Func<HalyardConsolePlatform, IReadOnlyList<IPEndPoint>, NativeAccountRegistration>? open = _engineAssociation;
            Task<NativeAccountRegistration>? opening = open is null
                ? null
                : Task.Run(() => open(platform, stunServers), CancellationToken.None);

            NativeAccountRegistration? engine;
            try
            {
                engine = opening is null ? null : await opening.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (opening is { IsCompleted: false })
            {
                _ = opening.ContinueWith(
                    static async t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            await t.Result.DisposeAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            _ = t.Exception;
                        }
                    },
                    TaskScheduler.Default);
                throw;
            }
            catch (InvalidOperationException ex)
            {
                return new ConsoleRegistrationResult(false, ex.Message, null);
            }

            await using IAsyncDisposable? ownedEngine = engine;
            int localPort = engine?.LocalPort ?? FreeUdpPort();

            // What the console said about itself in its OFFER, kept for the record: its LOCAL candidate is the one
            // address a console paired from another network gives us (docs/console-flow.md, step 4).
            IReadOnlyList<HalyardSignalingCandidate>? offered = null;
            (string Address, int Port)? reflexive = engine?.Reflexive;
            bool natMapsPerDestination = consoleElsewhere && engine?.EndpointIndependent == false;
            if (consoleElsewhere)
            {
                _options.Log?.Invoke(reflexive is { } seen
                    ? $"pairing with a console on another network; our reflexive address is {seen.Address}:{seen.Port}"
                      + (engine?.EndpointIndependent == false
                          ? ", but the NAT maps per destination, so the console may not reach it"
                          : string.Empty)
                    : "pairing with a console on another network, and no reflexive address was found; "
                      + "offering the local candidate only");
            }
            string localAddress = consoleAddress is not null
                ? HalyardDatagramRegistrationTransport.LocalAddressFor(consoleAddress)
                : HalyardDatagramRegistrationTransport.DefaultRouteAddress();

            var pairing = new HalyardAccountPairing(
                // Messages name the console by its family's tag; a PS4 is "PS4" where a PS5 is "PS5".
                new HalyardCloudSignalingClient(
                    _gateway.Cloud,
                    platform == HalyardConsolePlatform.Ps4
                        ? HalyardEndpoints.LegacyPlatformTag
                        : HalyardEndpoints.CurrentGenPlatformTag),

                // The account route registers over UDP 9303, not the PIN route's TCP 9295, which a console
                // reached this way answers with a 403. The transport can only be built here, once the console's
                // OFFER has said where it is and what it calls itself.
                context =>
                {
                    offered = context.ConsoleOffer.Candidates;
                    return engine is not null
                    ? engine.For(ConsoleEndpoint(context), context.LocalHashedId, context.ConsoleHashedId)
                    : new HalyardRegistrationClient(
                    resolved.Cipher,
                    new HalyardDatagramRegistrationTransport(
                        ConsoleEndpoint(context),
                        context.LocalHashedId,
                        context.ConsoleHashedId,
                        new HalyardDatagramControlOptions
                        {
                            Log = _options.Log,
                            HelloAddressing = _options.HelloAddressing,
                        },
                        endpoint => new HalyardUdpDatagramTransport(endpoint, localPort)));
                },
                resolved.ContextKey,
                _options);

            // Built here, not by the coordinator, which only runs and stops the receive loop. Disposing the
            // channel disposes the socket with it.
            await using var pushChannel = new HalyardPushChannel(_socketFactory());
            _observeChannel?.Invoke(pushChannel);

            HalyardRegistrationResult result = await pairing
                .PairAsync(
                    new HalyardAccountPairingRequest(
                        // Away there is no host: the console's id in the account names it instead, and the
                        // association is aimed only at the candidates its OFFER gives (ConsoleEndpoint).
                        ConsoleId: request.Host ?? request.CloudDeviceId,
                        ConsoleHost: request.Host ?? string.Empty,
                        ConsoleDuid: request.CloudDeviceId,
                        AccountId: request.AccountId,

                        // 32 bytes, matching the code route exactly (see HalyardConsoleRegistrar).
                        ClientDeviceId: RandomNumberGenerator.GetBytes(32),
                        Platform: platform,
                        LocalHashedId: localHashedId,
                        LocalEndpoint: (localAddress, localPort),
                        ReflexiveEndpoint: reflexive,

                        // A PS4 is woken by a call addressed by the account's online ID, not by the console's id.
                        OnlineId: _gateway.Account?.OnlineId),
                    pushChannel,
                    pushServer,
                    token,
                    cancellationToken)
                .ConfigureAwait(false);

            return result.Succeeded && result.Record is not null
                ? new ConsoleRegistrationResult(true, null, result.Record.Serialize(), LocalCandidate(offered))
                : new ConsoleRegistrationResult(false,
                    // From another network behind a NAT that maps per destination, the likeliest reason by far.
                    natMapsPerDestination
                        ? Strings.Pairing_AwayNatPerDestination
                        : result.FailureReason ?? "Account pairing failed.",
                    null);
        }
        catch (HalyardCloudException ex)
        {
            // The account service refused something: an expired session, a console the account no longer owns.
            return new ConsoleRegistrationResult(false, $"PlayStation Network refused the request: {ex.Message}", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or WebSocketException or SocketException or IOException)
        {
            // A network-level fault on one of the legs this route depends on: the cloud REST calls
            // (HttpRequestException), the push WebSocket (WebSocketException), or the STUN/registration sockets
            // (SocketException/IOException). Usually transient, so the user gets one line that invites a retry.
            _options.Log?.Invoke($"account pairing hit a network error: {ex.GetType().Name}: {ex.Message}");
            return new ConsoleRegistrationResult(false, Strings.Pairing_NetworkProblem, null);
        }
    }
}
