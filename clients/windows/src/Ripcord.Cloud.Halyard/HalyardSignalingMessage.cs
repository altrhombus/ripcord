using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ripcord.Cloud.Halyard;

/// <summary>One candidate a peer advertises in a signaling OFFER.</summary>
/// <param name="Type">
/// <c>LOCAL</c> (LAN address), <c>STATIC</c> (reflexive/relay address), or <c>STUN</c> (a STUN-gathered
/// reflexive candidate). Kept as the wire string so an unknown type round-trips and is ignored.
/// </param>
/// <param name="Address">The candidate address.</param>
/// <param name="Port">The candidate port. The console advertises on 9303 (the account-route port).</param>
public sealed record HalyardSignalingCandidate(string Type, string Address, int Port);

/// <summary>
/// A signaling message from the peer, recovered from the push channel. The exchange is symmetric: each side
/// sends its own OFFER carrying its own candidates, then acknowledges with RESULT and ACCEPT. The console's
/// <c>OFFER</c> is where its reachable addresses arrive.
/// </summary>
/// <param name="Action">The state-machine step: <c>OFFER</c>, <c>ACCEPT</c>, <c>RESULT</c>.</param>
/// <param name="ReqId">The request sequence number (OFFER/RESULT reqId 1, ACCEPT/RESULT reqId 2).</param>
/// <param name="FromPlatform">
/// Who sent it: <c>PROSPERO</c> (PS5), a PS4 tag, or <c>REMOTE_PLAY</c> (our own message echoed back to us over
/// the same channel, which must not be mistaken for the console's).
/// </param>
/// <param name="Candidates">The peer's advertised candidates. Empty for RESULT/ACCEPT acknowledgements.</param>
/// <param name="SessionKey">
/// The <c>skey</c>: 16 bytes when the peer has filled it in (the console's OFFER carries a real one; an
/// all-zero <c>skey</c> is what our own OFFER sends). Null when absent.
/// </param>
/// <param name="LocalHashedId">The <c>localHashedId</c>: 20 bytes in the console's OFFER. Null when absent.</param>
/// <param name="Sid">
/// The peer's own stream id for this connection. Our <c>ACCEPT</c> has to name the console's <c>sid</c> as its
/// <c>peerSid</c>.
/// </param>
/// <param name="PeerSid">The id the peer believes is ours. Zero in an OFFER, populated in an ACCEPT.</param>
public sealed record HalyardSignalingMessage(
    string Action,
    int ReqId,
    string? FromPlatform,
    IReadOnlyList<HalyardSignalingCandidate> Candidates,
    byte[]? SessionKey,
    byte[]? LocalHashedId,
    int Sid = 0,
    int PeerSid = 0)
{
    /// <summary>The dataType suffix that marks a push notification as carrying a signaling message.</summary>
    private const string SessionMessageDataType = "sessionMessage:created";

    /// <summary>The signaling channel this message must be on to be ours.</summary>
    private const string SignalingChannel = "remote_play:1";

    /// <summary>True when this is the console's OFFER, the message whose candidates are worth acting on.</summary>
    public bool IsConsoleOffer =>
        string.Equals(Action, "OFFER", StringComparison.Ordinal)
        && Candidates.Count > 0
        && !string.Equals(FromPlatform, "REMOTE_PLAY", StringComparison.Ordinal);

    /// <summary>
    /// True when the peer sent this and it expects a <c>RESULT</c> carrying its <c>reqId</c>. Both an
    /// <c>OFFER</c> and an <c>ACCEPT</c> qualify: the captured vendor client acknowledges the console's
    /// <c>ACCEPT</c> every time, and a console whose <c>ACCEPT</c> goes unacknowledged gives up with a
    /// <c>TERMINATE</c>. A <c>RESULT</c> is not itself acknowledged.
    /// </summary>
    public bool ExpectsResult =>
        (string.Equals(Action, "OFFER", StringComparison.Ordinal)
            || string.Equals(Action, "ACCEPT", StringComparison.Ordinal))
        && !string.Equals(FromPlatform, "REMOTE_PLAY", StringComparison.Ordinal);

    /// <summary>
    /// Parse one push-channel frame into a signaling message, or null when the frame is not one: a
    /// presence/members/customData notification, a message on another channel, or malformed. Null is the common
    /// case and is not an error. The frame nests a JSON document inside a string field
    /// (<c>payload = "ver=1.0, type=text, body={…}"</c>), the shape varies by action, and unknown fields are
    /// tolerated.
    /// </summary>
    public static HalyardSignalingMessage? TryParse(string pushFrame)
    {
        if (string.IsNullOrWhiteSpace(pushFrame))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(pushFrame);
            JsonElement root = doc.RootElement;

            if (!EndsWith(root, "dataType", SessionMessageDataType)
                || !root.TryGetProperty("body", out JsonElement body)
                || !body.TryGetProperty("data", out JsonElement data)
                || !data.TryGetProperty("sessionMessage", out JsonElement sessionMessage))
            {
                return null;
            }

            if (!StringEquals(sessionMessage, "channel", SignalingChannel)
                || !sessionMessage.TryGetProperty("payload", out JsonElement payloadElement))
            {
                return null;
            }

            string? inner = ExtractBody(payloadElement.GetString());
            if (inner is null)
            {
                return null;
            }

            string? fromPlatform = data.TryGetProperty("customProperties", out JsonElement custom)
                && custom.TryGetProperty("from", out JsonElement from)
                && from.TryGetProperty("platform", out JsonElement platform)
                ? platform.GetString()
                : null;

            return ParseConnRequest(inner, fromPlatform);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // A well-formed document with an element of the wrong kind: GetString on a number, TryGetProperty on
            // an array. Malformed all the same.
            return null;
        }
        catch (FormatException)
        {
            // A number too large for the type a getter reads it as.
            return null;
        }
    }

    /// <summary>Pull the JSON document out of the <c>payload</c> string's <c>body=</c> segment.</summary>
    private static string? ExtractBody(string? payload)
    {
        if (payload is null)
        {
            return null;
        }

        // The payload is "ver=1.0, type=text, body={…}": everything after the first "body=" is the JSON, which
        // may itself contain "=".
        int marker = payload.IndexOf("body=", StringComparison.Ordinal);
        return marker < 0 ? null : payload[(marker + "body=".Length)..].TrimStart();
    }

    /// <summary>
    /// The vendor emits <c>"localPeerAddr":,</c>, a key with no value, in an <c>ACCEPT</c>, which is not valid
    /// JSON. Repaired to <c>null</c> before parsing; unrepaired, the console's ACCEPT would parse to null, go
    /// unacknowledged, and be answered by the console's <c>TERMINATE</c>. Ripcord sends the same malformation in
    /// its own ACCEPT.
    /// </summary>
    private static string RepairVendorJson(string body)
        => MalformedLocalPeerAddr.Replace(body, @"""localPeerAddr"":null,");

    private static readonly Regex MalformedLocalPeerAddr =
        new(@"""localPeerAddr""\s*:\s*,", RegexOptions.Compiled);

    private static HalyardSignalingMessage? ParseConnRequest(string inner, string? fromPlatform)
    {
        using var doc = JsonDocument.Parse(RepairVendorJson(inner));
        JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("action", out JsonElement actionElement))
        {
            return null;
        }

        string action = actionElement.GetString() ?? string.Empty;
        int reqId = root.TryGetProperty("reqId", out JsonElement r) && r.TryGetInt32(out int rv) ? rv : 0;

        var candidates = new List<HalyardSignalingCandidate>();
        byte[]? skey = null;
        byte[]? hashedId = null;
        int sid = 0;
        int peerSid = 0;

        if (root.TryGetProperty("connRequest", out JsonElement conn))
        {
            skey = DecodeBase64(conn, "skey");
            hashedId = DecodeBase64(conn, "localHashedId");
            sid = conn.TryGetProperty("sid", out JsonElement sidElement) && sidElement.TryGetInt32(out int sv) ? sv : 0;
            peerSid = conn.TryGetProperty("peerSid", out JsonElement peerElement)
                      && peerElement.TryGetInt32(out int pv2) ? pv2 : 0;

            if (conn.TryGetProperty("candidate", out JsonElement candidateArray)
                && candidateArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in candidateArray.EnumerateArray())
                {
                    string? type = c.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                    string? addr = c.TryGetProperty("addr", out JsonElement a) ? a.GetString() : null;
                    int port = c.TryGetProperty("port", out JsonElement p) && p.TryGetInt32(out int pv) ? pv : 0;

                    if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(addr))
                    {
                        candidates.Add(new HalyardSignalingCandidate(type, addr, port));
                    }
                }
            }
        }

        return new HalyardSignalingMessage(action, reqId, fromPlatform, candidates, skey, hashedId, sid, peerSid);
    }

    private static byte[]? DecodeBase64(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement element) || element.GetString() is not { } value
            || value.Length == 0)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool EndsWith(JsonElement obj, string property, string suffix)
        => obj.TryGetProperty(property, out JsonElement e)
           && e.GetString() is { } s
           && s.EndsWith(suffix, StringComparison.Ordinal);

    private static bool StringEquals(JsonElement obj, string property, string expected)
        => obj.TryGetProperty(property, out JsonElement e)
           && string.Equals(e.GetString(), expected, StringComparison.Ordinal);
}
