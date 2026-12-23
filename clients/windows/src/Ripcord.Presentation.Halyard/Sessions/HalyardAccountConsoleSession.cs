using System.Net;
using Ripcord.Core.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Ripcord.Cloud.Halyard;
using Ripcord.Cloud.Halyard.Rendezvous;
using Ripcord.Core.Net.Udp;
using Ripcord.Core.Net.WebSockets;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Halyard.Pairing;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Discovery;
using Ripcord.Protocol.Halyard.Native;
using Ripcord.Protocol.Halyard.Session;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>
/// A streaming session opened over the account ("web") route, and the association it runs on. Dispose the
/// session first, then the association underneath it.
/// </summary>
public sealed record HalyardAccountSessionResult(
    IStreamingSession? Session,
    IAsyncDisposable? Association,
    string? FailureReason)
{
    public bool Succeeded => Session is not null;

    public static HalyardAccountSessionResult Failed(string reason) => new(null, null, reason);
}

/// <summary>
/// Builds the account route's session on the Rust engine: the console's id and stored address
/// (<see cref="IPAddress.Any"/> when none is known yet), the cloud half to run once the engine has bound its control
/// leg, the resolved STUN servers, the passcode prompt, and the console's family, which a session that pairs as it
/// connects has no stored record to read it from.
/// </summary>
public delegate IStreamingSession EngineAccountSessionFactory(
    string consoleId,
    IPAddress address,
    Func<NativeRendezvousLink, CancellationToken, Task> drive,
    IReadOnlyList<IPEndPoint> stunServers,
    Func<bool, CancellationToken, Task<string?>>? loginPin,
    HalyardConsolePlatform platform);

/// <summary>
/// Opens a streaming session against an already-paired console over the account route: gathers the three cloud
/// values the coordinator needs (a token, the push server, a socket), runs the rendezvous, and turns both
/// halves' failures into a result, not an exception.
///
/// <para>
/// A console reached this way serves its whole control plane (<c>/sess/init</c>, <c>/sess/ctrl</c> and the
/// control frames after them) on the 9303 association the rendezvous established, and refuses TCP 9295. So the
/// association is wrapped in a <see cref="HalyardDatagramSessionControlChannel"/> and handed to the ordinary
/// session factory.
/// </para>
/// </summary>
public sealed class HalyardAccountConsoleSession
{
    private readonly HalyardAccountGateway _gateway;
    private readonly HalyardSessionFactory _sessions;
    private readonly IHalyardRegistrationCipherResolver _cipherResolver;
    private readonly Func<IWebSocketChannel> _socketFactory;
    private readonly HalyardAccountPairingOptions _options;
    private readonly Action<HalyardPushChannel>? _observeChannel;
    private readonly EngineAccountSessionFactory? _engineSession;

    /// <param name="socketFactory">Makes the push WebSocket for one attempt. Single-use.</param>
    /// <param name="observeChannel">Called with the push channel before it runs, to watch the raw frames.</param>
    public HalyardAccountConsoleSession(
        HalyardAccountGateway gateway,
        HalyardSessionFactory sessions,
        IHalyardRegistrationCipherResolver? cipherResolver = null,
        Func<IWebSocketChannel>? socketFactory = null,
        HalyardAccountPairingOptions? options = null,
        Action<HalyardPushChannel>? observeChannel = null,
        EngineAccountSessionFactory? engineSession = null)
    {
        _engineSession = engineSession;
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _cipherResolver = cipherResolver ?? new HalyardRegistrationCipherResolver();
        _socketFactory = socketFactory ?? (() => new ClientWebSocketChannel());
        _options = options ?? new HalyardAccountPairingOptions();
        _observeChannel = observeChannel;
    }

