using System.Net;
using Ripcord.Core.Discovery;
using Ripcord.Core.Sessions;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Ripcord.Protocol.Halyard.Common.Crypto.V2;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.Protocol.Halyard.Session;

/// <summary>
/// Constructs direct-console <see cref="HalyardStreamingSession"/> instances. Each <c>Create</c> gets a
/// fresh, stateful session crypto and, unless the caller supplies one, a fresh TCP control channel; all
/// share the injected credential store.
///
/// <para>
/// With control secrets the real <see cref="HalyardV1SessionCrypto"/> is used; without them,
/// <see cref="PassthroughHalyardSessionCrypto"/>, whose handshake is well-formed but which a real console
/// rejects. <see cref="CreateDefault"/> takes the secrets from <see cref="HalyardControlSecretsLoader"/>.
/// </para>
/// </summary>
public sealed class HalyardSessionFactory
{
    /// <summary>Control channel (HTTP/1.1 /sess over TCP) port, wire-confirmed for v1.</summary>
    public const int DefaultControlPort = 9295;

    /// <summary>A/V stream (Takion over UDP) port, the wire-confirmed default for v1 LAN.</summary>
    public const int DefaultStreamPort = 9296;

    private readonly HalyardControlSecrets? _controlSecrets;
    private readonly IConsoleCredentialStore _credentials;

    public HalyardSessionFactory(HalyardControlSecrets? controlSecrets, IConsoleCredentialStore credentials)
    {
        _controlSecrets = controlSecrets;
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    }

    /// <summary>True when control secrets were supplied, so the real control crypto is used.</summary>
    public bool HasRealCrypto => _controlSecrets is not null;

    /// <summary>Builds the default factory: the control secrets from a local fixture when one is found,
    /// otherwise the bundled constants, and the per-user file credential store.
    /// <paramref name="cryptoSource"/> reports where the secrets came from, or why there are none.</summary>
    public static HalyardSessionFactory CreateDefault(out string cryptoSource)
    {
        HalyardControlSecrets? secrets = HalyardControlSecretsLoader.Load(out cryptoSource);
        return new HalyardSessionFactory(secrets, HalyardPairingCredentialStore.ForCurrentUser());
    }

    /// <summary>Creates a session from fully specified connection parameters, over LAN TCP.</summary>
    public IStreamingSession Create(
        HalyardConnectionParameters parameters,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider = null)
        => Create(parameters, new HalyardTcpControlChannel(), loginPinProvider);

    /// <summary>
    /// Creates a session over a control channel the caller supplies.
    ///
    /// <para>
    /// The account ("web"/no-PIN) route needs this: its console answers <c>/sess/init</c> and
    /// <c>/sess/ctrl</c> on the 9303 association that already carried <c>/sess/rgst</c> and refuses TCP
    /// 9295, so the caller passes a <see cref="HalyardDatagramSessionControlChannel"/> wrapping that
    /// association.
    /// </para>
    /// </summary>
    public IStreamingSession Create(
        HalyardConnectionParameters parameters,
        IHalyardControlChannel control,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider = null,
        TimeSpan? controlPlaneDeadline = null,
        HalyardStreamTransportFactory? streamTransportFactory = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(control);

        IHalyardSessionCrypto crypto = _controlSecrets is null
            ? new PassthroughHalyardSessionCrypto()
            : new HalyardV1SessionCrypto(_controlSecrets);

        // The v2 control plane is opt-in (RIPCORD_V2_HANDSHAKE) and needs real control secrets. The session
        // uses it only when the console's pairing selects v2 (HalyardInitSelection: RP-SupportGcm or a held
        // rolled token); otherwise it uses the v1 crypto above.
        HalyardV2SessionCrypto? v2Crypto =
            _controlSecrets is not null && V2HandshakeOptIn
                ? new HalyardV2SessionCrypto(_controlSecrets)
                : null;

        return new HalyardStreamingSession(
            parameters, control, crypto, _credentials, loginPinProvider, controlPlaneDeadline,
            streamTransportFactory, v2Crypto);
    }

    /// <summary>
    /// The opt-in for the v2 control plane (<c>RIPCORD_V2_HANDSHAKE</c>, any non-empty value). Off by default,
    /// and without it every connect uses the v1 control plane.
    /// </summary>
    public static bool V2HandshakeOptIn =>
        Environment.GetEnvironmentVariable("RIPCORD_V2_HANDSHAKE") is { Length: > 0 };

    /// <summary>Creates a session for a console reached at <paramref name="address"/> on the standard control
    /// and stream ports. <paramref name="consoleId"/> keys the credential store.
    /// <paramref name="loginPinProvider"/> supplies the console login passcode if the console is locked.</summary>
    public IStreamingSession Create(
        string consoleId,
        IPAddress address,
        ReadOnlyMemory<byte> deviceId = default,
        int controlPort = DefaultControlPort,
        int streamPort = DefaultStreamPort,
        Func<bool, CancellationToken, Task<string?>>? loginPinProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(consoleId);
        ArgumentNullException.ThrowIfNull(address);
        var parameters = new HalyardConnectionParameters(
            consoleId,
            new IPEndPoint(address, controlPort),
            new IPEndPoint(address, streamPort),
            deviceId);
        return Create(parameters, loginPinProvider);
    }
}
