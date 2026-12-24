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
/// control frames after them) on the 9303 association the rendezvous established, and refuses TCP 9295.
/// </para>
/// </summary>
public sealed class HalyardAccountConsoleSession
{
    private readonly HalyardAccountGateway _gateway;
    private readonly IHalyardRegistrationConstantsResolver _constantsResolver;
    private readonly Func<IWebSocketChannel> _socketFactory;
    private readonly HalyardAccountPairingOptions _options;
    private readonly Action<HalyardPushChannel>? _observeChannel;
    private readonly EngineAccountSessionFactory _engineSession;

    /// <param name="socketFactory">Makes the push WebSocket for one attempt. Single-use.</param>
    /// <param name="observeChannel">Called with the push channel before it runs, to watch the raw frames.</param>
    public HalyardAccountConsoleSession(
        HalyardAccountGateway gateway,
        EngineAccountSessionFactory engineSession,
        IHalyardRegistrationConstantsResolver? constantsResolver = null,
        Func<IWebSocketChannel>? socketFactory = null,
        HalyardAccountPairingOptions? options = null,
        Action<HalyardPushChannel>? observeChannel = null)
    {
        _engineSession = engineSession ?? throw new ArgumentNullException(nameof(engineSession));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _constantsResolver = constantsResolver ?? new HalyardRegistrationConstantsResolver();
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
    /// The console's stored address, or empty for one not yet located (made from the account's list): the
    /// session then pairs it as it connects (<see cref="NativeStreamingSession"/>).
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

        return await OpenOnEngineAsync(consoleId, consoleHost, consoleDuid, platform, loginPinProvider, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The session is the engine's, and this supplies its cloud half. The session is returned at once; when it
    /// connects it binds the control leg (with its own STUN) and runs <c>drive</c>: the rendezvous, with the
    /// association opened and registered on through the link. The cloud session and the push channel are handed
    /// to the session to keep until the stream ends.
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
        HalyardRegistrationConstants resolved = _constantsResolver.Resolve(platform);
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
                    ? HalyardLocalNetwork.DefaultRouteAddress()
                    : HalyardLocalNetwork.LocalAddressFor(address);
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
                    new AccountSessionResources(result.SessionLifetime, pushChannel));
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

        IStreamingSession session = _engineSession(consoleId, address, DriveAsync, stun, loginPinProvider, platform);

        // The engine's association and the cloud session both belong to the session now.
        return new HalyardAccountSessionResult(session, Association: null, null);
    }

    /// <summary>
    /// Everything an account-route session needs kept alive: the cloud session membership and push loop, and
    /// the push socket.
    /// </summary>
    private sealed class AccountSessionResources(
        IAsyncDisposable? sessionLifetime,
        IAsyncDisposable? pushChannel) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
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
    /// Which of the console's offered candidates to talk to. The console offers a <c>LOCAL</c> address and a
    /// <c>STATIC</c> (reflexive) one for every connection: on the same network the local address wins, and
    /// anywhere else the reflexive one is the only way in. The interface table decides which. Do not require the
    /// local candidate to equal the host the caller passed in: off-network the caller has no reachable address
    /// to pass.
    /// </summary>
    private static IPEndPoint ConsoleEndpoint(HalyardAccountTransportContext context)
        => HalyardConsoleCandidates.Resolve(
               context.ConsoleOffer.Candidates, context.ConsoleHost, HalyardLocalNetwork.Port)?.Endpoint
           ?? throw new InvalidOperationException(
               "The console offered no candidate address we can use, and there is no known address to fall back to.");
}