    /// <param name="consoleHost">The console's address, which also keys its pairing record.</param>
    /// <param name="consoleDuid">The cloud device id, as the account's console list reports it. Empty for a PS4.</param>
    /// <param name="loginPinProvider">Supplies the console login passcode when the console's user is locked.</param>
    public Task<HalyardAccountSessionResult> ConnectAsync(
        string consoleHost,
        string consoleDuid,
        HalyardConsolePlatform platform,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleHost);
        return ConnectAsync(consoleHost, consoleHost, consoleDuid, platform, loginPinProvider, cancellationToken);
    }

    /// <param name="consoleId">Keys the console's pairing record.</param>
    /// <param name="consoleHost">
    /// The console's stored address, or empty for one not yet located (made from the account's list): the Rust
    /// engine's session then pairs it as it connects (<see cref="NativeStreamingSession"/>). The managed path needs
    /// an address.
    /// </param>
    public async Task<HalyardAccountSessionResult> ConnectAsync(
        string consoleId,
        string consoleHost,
        string consoleDuid,
        HalyardConsolePlatform platform,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        ArgumentNullException.ThrowIfNull(consoleHost);
        ArgumentNullException.ThrowIfNull(consoleDuid);

        // A PS4 has no id on the account: it is woken by the account's online ID and named by what it joins as.
        if (consoleDuid.Length == 0 && platform != HalyardConsolePlatform.Ps4)
        {
            throw new ArgumentException("Only a PS4 connects without the account's id for it.", nameof(consoleDuid));
        }

        // Logged first, ahead of even the signed-in check, so the trace shows the route was entered.
        _options.Log?.Invoke("account route entered");

        // Restores the session if it is only on disk; IsSignedIn is an in-memory question.
        if (!await _gateway.EnsureSignedInAsync(cancellationToken).ConfigureAwait(false))
        {
            return HalyardAccountSessionResult.Failed(
                "Sign in to your PlayStation Network account to connect through your account.");
        }

        if (_engineSession is not null)
        {
            return await OpenOnEngineAsync(consoleId, consoleHost, consoleDuid, platform, loginPinProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        if (consoleHost.Length == 0)
        {
            return HalyardAccountSessionResult.Failed(
                "This console hasn't been located yet, and connecting to it needs the Rust engine.");
        }

        HalyardDatagramRegistrationTransport? transport = null;
        HalyardPushChannel? pushChannel = null;
        try
        {
            // Announced before they are attempted: both are HTTPS to the account service and can be slow or hang.
            _options.Log?.Invoke("requesting an access token");
            string token = await _gateway.AccessTokenAsync(cancellationToken).ConfigureAwait(false);

            _options.Log?.Invoke("access token acquired; resolving the push server");
            HalyardPushServerInfo pushServer = await _gateway.Cloud
                .GetPushServerAsync(cancellationToken)
                .ConfigureAwait(false);

            _options.Log?.Invoke("push server resolved; discovering our reflexive address");

            byte[] localHashedId = HalyardLocalHashedId.Fresh();

            // Chosen before the OFFER, because the OFFER advertises the port the transport will speak from and
            // that is how the console ties the peer that offered to the peer that opens an association.
            int localPort = FreeUdpPort();

            // What the NAT presents for that port, so a console on a different network has an address it can
            // send to. Best-effort: where it fails the local candidate still stands.
            (string Address, int Port)? reflexive = null;
            StunMapping? mapping = await StunReflexiveAddress
                .DiscoverAsync(localPort, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            if (mapping is not null)
            {
                reflexive = (mapping.Reflexive.Address.ToString(), mapping.Reflexive.Port);
                _options.Log?.Invoke(
                    $"our reflexive address is {mapping.Reflexive} (for local port {localPort}), "
                    + mapping.EndpointIndependent switch
                    {
                        true => "and the NAT maps consistently, so a distant console can reach it",
                        false => "but the NAT maps per destination (symmetric) — a console on another "
                                 + "network will NOT be able to reach this address",
                        null => "NAT behaviour undetermined (only one server answered)",
                    });
            }
            else
            {
                _options.Log?.Invoke("no reflexive address discovered; offering the local candidate only");
            }
            string localAddress = HalyardDatagramRegistrationTransport.LocalAddressFor(
                IPAddress.Parse(consoleHost));

            // The account route publishes a registration seed on every session, connects included, with rgst,
            // init and ctrl on one association, so a connect registers too, on the association it then runs the
            // session over.
            HalyardRegistrationCipherResolution resolved = _cipherResolver.Resolve(platform);
            if (!resolved.Cipher.IsAvailable || resolved.ContextKey.Length != 16)
            {
                return HalyardAccountSessionResult.Failed(
                    $"The account route needs the registration constants, which are unavailable: {resolved.Source}");
            }

            var rendezvous = new HalyardAccountPairing(
                new HalyardCloudSignalingClient(_gateway.Cloud, PlatformTag(platform)),

                // Only PairAsync reaches this; a connect registers through the callback below, over the very
                // association it is about to run the session on.
                _ => throw new InvalidOperationException(
                    "A connect registers through registerFirst; this factory should never be called."),
                resolved.ContextKey,
                _options);

            // Not `await using`: the cloud session must stay joined for as long as the stream runs. Leaving it
            // ends the session the console joined, and the console tears the association down with it.
            // Ownership passes to the returned association.
            pushChannel = new HalyardPushChannel(_socketFactory());
            _observeChannel?.Invoke(pushChannel);

            HalyardAccountConnection connection = await rendezvous
                .ConnectAsync(
                    new HalyardAccountPairingRequest(
                        ConsoleId: consoleHost,
                        ConsoleHost: consoleHost,
                        ConsoleDuid: consoleDuid,
                        AccountId: _gateway.Account!.AccountId,
                        ClientDeviceId: ReadOnlyMemory<byte>.Empty,
                        Platform: platform,
                        LocalHashedId: localHashedId,
                        LocalEndpoint: (localAddress, localPort),
                        ReflexiveEndpoint: reflexive),
                    pushChannel,
                    pushServer,
                    token,
                    context =>
                    {
                        IPEndPoint consoleEndpoint = ConsoleEndpoint(context);
                        _options.Log?.Invoke(
                            $"reaching the console at {consoleEndpoint} (offered: "
                            + string.Join(", ", context.ConsoleOffer.Candidates.Select(
                                c => $"{c.Type} {c.Address}:{c.Port}"))
                            + $"); our local address {localAddress}:{localPort}");

                        transport = new HalyardDatagramRegistrationTransport(
                            consoleEndpoint,
                            context.LocalHashedId,
                            context.ConsoleHashedId,
                            new HalyardDatagramControlOptions
                            {
                                Log = _options.Log,
                                HelloAddressing = _options.HelloAddressing,
                            },
                            endpoint => new HalyardUdpDatagramTransport(endpoint, localPort));
                        return transport;
                    },
                    async (context, seed, ct) =>
                    {
                        var registration = new HalyardRegistrationClient(resolved.Cipher, transport!);
                        HalyardRegistrationResult result = await registration
                            .RegisterAsync(
                                new HalyardRegistrationRequest(
                                    consoleHost, consoleHost, _gateway.Account!.AccountId,
                                    Passcode: string.Empty,
                                    ClientDeviceId: RandomNumberGenerator.GetBytes(32),
                                    Platform: platform)
                                {
                                    AccountSeed = seed,
                                },
                                ct)
                            .ConfigureAwait(false);

                        return result.Succeeded ? null : (result.FailureReason ?? "Registration failed.");
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (!connection.Succeeded || connection.Channel is null)
            {
                await DisposeQuietlyAsync(connection.SessionLifetime).ConfigureAwait(false);
                await DisposeQuietlyAsync(transport).ConfigureAwait(false);
                await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
                return HalyardAccountSessionResult.Failed(
                    connection.FailureReason ?? "The account route did not open a control association.");
            }

            // The endpoints are informational on this path: the control plane rides the association, and the
            // stream endpoint is the second negotiated connection, which this does not open.
            var parameters = new HalyardConnectionParameters(
                ConsoleId: consoleHost,
                ControlEndpoint: new IPEndPoint(
                    IPAddress.Parse(consoleHost), HalyardDatagramRegistrationTransport.Port),
                StreamEndpoint: new IPEndPoint(
                    IPAddress.Parse(consoleHost), HalyardSessionFactory.DefaultStreamPort),
                ConnectionPath: HalyardConnectionPath.Rendezvous);

            // The A/V leg is a second negotiated connection, not the LAN stream port. Prepared lazily, when
            // the session starts streaming, because the console only offers it once the control plane is up.
            async Task<HalyardStreamTransport> PrepareStreamAsync(CancellationToken streamToken)
            {
                // The A/V leg is its own connection on its own port, and the NAT maps each port separately, so
                // it needs its own reflexive address. The port is chosen first and bound second, so the bind is
                // checked below.
                int mediaPort = FreeUdpPort();
                (string Address, int Port)? mediaReflexive = null;
                StunMapping? mediaMapping = await StunReflexiveAddress
                    .DiscoverAsync(mediaPort, TimeSpan.FromSeconds(3), streamToken).ConfigureAwait(false);
                if (mediaMapping is not null)
                {
                    mediaReflexive =
                        (mediaMapping.Reflexive.Address.ToString(), mediaMapping.Reflexive.Port);
                    _options.Log?.Invoke(
                        $"media reflexive address is {mediaMapping.Reflexive} (for local port {mediaPort})");
                }

                var socket = new UdpChannel(mediaPort, receiveBufferBytes: 4 * 1024 * 1024);
                try
                {
                    HalyardMediaEndpoint? media = connection.NegotiateMedia is null
                        ? null
                        : await connection.NegotiateMedia(mediaPort, mediaReflexive, streamToken).ConfigureAwait(false);

                    if (media is null)
                    {
                        throw new InvalidOperationException(
                            "The console did not offer a media connection, so there is no A/V path.");
                    }

                    var mediaEndpoint = new IPEndPoint(IPAddress.Parse(media.Address), media.Port);

                    // The same 88-byte prelude the control association opens with, wire-confirmed on 9297, where
                    // it precedes the first Takion byte. Run over the socket Takion will use; the transport does
                    // not own it.
                    await using (var prelude = new HalyardDatagramControlChannel(
                        new HalyardUdpDatagramTransport(socket, mediaEndpoint),
                        mediaEndpoint,
                        localHashedId,
                        media.ConsoleHashedId,
                        new HalyardDatagramControlOptions { Log = _options.Log }))
                    {
                        await prelude.EstablishAsync(streamToken).ConfigureAwait(false);
                    }

                    _options.Log?.Invoke($"media prelude established with {mediaEndpoint}");
                    return new HalyardStreamTransport(socket, mediaEndpoint);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            IStreamingSession session = _sessions.Create(
                parameters,
                new HalyardDatagramSessionControlChannel(connection.Channel),
                loginPinProvider,
                ControlPlaneDeadline,
                PrepareStreamAsync);

            // Everything the stream needs alive, disposed in the order it was built.
            return new HalyardAccountSessionResult(
                session,
                new AccountSessionResources(connection.SessionLifetime, transport, pushChannel),
                null);
        }
        catch (HalyardCloudException ex)
        {
            await DisposeQuietlyAsync(transport).ConfigureAwait(false);
            await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
            return HalyardAccountSessionResult.Failed(
                $"PlayStation Network refused the request: {ex.Message}");
        }
        catch (HttpRequestException ex)
        {
            await DisposeQuietlyAsync(transport).ConfigureAwait(false);
            await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
            return HalyardAccountSessionResult.Failed($"Couldn't reach PlayStation Network: {ex.Message}");
        }
    }

    /// <summary>
    /// The engine route: the session is the engine's, and this supplies its cloud half. The session is returned
    /// at once; when it connects it binds the control leg (with its own STUN) and runs <c>drive</c>, the same
    /// rendezvous as the managed path's with the association opened and registered on through the link. The
    /// cloud session and the push channel are handed to the session to keep until the stream ends.
    /// </summary>
    private async Task<HalyardAccountSessionResult> OpenOnEngineAsync(
        string consoleId,
        string consoleHost,
        string consoleDuid,
        HalyardConsolePlatform platform,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider,
        CancellationToken cancellationToken)
    {
        // A console made from the account's list has no address yet: the engine names the candidate it reaches.
        IPAddress address = IPAddress.Any;
        if (consoleHost.Length > 0
            && (!IPAddress.TryParse(consoleHost, out address!) || address.AddressFamily != AddressFamily.InterNetwork))
        {
            return HalyardAccountSessionResult.Failed($"'{consoleHost}' is not an IPv4 address this console was paired at.");
        }

        // Only the seed's recovery needs the constants here: the engine carries its own for the registration.
        HalyardRegistrationCipherResolution resolved = _cipherResolver.Resolve(platform);
        if (resolved.ContextKey.Length != 16)
        {
            return HalyardAccountSessionResult.Failed(
                $"The account route needs the registration constants, which are unavailable: {resolved.Source}");
        }

        IReadOnlyList<IPEndPoint> stun = await StunReflexiveAddress.ResolveServersAsync(cancellationToken).ConfigureAwait(false);
        _options.Log?.Invoke($"the Rust engine will run the account route ({stun.Count} STUN server(s) resolved)");

        string accountId = _gateway.Account!.AccountId;
        byte[] contextKey = resolved.ContextKey.ToArray();

        async Task DriveAsync(NativeRendezvousLink link, CancellationToken token)
        {
            HalyardPushChannel? pushChannel = null;
            try
            {
                _options.Log?.Invoke("requesting an access token");
                string accessToken = await _gateway.AccessTokenAsync(token).ConfigureAwait(false);
                _options.Log?.Invoke("access token acquired; resolving the push server");
                HalyardPushServerInfo pushServer = await _gateway.Cloud.GetPushServerAsync(token).ConfigureAwait(false);

                RendezvousLeg leg = link.ControlLeg;
                _options.Log?.Invoke(leg.Reflexive is { } r
                    ? $"our reflexive address is {r.Address}:{r.Port} (for local port {leg.LocalPort}), "
                      + leg.EndpointIndependent switch
                      {
                          true => "and the NAT maps consistently, so a distant console can reach it",
                          false => "but the NAT maps per destination (symmetric) — a console on another "
                                   + "network will NOT be able to reach this address",
                          null => "NAT behaviour undetermined (only one server answered)",
                      }
                    : "no reflexive address discovered; offering the local candidate only");

                string localAddress = address.Equals(IPAddress.Any)
                    ? HalyardDatagramRegistrationTransport.DefaultRouteAddress()
                    : HalyardDatagramRegistrationTransport.LocalAddressFor(address);
                var rendezvous = new HalyardAccountPairing(
                    new HalyardCloudSignalingClient(_gateway.Cloud, PlatformTag(platform)),
                    _ => throw new InvalidOperationException("A connect registers through the link, never this factory."),
                    contextKey,
                    _options);

                // Not disposed here on success: the cloud session must stay joined for as long as the stream runs.
                pushChannel = new HalyardPushChannel(_socketFactory());
                _observeChannel?.Invoke(pushChannel);

                HalyardAccountRendezvous result = await rendezvous
                    .RendezvousAsync(
                        new HalyardAccountPairingRequest(
                            ConsoleId: consoleHost.Length > 0 ? consoleHost : consoleDuid,
                            ConsoleHost: consoleHost,
                            ConsoleDuid: consoleDuid,
                            AccountId: accountId,
                            ClientDeviceId: ReadOnlyMemory<byte>.Empty,
                            Platform: platform,
                            LocalHashedId: HalyardLocalHashedId.Fresh(),
                            LocalEndpoint: (localAddress, leg.LocalPort),
                            ReflexiveEndpoint: leg.Reflexive,
                            OnlineId: _gateway.Account!.OnlineId),
                        pushChannel,
                        pushServer,
                        accessToken,
                        (context, ct) =>
                        {
                            IPEndPoint consoleEndpoint = ConsoleEndpoint(context);
                            _options.Log?.Invoke($"reaching the console at {consoleEndpoint}; our local port {leg.LocalPort}");
                            return link.BeginAsync(consoleEndpoint, context.LocalHashedId, context.ConsoleHashedId, ct);
                        },
                        (_, seed, ct) => link.RegisterAsync(seed, accountId, ct),
                        token)
                    .ConfigureAwait(false);

                if (!result.Succeeded || result.NegotiateMedia is not { } negotiate)
                {
                    await DisposeQuietlyAsync(result.SessionLifetime).ConfigureAwait(false);
                    await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
                    link.Abandon(result.FailureReason ?? "the account route did not open a control association");
                    return;
                }

                link.Proceed(
                    (media, ct) => negotiate(media.LocalPort, media.Reflexive, ct),
                    new AccountSessionResources(result.SessionLifetime, transport: null, pushChannel));
            }
            catch (HalyardCloudException ex)
            {
                await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
                link.Abandon($"PlayStation Network refused the request: {ex.Message}");
            }
            catch (HttpRequestException ex)
            {
                await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
                link.Abandon($"Couldn't reach PlayStation Network: {ex.Message}");
            }
            catch
            {
                await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
                throw;
            }
        }

        IStreamingSession session = _engineSession!(consoleId, address, DriveAsync, stun, loginPinProvider, platform);

        // The engine's association and the cloud session both belong to the session now.
        return new HalyardAccountSessionResult(session, Association: null, null);
    }

    /// <summary>
    /// Everything an account-route session needs kept alive: the cloud session membership and push loop, the
    /// association, and the push socket. Disposed newest-first.
    /// </summary>
    private sealed class AccountSessionResources(
        IAsyncDisposable? sessionLifetime,
        IAsyncDisposable? transport,
        IAsyncDisposable? pushChannel) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await DisposeQuietlyAsync(transport).ConfigureAwait(false);
            await DisposeQuietlyAsync(sessionLifetime).ConfigureAwait(false);
            await DisposeQuietlyAsync(pushChannel).ConfigureAwait(false);
        }
    }

    // What a session message's `to` calls the console. Named by the wrong family's tag, the service answers
    // 404 "Member not joined session." though the console has joined.
    private static string PlatformTag(HalyardConsolePlatform platform)
        => platform == HalyardConsolePlatform.Ps4
            ? HalyardEndpoints.LegacyPlatformTag
            : HalyardEndpoints.CurrentGenPlatformTag;

    private static async Task DisposeQuietlyAsync(IAsyncDisposable? disposable)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already on a failure path; a teardown problem must not replace the reason we got here.
        }
    }

    /// <summary>
    /// How long the control plane may take on this route. Longer than the LAN default: this console gates its
    /// control plane on the rendezvous completing, and can take about twenty seconds to send its signaling ACCEPT.
    /// </summary>
    private static readonly TimeSpan ControlPlaneDeadline = TimeSpan.FromSeconds(60);

    private static int FreeUdpPort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    /// <summary>
    /// Which of the console's offered candidates to talk to. The console offers a <c>LOCAL</c> address and a
    /// <c>STATIC</c> (reflexive) one for every connection: on the same network the local address wins, and
    /// anywhere else the reflexive one is the only way in. The interface table decides which. Do not require the
    /// local candidate to equal the host the caller passed in: off-network the caller has no reachable address
    /// to pass.
    /// </summary>
    private static IPEndPoint ConsoleEndpoint(HalyardAccountTransportContext context)
        => HalyardConsoleCandidates.Resolve(
               context.ConsoleOffer.Candidates, context.ConsoleHost, HalyardDatagramRegistrationTransport.Port)?.Endpoint
           ?? throw new InvalidOperationException(
               "The console offered no candidate address we can use, and there is no known address to fall back to.");
}
