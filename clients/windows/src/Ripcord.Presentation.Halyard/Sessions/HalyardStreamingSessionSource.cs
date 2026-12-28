using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.Presentation.Halyard.Sessions;

/// <summary>Builds a LAN session: the console's id (the credential store's key), its address, and the passcode prompt.</summary>
public delegate IStreamingSession LocalSessionFactory(
    string consoleId, IPAddress address, Func<bool, CancellationToken, Task<string?>>? loginPin);

/// <summary>
/// The PlayStation implementation of <see cref="IStreamingSessionSource"/>: LAN when the console is on this
/// network, the account rendezvous when it is not.
/// </summary>
public sealed class HalyardStreamingSessionSource : IStreamingSessionSource
{
    private readonly Func<IProgress<string>?, HalyardAccountConsoleSession?> _accountSession;
    private readonly Func<bool> _accountAvailable;
    private readonly Func<string, bool> _isOnThisNetwork;
    private readonly LocalSessionFactory _localSession;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string, bool>? _ps4AccountConnect;
    private readonly Func<string, bool>? _ps4LimitedTo720p;
    private readonly Action<string>? _ps4RefusedAbove720p;

    /// <summary>Why a PS4 that isn't the account's primary can't be played from elsewhere.</summary>
    internal const string NotThePrimaryPs4 =
        "PlayStation Network only reaches the PS4 activated as your primary PS4, and Ripcord last reached a "
        + "different one through your account. This one can be played on its own network.";

    /// <param name="accountSession">
    /// Built per attempt: it holds a single-use push socket. Returns null when this build has no account tier.
    /// </param>
    /// <param name="isOnThisNetwork">
    /// Whether an address is on a network this machine is attached to. Injectable for tests; the real answer
    /// comes from the interface table.
    /// </param>
    /// <param name="accountAvailable">
    /// Whether this build has an account tier, asked when choosing a route. Separate from
    /// <paramref name="accountSession"/> because deciding must not build one.
    /// </param>
    /// <param name="localSession">Builds the LAN route's sessions.</param>
    /// <param name="hasInteropConstants">Whether the engine was built with the constants a session needs.</param>
    /// <param name="now">The clock that decides whether a console was paired moments ago; the system's by default.</param>
    /// <param name="ps4AccountConnect">
    /// Told a PS4's id and whether its account-route connect succeeded. The account wakes one PS4, naming none,
    /// so a success says which PS4 that is and a failure says it may no longer be this one.
    /// </param>
    /// <param name="ps4LimitedTo720p">Whether the PS4 with this id is known to stream no higher than 720p.</param>
    /// <param name="ps4RefusedAbove720p">Told the id of a PS4 that ended a session asking for more.</param>
    public HalyardStreamingSessionSource(
        LocalSessionFactory localSession,
        Func<IProgress<string>?, HalyardAccountConsoleSession?> accountSession,
        Func<bool> accountAvailable,
        bool hasInteropConstants,
        Func<string, bool>? isOnThisNetwork = null,
        Func<DateTimeOffset>? now = null,
        Action<string, bool>? ps4AccountConnect = null,
        Func<string, bool>? ps4LimitedTo720p = null,
        Action<string>? ps4RefusedAbove720p = null)
    {
        _ps4AccountConnect = ps4AccountConnect;
        _ps4LimitedTo720p = ps4LimitedTo720p;
        _ps4RefusedAbove720p = ps4RefusedAbove720p;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _localSession = localSession ?? throw new ArgumentNullException(nameof(localSession));
        _accountSession = accountSession ?? throw new ArgumentNullException(nameof(accountSession));
        _accountAvailable = accountAvailable ?? throw new ArgumentNullException(nameof(accountAvailable));
        _isOnThisNetwork = isOnThisNetwork ?? DefaultIsOnThisNetwork;

        Availability = hasInteropConstants
            ? new StreamingAvailability(true, "bundled interop constants")
            : new StreamingAvailability(
                false,
                "Streaming needs the protocol's control-plane constants, which are normally bundled with the "
                + "build. This build omitted them (BundleInteropConstants=false).");
    }

    /// <inheritdoc />
    public StreamingAvailability Availability { get; }

    /// <inheritdoc />
    public Task<StreamingRouteChoice> ChooseRouteAsync(
        PairedConsole console, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);

        // Added from the account's list and not paired yet: only the account route can pair as it connects,
        // here or away (docs/console-flow.md, step 4). Its first connect saves the pairing, and the LAN route
        // takes over once the console is also located.
        if (string.IsNullOrEmpty(console.StoredBlob) && !string.IsNullOrEmpty(console.CloudDeviceId) && _accountAvailable())
        {
            return Task.FromResult(new StreamingRouteChoice(
                StreamingRoute.Account,
                "Pairing with this console through your account as it connects — this is its first connect."));
        }

        // Reachability is asked of the interface table, not of the console: nothing is sent before a connect.
        if (_isOnThisNetwork(console.Host))
        {
            return Task.FromResult(new StreamingRouteChoice(
                StreamingRoute.Local, "This console is on your network."));
        }

        if (console.AccountCannotWake)
        {
            return Task.FromResult(new StreamingRouteChoice(
                StreamingRoute.Local,
                "This console isn't on your network, and your account reaches a different PS4. Trying its "
                + "last known address."));
        }

