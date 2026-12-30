using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ripcord.Cloud.Halyard;

/// <summary>An ICE-style candidate advertised in a signaling OFFER (docs/protocol/ps5-cloud-session-api.md).</summary>
public sealed record HalyardCandidate(string Type, string Address, int Port);

/// <summary>
/// The authenticated cloud REST surface for the connect flow: account info, the console list, the
/// session-manager lifecycle (create/read/leave), the wake/trigger command, and the candidate
/// signaling channel. Structure and ordering from docs/protocol/ps5-cloud-session-api.md.
/// </summary>
public sealed class HalyardCloudClient(HttpClient http, HalyardTokenProvider tokens)
{
    private readonly HttpClient _http = http;
    private readonly HalyardTokenProvider _tokens = tokens;

    public async Task<HalyardAccountInfo> GetAccountInfoAsync(CancellationToken cancellationToken)
        => await GetJsonAsync(HalyardEndpoints.AccountInfo, HalyardCloudJsonContext.Default.HalyardAccountInfo, cancellationToken).ConfigureAwait(false);

    /// <summary>Look up the push front-end host and its keepalive timing (the serveraddr call).</summary>
    public async Task<HalyardPushServerInfo> GetPushServerAsync(CancellationToken cancellationToken)
        => await GetJsonAsync(HalyardEndpoints.PushServerAddress, HalyardCloudJsonContext.Default.HalyardPushServerInfo, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<HalyardConsoleClient>> ListConsolesAsync(CancellationToken cancellationToken)
    {
        string url = $"{HalyardEndpoints.ConsoleList}?platform={HalyardEndpoints.CurrentGenPlatformTag}&includeFields=device&limit=10&offset=0";
        var response = await GetJsonAsync(url, HalyardCloudJsonContext.Default.HalyardConsoleListResponse, cancellationToken).ConfigureAwait(false);
        return response.Clients ?? [];
    }

    /// <summary>Create/join an account-scoped session; the response carries the session id.</summary>
    public async Task<HalyardCloudSession> CreateSessionAsync(string pushContextId, CancellationToken cancellationToken)
    {
        var body = new CreateSessionBody(
        [
            new CreateSessionEntry(
            [
                new CreateSessionMember(AccountId: "me", DeviceUniqueId: "me", Platform: "me", PushContexts: [new PushContextRef(pushContextId)]),
            ]),
        ]);

        var response = await SendJsonAsync(
            HttpMethod.Post, HalyardEndpoints.Sessions, body, HalyardCloudJsonContext.Default.CreateSessionBody, HalyardCloudJsonContext.Default.HalyardSessionsResponse,
            cancellationToken).ConfigureAwait(false)
            ?? throw new HalyardCloudException("Session create returned no session.");
        return response.RemotePlaySessions[0];
    }

    /// <summary>
    /// [X] Cannot succeed as written: it sends no <c>X-PSN-SESSION-MANAGER-SESSION-IDS</c> header, and the
    /// service answers a bare <c>GET remotePlaySessions</c> with a 400.
    /// </summary>
    public async Task<IReadOnlyList<HalyardCloudSession>> GetSessionsAsync(CancellationToken cancellationToken)
    {
        var response = await GetJsonAsync(HalyardEndpoints.Sessions, HalyardCloudJsonContext.Default.HalyardSessionsResponse, cancellationToken).ConfigureAwait(false);
        return response.RemotePlaySessions ?? [];
    }

    /// <summary>
    /// Read back one specific session by id. Carries the <c>X-PSN-SESSION-MANAGER-SESSION-IDS</c> header the
    /// service requires on a session read; a bare <c>GET remotePlaySessions</c> without it is a 400.
    /// </summary>
    public async Task<IReadOnlyList<HalyardCloudSession>> GetSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, HalyardEndpoints.Sessions);
        request.Headers.TryAddWithoutValidation(HalyardEndpoints.SessionIdsHeader, sessionId);

        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize(body, HalyardCloudJsonContext.Default.HalyardSessionsResponse);
        return parsed?.RemotePlaySessions ?? [];
    }

    public async Task LeaveSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        string url = $"{HalyardEndpoints.Sessions}/{sessionId}/members/me";
        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Send the wake/trigger command to the console (targeted by duid) that starts a streaming
    /// session. <c>Data1</c>/<c>Data2</c> are the ephemeral values the console encrypts the registration
    /// seed with before publishing it as <c>customData1</c>. Returns the command id.
    /// </summary>
    public async Task<string> SendConnectCommandAsync(
        string consoleDuid,
        string accountId,
        string sessionId,
        string clientType,
        (string Data1, string Data2, string Data3) seeds,
        CancellationToken cancellationToken)
    {
        // initialParams is itself a JSON string inside the command body. Fields and order match a captured
        // vendor command exactly: accountId, roomId, sessionId, clientType, data1, data2, and nothing else. The
        // v2 form adds supportCmd/protocolVer/data3 (SendRemotePlayCommandV2Async); nothing sends it. seeds.Data3
        // is unused (the command carries only two).
        //
        // Composed by hand because accountId is a JSON number, not a string: every capture shows a bare 19-digit
        // integer. The comma spacing matches the captures too. Each string is escaped through the serializer;
        // accountId falls back to a quoted form if it is not numeric.
        string accountIdJson = ulong.TryParse(accountId, out ulong numericAccountId)
            ? numericAccountId.ToString(CultureInfo.InvariantCulture)
            : JsonSerializer.Serialize(accountId, HalyardCloudJsonContext.Default.String);

        string initialParams =
            $"{{\"accountId\":{accountIdJson}, "
            + "\"roomId\":0, "
            + $"\"sessionId\":{JsonSerializer.Serialize(sessionId, HalyardCloudJsonContext.Default.String)}, "
            + $"\"clientType\":{JsonSerializer.Serialize(clientType, HalyardCloudJsonContext.Default.String)}, "
            + $"\"data1\":{JsonSerializer.Serialize(seeds.Data1, HalyardCloudJsonContext.Default.String)}, "
            + $"\"data2\":{JsonSerializer.Serialize(seeds.Data2, HalyardCloudJsonContext.Default.String)}}}";

        var body = new CommandBody(new CommandDetail(
            Platform: HalyardEndpoints.CurrentGenPlatformTag,
            Duid: consoleDuid,
            CommandType: HalyardEndpoints.StreamingCommandType,
            Parameters: new CommandParameters(initialParams),
            MessageDestination: "SQS"));

        var response = await SendJsonAsync(
            HttpMethod.Post, HalyardEndpoints.Commands, body, HalyardCloudJsonContext.Default.CommandBody, HalyardCloudJsonContext.Default.HalyardCommandResponse,
            cancellationToken).ConfigureAwait(false)
            ?? throw new HalyardCloudException("Connect command returned no commandId.");
        return response.CommandId;
    }

    /// <summary>
    /// Wake the account's previous-generation console into a session, its counterpart of
    /// <see cref="SendConnectCommandAsync"/>. Captured once, in our own capture of the vendor client adding a PS4
    /// found by search: no <c>commands</c> call, and in its place this one, to the profile service the <c>asm</c>
    /// lookup names, addressed by the account's online id and carrying the same <c>data1</c>/<c>data2</c>.
    ///
    /// <para>
    /// It names no console: which PS4 answers when an account has two is <c>[X]</c>. The caller learns the one
    /// that did from the member that joins. The body is composed by hand to match the capture byte for byte,
    /// including the space after two of its colons; whether the service cares is <c>[X]</c>.
    /// </para>
    /// </summary>
    public async Task WakeLegacyConsoleAsync(
        string onlineId,
        string sessionId,
        string clientType,
        (string Data1, string Data2) seeds,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(onlineId);

        string profileBase = await UserProfileBaseAsync(cancellationToken).ConfigureAwait(false);
        string url = $"{profileBase.TrimEnd('/')}/v1/users/{Uri.EscapeDataString(onlineId)}/remoteConsole/wakeUp"
            + $"?platform={HalyardEndpoints.LegacyPlatformTag}";

        string body =
            "{\"dataTypeSuffix\":\"remotePlay\",\"data\":{\"roomId\": 0,"
            + $"\"sessionId\":{JsonSerializer.Serialize(sessionId, HalyardCloudJsonContext.Default.String)},"
            + $"\"clientType\": {JsonSerializer.Serialize(clientType, HalyardCloudJsonContext.Default.String)},"
            + $"\"data1\":{JsonSerializer.Serialize(seeds.Data1, HalyardCloudJsonContext.Default.String)},"
            + $"\"data2\":{JsonSerializer.Serialize(seeds.Data2, HalyardCloudJsonContext.Default.String)},"
            // supportCmd/protocolVer: the current vendor client carries them here; an older capture did not.
            // Named scheme 130000 is what the registration request also announces (RP-SupportCmd). [X].
            + $"\"supportCmd\":{JsonSerializer.Serialize(HalyardEndpoints.LegacyWakeSupportCmd, HalyardCloudJsonContext.Default.String)},"
            + $"\"protocolVer\":{JsonSerializer.Serialize(HalyardEndpoints.LegacyWakeProtocolVersion, HalyardCloudJsonContext.Default.String)}}}}}";

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The signed-in account's profile, asked for its avatar alone, as the service's raw JSON
    /// (docs/protocol/ps5-cloud-session-api.md, "Account/identity and profile lookups").
    /// </summary>
    public async Task<string> GetUserProfileJsonAsync(string onlineId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(onlineId);

        string profileBase = await UserProfileBaseAsync(cancellationToken).ConfigureAwait(false);
        string url = $"{profileBase.TrimEnd('/')}/v1/users/{Uri.EscapeDataString(onlineId)}/profile"
            + "?fields=avatarUrl&avatarUrlScheme=secure";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the account's avatar image is, or null when the profile names none we will fetch: the address
    /// must be https on a PlayStation host, since the caller downloads it.
    /// </summary>
    public async Task<Uri?> GetAvatarUrlAsync(string onlineId, CancellationToken cancellationToken)
    {
        string json = await GetUserProfileJsonAsync(onlineId, cancellationToken).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("avatarUrl", out JsonElement url)
                && url.ValueKind == JsonValueKind.String
                && Uri.TryCreate(url.GetString(), UriKind.Absolute, out Uri? parsed)
                && IsAvatarHost(parsed))
            {
                return parsed;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>Https, on a host under <c>playstation.net</c> or <c>playstation.com</c>.</summary>
    public static bool IsAvatarHost(Uri address)
        => address.Scheme == Uri.UriSchemeHttps
            && (address.Host.EndsWith(".playstation.net", StringComparison.OrdinalIgnoreCase)
                || address.Host.EndsWith(".playstation.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The profile service's base URL, from the <c>asm</c> lookup (the captured client asks before every wake).
    /// </summary>
    private async Task<string> UserProfileBaseAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, HalyardEndpoints.UserProfileBaseLookup);
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("url", out JsonElement url)
                && url.GetString() is { Length: > 0 } value
                && Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed)
                && parsed.Scheme == Uri.UriSchemeHttps)
            {
                return value;
            }
        }
        catch (JsonException)
        {
        }

        throw new HalyardCloudException("The profile service's address lookup answered without an address.", body);
    }

    /// <summary>
    /// Send the v2 <c>remotePlay</c> command: the v1 <see cref="SendConnectCommandAsync"/> plus three
    /// <c>initialParams</c> fields that the v2 session flow carries and v1 pairing does not: <c>data3</c> (open
    /// <c>[X]</c>: a third client ephemeral, read as a companion key and confirmed by no capture),
    /// <c>supportCmd</c> and <c>protocolVer</c>. No caller outside the tests: the app sends the v1 form. Field order
    /// and comma spacing match our own single-session v2 capture exactly (accountId, roomId, sessionId,
    /// clientType, data1, data2, supportCmd, protocolVer, data3). accountId is a bare JSON number, as in the v1
    /// method.
    /// </summary>
    public async Task<string> SendRemotePlayCommandV2Async(
        string consoleDuid,
        string accountId,
        string sessionId,
        string clientType,
        (string Data1, string Data2, string Data3) seeds,
        CancellationToken cancellationToken,
        string supportCmd = HalyardEndpoints.V2SupportCmd,
        string protocolVersion = HalyardEndpoints.V2ProtocolVersion)
    {
        string accountIdJson = ulong.TryParse(accountId, out ulong numericAccountId)
            ? numericAccountId.ToString(CultureInfo.InvariantCulture)
            : JsonSerializer.Serialize(accountId, HalyardCloudJsonContext.Default.String);

        string S(string v) => JsonSerializer.Serialize(v, HalyardCloudJsonContext.Default.String);
        string initialParams =
            $"{{\"accountId\":{accountIdJson}, "
            + "\"roomId\":0, "
            + $"\"sessionId\":{S(sessionId)}, "
            + $"\"clientType\":{S(clientType)}, "
            + $"\"data1\":{S(seeds.Data1)}, "
            + $"\"data2\":{S(seeds.Data2)},"
            + $"\"supportCmd\":{S(supportCmd)},"
            + $"\"protocolVer\":{S(protocolVersion)}, "
            + $"\"data3\":{S(seeds.Data3)}}}";

        var body = new CommandBody(new CommandDetail(
            Platform: HalyardEndpoints.CurrentGenPlatformTag,
            Duid: consoleDuid,
            CommandType: HalyardEndpoints.StreamingCommandType,
            Parameters: new CommandParameters(initialParams),
            MessageDestination: "SQS"));

        var response = await SendJsonAsync(
            HttpMethod.Post, HalyardEndpoints.Commands, body, HalyardCloudJsonContext.Default.CommandBody, HalyardCloudJsonContext.Default.HalyardCommandResponse,
            cancellationToken).ConfigureAwait(false)
            ?? throw new HalyardCloudException("v2 remotePlay command returned no commandId.");
        return response.CommandId;
    }

    /// <summary>
    /// Send a signaling OFFER (candidate list) to the console over the session's message channel.
    ///
    /// <para>
    /// A session offers more than one connection, and each needs its own <paramref name="sid"/> and
    /// <paramref name="reqId"/>: the console takes our id for a leg from this message, so two offers both
    /// claiming stream 1 collide. The captured client numbers them 1 and 2, with reqIds 1 and 3.
    /// </para>
    /// </summary>
    public async Task SendOfferAsync(
        string sessionId,
        string accountId,
        string consoleDuid,
        IReadOnlyList<HalyardCandidate> candidates,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte> localHashedId = default,
        int reqId = 1,
        int sid = 1,
        string recipientPlatform = HalyardEndpoints.CurrentGenPlatformTag)
    {
        // Field for field against our own capture of one OFFER, with two deliberate differences noted below.
        // `skey` is 16 zero bytes at this stage and `mappedAddr` is the literal "0.0.0.0": both verified, not
        // placeholders to fix.
        var offer = new OfferBody(
            Action: "OFFER",
            ReqId: reqId,
            Error: 0,
            ConnRequest: new OfferConnRequest(
                Sid: sid,
                PeerSid: 0,
                Skey: Convert.ToBase64String(new byte[16]),
                NatType: 2,
                Candidate: [.. candidates.Select(c => new OfferCandidate(
                    Type: c.Type, Addr: c.Address, MappedAddr: "0.0.0.0", Port: c.Port, MappedPort: 0))],

                // Empty in the capture too: the vendor sends the key with no value; it does not omit it.
                DefaultRouteMacAddr: string.Empty,
                LocalPeerAddr: new PeerAddress(accountId, "REMOTE_PLAY"),

                // Sent when the caller supplies one, empty otherwise. The 9303 control prelude names both peers
                // by the ids they published here, so this value and the prelude's must agree. The vendor's own
                // derivation is [X] (see HalyardLocalHashedId).
                LocalHashedId: localHashedId.IsEmpty ? string.Empty : Convert.ToBase64String(localHashedId.Span)));
        string offerBody = JsonSerializer.Serialize(offer, HalyardCloudJsonContext.Default.OfferBody);

        var body = Envelope($"ver=1.0, type=text, body={offerBody}", accountId, consoleDuid, recipientPlatform);

        string url = $"{HalyardEndpoints.Sessions}/{sessionId}/sessionMessage";
        await PostWithoutReplyAsync(url, body, HalyardCloudJsonContext.Default.SignalingEnvelope, cancellationToken)
            .ConfigureAwait(false);
    }


    /// <summary>
    /// Acknowledge a message the peer sent. Every signaling message is answered by a <c>RESULT</c> carrying the
    /// sender's <c>reqId</c>; a negotiation that skips them stalls.
    /// </summary>
    public Task SendResultAsync(
        string sessionId, string accountId, string consoleDuid, int reqId, CancellationToken cancellationToken,
        string recipientPlatform = HalyardEndpoints.CurrentGenPlatformTag)
        => SendSignalingAsync(
            sessionId, accountId, consoleDuid,
            "{\"action\":\"RESULT\",\"reqId\":" + reqId + ",\"error\":0,\"connRequest\":{}}",
            recipientPlatform, cancellationToken);

    /// <summary>
    /// Answer the console's OFFER: we accept the path, naming its stream id as our <c>peerSid</c>.
    ///
    /// <para>
    /// The candidate in an ACCEPT describes the selected pair. The captured client puts the console's address and
    /// port in <c>addr</c>/<c>port</c> and its own in <c>mappedAddr</c>/<c>mappedPort</c>, the opposite of an
    /// OFFER's candidate.
    /// </para>
    ///
    /// <para>
    /// The body is hand-built and deliberately malformed. The vendor's own client emits
    /// <c>"localPeerAddr":,</c>, a key with no value, which is not valid JSON, and the console accepts it. PSN
    /// never parses it: the whole <c>body=</c> is an opaque string inside the payload it relays. Do not tidy
    /// this.
    /// </para>
    /// </summary>
    public Task SendAcceptAsync(
        string sessionId,
        string accountId,
        string consoleDuid,
        int reqId,
        int sid,
        int peerSid,
        HalyardCandidate consoleCandidate,
        string localAddress,
        int localPort,
        CancellationToken cancellationToken,
        string recipientPlatform = HalyardEndpoints.CurrentGenPlatformTag)
    {
        ArgumentNullException.ThrowIfNull(consoleCandidate);

        string candidate =
            "{\"type\":\"" + consoleCandidate.Type + "\",\"addr\":\"" + consoleCandidate.Address
            + "\",\"mappedAddr\":\"" + localAddress + "\",\"port\":" + consoleCandidate.Port
            + ",\"mappedPort\":" + localPort + "}";

        string body =
            "{\"action\":\"ACCEPT\",\"reqId\":" + reqId + ",\"error\":0,\"connRequest\":{\"sid\":" + sid
            + ",\"peerSid\":" + peerSid + ",\"skey\":\"" + Convert.ToBase64String(new byte[16])
            + "\",\"natType\":0,\"candidate\":[" + candidate
            + "],\"defaultRouteMacAddr\":\"\",\"localPeerAddr\":,\"localHashedId\":\"\"}}";

        return SendSignalingAsync(sessionId, accountId, consoleDuid, body, recipientPlatform, cancellationToken);
    }

    /// <summary>Post one signaling body on the session's message channel.</summary>
    private Task SendSignalingAsync(
        string sessionId, string accountId, string consoleDuid, string body, string recipientPlatform,
        CancellationToken cancellationToken)
    {
        var envelope = Envelope($"ver=1.0, type=text, body={body}", accountId, consoleDuid, recipientPlatform);
        string url = $"{HalyardEndpoints.Sessions}/{sessionId}/sessionMessage";
        return PostWithoutReplyAsync(url, envelope, HalyardCloudJsonContext.Default.SignalingEnvelope, cancellationToken);
    }

    /// <summary>The session-message wrapper every signaling body travels in, addressed to the console.</summary>
    private static SignalingEnvelope Envelope(
        string payload, string accountId, string consoleDuid, string recipientPlatform) => new(
        Channel: HalyardEndpoints.SignalingChannel,
        Payload: payload,
        To: [new SignalingRecipient(accountId, consoleDuid, recipientPlatform)]);

    // ---- transport helpers ----

    private async Task<T> GetJsonAsync<T>(string url, JsonTypeInfo<T> info, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, info) ?? throw new HalyardCloudException($"Empty/invalid response from {url}.", body);
    }

    /// <summary>Send a body and read the reply. A null <paramref name="responseInfo"/> expects no reply worth reading.</summary>
    private async Task<TResponse?> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method, string url, TRequest body, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse>? responseInfo,
        CancellationToken cancellationToken)
        where TResponse : class
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, requestInfo), Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (responseInfo is null)
        {
            return null;
        }

        string responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(responseBody, responseInfo);
    }

    /// <summary>
    /// A post whose reply is not read: the session-message posts, which answer with nothing or with nothing we use.
    /// The reply is left unread, so an unexpected non-JSON one cannot fail the send.
    /// </summary>
    private Task PostWithoutReplyAsync<TRequest>(
        string url, TRequest body, JsonTypeInfo<TRequest> requestInfo, CancellationToken cancellationToken)
        => SendJsonAsync<TRequest, HalyardCommandResponse>(HttpMethod.Post, url, body, requestInfo, null, cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string token = await _tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Sent on every captured vendor cloud call: a required on-wire value. Set per request because this type
        // does not own the HttpClient it is given.
        request.Headers.TryAddWithoutValidation("User-Agent", HalyardEndpoints.CloudUserAgent);

        HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NoContent)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Dispose();
            throw new HalyardCloudException($"{request.Method} {request.RequestUri} failed ({(int)response.StatusCode}).", body);
        }

        return response;
    }
}
