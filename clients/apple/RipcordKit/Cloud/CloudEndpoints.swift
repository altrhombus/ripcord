// Cloud endpoints and on-wire tokens (docs/protocol/ps5-cloud-session-api.md).
//
// Every string here is an interoperability fact, not a naming choice (docs/architecture.md, "Naming"): hostnames,
// paths, header names and values, platform tags, verbatim from our own captures. Do not tidy them, and do
// not change the Windows ones for the Mac: nothing has shown the service accepts anything else.

import Foundation

public enum CloudEndpoints {
    public static let token = "https://auth.api.sonyentertainmentnetwork.com/2.0/oauth/token"
    public static let authorize = "https://ca.account.sony.com/api/v1/oauth/authorize"
    public static let accountInfo = "https://vl.api.np.km.playstation.net/vl/api/v1/s2s/users/me/info"
    public static let consoleList = "https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/clients"
    public static let commands = "https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/commands"
    public static let sessions = "https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions"

    /// The push front-end *lookup*. It returns the host to open the WebSocket to; the connection itself goes
    /// there, not here. The query values are required on-wire.
    public static let pushServerAddress =
        "https://mobile-pushcl.np.communication.playstation.net/np/serveraddr?version=2.1&fields=keepAliveStatus&keepAliveStatusType=3"

    /// The path the push WebSocket upgrades on, appended to the host from the lookup.
    public static let pushNotificationPath = "/np/pushNotification"

    /// Required on a session readback: a `GET remotePlaySessions` without it is a 400 (wire-confirmed).
    public static let sessionIDsHeader = "X-PSN-SESSION-MANAGER-SESSION-IDS"

    /// The platform tag for the current-generation console in the cloud API.
    public static let currentGenPlatformTag = "PS5"

    /// The command type that triggers a streaming session on the console.
    public static let streamingCommandType = "remotePlay"

    /// The signaling channel.
    public static let signalingChannel = "remote_play:1"

    /// The `User-Agent` the vendor client sends on every cloud REST call (captured).
    public static let cloudUserAgent = "RpNetHttpUtilImpl"
}

/// The push WebSocket upgrade's required values, captured verbatim from a vendor handshake. The
/// front-end 400s an upgrade without the subprotocol and expects the `X-PSN-*` set.
///
/// They say Windows. `OsVersion` is the captured value. Whether the service would accept a Mac-shaped one
/// is [X]: nothing has tested it. The same goes for the `Windows` client type the connect command carries.
public enum PushHeaders {
    /// The subprotocol the push front-end requires; omitting it is a 400.
    public static let subProtocol = "np-pushpacket"
    public static let userAgent = "WebSocket++/0.8.2"
    public static let appType = "REMOTE_PLAY"
    public static let appVersion = "RemotePlay/1.0"
    public static let osVersion = "Windows/10.0"
    public static let protocolVersion = "2.1"
    public static let keepAliveStatusType = "3"
    /// False for the initial connect; a reconnect after a drop would set this true.
    public static let reconnection = "false"
}

/// The cloud tier's timeouts and intervals, in one place.
public enum CloudTiming {
    /// Each cloud REST request: a short request the user is waiting on, and the connect path retries.
    public static let requestTimeout: TimeInterval = 20
    /// Leaving the session when a WAN connection closes.
    public static let wanLeaveTimeout: Duration = .seconds(3)
    /// Leaving the session on the account route.
    public static let accountLeaveTimeout: Duration = .seconds(10)
    /// The WebSocket's best-effort clean close.
    public static let webSocketCloseTimeout: Duration = .seconds(2)
    /// The push keepalive when the lookup names none.
    public static let defaultKeepAlive: Duration = .seconds(10)
}