        if (string.IsNullOrEmpty(console.CloudDeviceId) && !IsPs4(console))
        {
            // Paired by code, not through the account, so the cloud has no name for it. Local is the only route.
            return Task.FromResult(new StreamingRouteChoice(
                StreamingRoute.Local,
                "This console isn't on your network, and it was paired without an account — so there's no "
                + "way to reach it from here. Trying its last known address."));
        }

        if (!_accountAvailable())
        {
            return Task.FromResult(new StreamingRouteChoice(
                StreamingRoute.Local,
                "This console isn't on your network, and this build can't connect through an account. "
                + "Trying its last known address."));
        }

        return Task.FromResult(new StreamingRouteChoice(
            StreamingRoute.Account, "Connecting through your account — this console isn't on your network."));
    }

    /// <summary>
    /// A PS4 never has a <see cref="PairedConsole.CloudDeviceId"/>: the account's list holds no PS4, and the
    /// account wakes one by the account's online ID, naming no console (docs/protocol/ps5-cloud-session-api.md,
    /// "Asked for PS5s only, even for a PS4"). So the account route is open to any paired PS4.
    /// </summary>
    private static bool IsPs4(PairedConsole console)
        => console.Platform.Equals("PS4", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why a connect to a console's last address, from elsewhere, failed. Each names what a person can act on, and
    /// carries a phrase <c>FailureCopy</c> already shows as it is.
    /// </summary>
    internal static string LastAddressFailure(PairedConsole console)
        => console.AccountCannotWake
            ? "Couldn't reach this console at its last known address. " + NotThePrimaryPs4
            : string.IsNullOrEmpty(console.CloudDeviceId) && !IsPs4(console)
            ? "Couldn't reach this console at its last known address. It was paired without an account, so it "
              + "can only be reached on its own network."
            : "Couldn't reach this console at its last known address. This build cannot connect through an "
              + "account, so it can only be reached on its own network.";

    private static bool DefaultIsOnThisNetwork(string host)
        => IPAddress.TryParse(host, out IPAddress? address)
           && HalyardLocalNetwork.SharesSubnetWithLocalInterface(address);

    /// <inheritdoc />
    public async Task<IStreamingSession> OpenAsync(
        PairedConsole console,
        StreamingRoute route,
        Func<bool, CancellationToken, Task<string?>>? loginPin,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);

        if (route == StreamingRoute.Local)
        {
            if (!IPAddress.TryParse(console.Host, out IPAddress? address))
            {
                throw new InvalidOperationException(
                    $"'{console.Host}' is not an address this console can be reached at.");
            }

            IStreamingSession Open() => ForItsResolution(console, _localSession(console.Id, address, loginPin));

            // A console paired moments ago can refuse for a few seconds; such a connect tries once more.
            IStreamingSession session = FreshPairingSession.IsFresh(console.PairedUtc, _now())
                ? new FreshPairingSession(Open(), Open, progress)
                : Open();

            // From a network the console isn't on, its last address is a last resort: one try, said plainly.
            // A console the account route could serve is here only because the network changed after the
            // route was chosen, so its failure stays the transport's own.
            bool accountCouldServe = !console.AccountCannotWake
                && (!string.IsNullOrEmpty(console.CloudDeviceId) || IsPs4(console))
                && _accountAvailable();
            return _isOnThisNetwork(console.Host) || accountCouldServe
                ? session
                : new LastAddressSession(session, LastAddressFailure(console));
        }

        HalyardAccountConsoleSession? account = _accountSession(progress)
            ?? throw new InvalidOperationException(
                "This build cannot connect through an account, so this console can only be reached on its "
                + "own network.");

        if (string.IsNullOrEmpty(console.CloudDeviceId) && !IsPs4(console))
        {
            throw new InvalidOperationException(
                "This console was paired without an account, so the account service has no name for it. "
                + "Re-pair it while signed in to reach it from other networks.");
        }

        HalyardAccountSessionResult result = await account
            .ConnectAsync(
                console.Id,
                console.Host,
                console.CloudDeviceId ?? string.Empty,
                IsPs4(console) ? HalyardConsolePlatform.Ps4 : HalyardConsolePlatform.Ps5,
                loginPin,
                cancellationToken)
            .ConfigureAwait(false);

        if (!result.Succeeded || result.Session is null)
        {
            throw new InvalidOperationException(
                result.FailureReason ?? "The account service did not open a connection to this console.");
        }

        // The association outlives the handshake and must die with the stream, so the session owns it (see
        // AccountRouteSession).
        return ForItsResolution(console, new AccountRouteSession(
            result.Session,
            result.Association,
            IsPs4(console) && _ps4AccountConnect is { } tell ? connected => tell(console.Id, connected) : null));
    }

    /// <summary>A PS4's session is asked for no more than the console streams (<see cref="Ps4ResolutionSession"/>).</summary>
    private IStreamingSession ForItsResolution(PairedConsole console, IStreamingSession session)
        => IsPs4(console)
            ? new Ps4ResolutionSession(
                session,
                () => console.StreamsNoHigherThan720p || _ps4LimitedTo720p?.Invoke(console.Id) == true,
                () => _ps4RefusedAbove720p?.Invoke(console.Id))
            : session;
}
