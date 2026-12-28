using System.Net;
using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Session;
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
    private readonly HalyardSessionFactory _factory;
    private readonly Func<IProgress<string>?, HalyardAccountConsoleSession?> _accountSession;
    private readonly Func<bool> _accountAvailable;
    private readonly Func<string, bool> _isOnThisNetwork;
    private readonly LocalSessionFactory? _localSession;
    private readonly Func<DateTimeOffset> _now;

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
    /// <param name="localSession">
    /// Builds the LAN route's sessions in place of <paramref name="factory"/>: the Rust engine's session, which
    /// the app always supplies. Null keeps the managed session, for the lab's comparison runs.
    /// </param>
    /// <param name="now">The clock that decides whether a console was paired moments ago; the system's by default.</param>
    public HalyardStreamingSessionSource(
        HalyardSessionFactory factory,
        Func<IProgress<string>?, HalyardAccountConsoleSession?> accountSession,
        Func<bool> accountAvailable,
        string cryptoSource,
        Func<string, bool>? isOnThisNetwork = null,
        LocalSessionFactory? localSession = null,
        Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _accountSession = accountSession ?? throw new ArgumentNullException(nameof(accountSession));
        _accountAvailable = accountAvailable ?? throw new ArgumentNullException(nameof(accountAvailable));
        _isOnThisNetwork = isOnThisNetwork ?? DefaultIsOnThisNetwork;
        _localSession = localSession;

        Availability = factory.HasRealCrypto
            ? new StreamingAvailability(true, cryptoSource)
            : new StreamingAvailability(
                false,
                "Streaming needs the protocol's control-plane constants, which are normally bundled with the "
                + "build. This build either omitted them (BundleInteropConstants=false) or has a broken "
                + $"override.{Environment.NewLine}{Environment.NewLine}Detail: {cryptoSource}");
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
        => string.IsNullOrEmpty(console.CloudDeviceId) && !IsPs4(console)
            ? "Couldn't reach this console at its last known address. It was paired without an account, so it "
              + "can only be reached on its own network."
            : "Couldn't reach this console at its last known address. This build cannot connect through an "
              + "account, so it can only be reached on its own network.";

    private static bool DefaultIsOnThisNetwork(string host)
        => IPAddress.TryParse(host, out IPAddress? address)
           && HalyardDatagramRegistrationTransport.SharesSubnetWithLocalInterface(address);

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

            IStreamingSession Open() => _localSession?.Invoke(console.Id, address, loginPin)
                ?? _factory.Create(console.Id, address, loginPinProvider: loginPin);

            // A console paired moments ago can refuse for a few seconds; such a connect tries once more.
            IStreamingSession session = FreshPairingSession.IsFresh(console.PairedUtc, _now())
                ? new FreshPairingSession(Open(), Open, progress)
                : Open();

            // From a network the console isn't on, its last address is a last resort: one try, said plainly.
            // A console the account route could serve is here only because the network changed after the
            // route was chosen, so its failure stays the transport's own.
            bool accountCouldServe = (!string.IsNullOrEmpty(console.CloudDeviceId) || IsPs4(console)) && _accountAvailable();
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
        return new AccountRouteSession(result.Session, result.Association);
    }
}
