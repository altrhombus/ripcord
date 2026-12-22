using System.Buffers.Binary;
using System.Text;

namespace Ripcord.Protocol.Halyard.Common.Crypto;

/// <summary>
/// The structural, non-secret half of registration (spec §2.0): HTTP/1.1 request framing, request-field
/// plaintext, response splitting, and parsing the console's reply into a <see cref="HalyardPairingRecord"/>.
/// The body crypto is <see cref="IHalyardRegistrationCipher"/>.
///
/// <para>The wire shape is binary- and capture-confirmed (<c>FUN_101ec050</c>/<c>FUN_101ee360</c>): the
/// request body is a random context prefix followed by the encrypted <c>Client-Type</c>/<c>Np-AccountId</c>
/// field; the response is the encrypted pairing record.</para>
/// </summary>
public static class HalyardRegistrationMessage
{
    /// <summary>Registration runs as HTTP/1.1 over TCP on this port (spec §1).</summary>
    public const int Port = 9295;

    /// <summary>The registration endpoint path for a console family (<c>FUN_101ee360</c>).</summary>
    public static string EndpointPath(HalyardConsolePlatform platform) => platform switch
    {
        HalyardConsolePlatform.Ps5 => "/sie/ps5/rp/sess/rgst",
        HalyardConsolePlatform.Ps4 => "/sie/ps4/rp/sess/rgst",
        _ => throw new ArgumentOutOfRangeException(nameof(platform)),
    };

    /// <summary>The <c>RP-Version</c> header value per family (wire-confirmed: PS5 → 1.0, PS4 → 10.0).</summary>
    public static string RpVersion(HalyardConsolePlatform platform) => platform switch
    {
        HalyardConsolePlatform.Ps5 => "1.0",
        HalyardConsolePlatform.Ps4 => "10.0",
        _ => throw new ArgumentOutOfRangeException(nameof(platform)),
    };

    /// <summary>
    /// Builds the full HTTP/1.1 registration request from the already-encrypted body and the client's own
    /// LAN address. The header set is wire-confirmed: uppercase <c>HOST</c> = the client's own IP (no port),
    /// <c>User-Agent: remoteplay Windows</c>, <c>Connection: close</c>, <c>RP-Version</c>. There is no
    /// <c>Np-AccountId</c> or <c>Content-Type</c> header; the account id travels inside the encrypted body.
    /// </summary>
    /// <param name="registrationHmacBase64">
    /// The v2 PIN-registration <c>RP-Hmac</c> (base64 of <c>HMAC-SHA256(K16_reg, PIN u32 LE)</c>,
    /// <see cref="Crypto.V2.HalyardV2Registration"/>), or <see langword="null"/> for a v1 registration, which
    /// omits the header. With it the console pairs the client as v2-capable, and the request also carries
    /// <c>RP-SupportCmd</c>. <b>[X]</b> the header encoding (base64 assumed) and its position are unconfirmed
    /// against a console.
    /// </param>
    public static byte[] BuildRequest(
        HalyardRegistrationRequest request, string clientIp, ReadOnlySpan<byte> encryptedBody,
        string? registrationHmacBase64 = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientIp);
        var head = new StringBuilder()
            .Append("POST ").Append(EndpointPath(request.Platform)).Append(" HTTP/1.1\r\n")
            .Append("HOST: ").Append(clientIp).Append("\r\n")
            .Append("User-Agent: remoteplay Windows\r\n")
            .Append("Connection: close\r\n")
            .Append("Content-Length: ").Append(encryptedBody.Length).Append("\r\n")
            .Append("RP-Version: ").Append(RpVersion(request.Platform)).Append("\r\n");

        // v2 registration sends the capability mask (120000) with the RP-Hmac; v1 sends neither.
        if (registrationHmacBase64 is not null)
        {
            head.Append("RP-SupportCmd: 120000\r\n")
                .Append("RP-Hmac: ").Append(registrationHmacBase64).Append("\r\n");
        }

        head.Append("\r\n");
        string headText = head.ToString();

        byte[] headBytes = Encoding.ASCII.GetBytes(headText);
        var buf = new byte[headBytes.Length + encryptedBody.Length];
        headBytes.CopyTo(buf, 0);
        encryptedBody.CopyTo(buf.AsSpan(headBytes.Length));
        return buf;
    }

    /// <summary>
    /// The <c>Client-Type</c> value: a fixed 64-hex-char client identifier, the same for every client
    /// (<c>FUN_101f8cc0</c>). The console validates it, so it must be verbatim. Its one home is the interop
    /// constants bundle, <c>engine/data/halyard-v1-constants.json</c>; the build generates this constant from
    /// it.
    /// </summary>
    public const string ClientTypeHex = HalyardClientTypeBundle.Hex;

    /// <summary>
    /// The plaintext of the encrypted request field (the tail of the request body): CRLF
    /// <c>Client-Type: &lt;hex&gt;</c> then <c>Np-AccountId: &lt;base64&gt;</c> lines (wire-confirmed). The
    /// account id is base64 of the numeric PSN id as a little-endian uint64.
    /// </summary>
    public static byte[] BuildRequestFieldPlaintext(HalyardRegistrationRequest request)
    {
        string body = new StringBuilder()
            .Append("Client-Type: ").Append(ClientTypeHex).Append("\r\n")
            .Append("Np-AccountId: ").Append(EncodeAccountId(request.AccountId)).Append("\r\n")
            .ToString();
        return Encoding.ASCII.GetBytes(body);
    }

    /// <summary>
    /// Splits a raw HTTP response into status code and body. Returns false if malformed or non-2xx.
    /// </summary>
    public static bool TrySplitResponse(ReadOnlySpan<byte> response, out int statusCode, out byte[] body)
        => TrySplitResponse(response, out statusCode, out body, out _);

    /// <summary>
    /// As above, and also reports the console's <c>RP-Application-Reason</c> when it sends one: a hex
    /// application code (e.g. <c>80108bff</c>, seen for more than one cause).
    /// </summary>
    public static bool TrySplitResponse(
        ReadOnlySpan<byte> response, out int statusCode, out byte[] body, out string? applicationReason)
    {
        statusCode = 0;
        body = [];
        applicationReason = null;

        int sep = IndexOf(response, "\r\n\r\n"u8);
        if (sep < 0)
            return false;

        string head = Encoding.ASCII.GetString(response[..sep]);
        string[] lines = head.Split("\r\n");
        string[] statusParts = lines[0].Split(' ', 3);
        if (statusParts.Length < 2 || !int.TryParse(statusParts[1], out statusCode))
            return false;

        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("RP-Application-Reason", StringComparison.OrdinalIgnoreCase))
            {
                applicationReason = line[(colon + 1)..].Trim();
                break;
            }
        }

        body = response[(sep + 4)..].ToArray();
        return statusCode is >= 200 and < 300;
    }

    /// <summary>
    /// Whether the registration response advertises <c>RP-SupportGcm</c>, the console's signal that it speaks
    /// the v2 control plane.
    /// </summary>
    public static bool ResponseAdvertisesGcm(ReadOnlySpan<byte> response)
    {
        int sep = IndexOf(response, "\r\n\r\n"u8);
        string head = Encoding.ASCII.GetString(sep < 0 ? response : response[..sep]);
        foreach (string line in head.Split("\r\n"))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("RP-SupportGcm", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Parses the decrypted registration response body (CRLF <c>Key: Value</c> lines) into a pairing record.
    /// Returns false if the required fields are absent.
    /// </summary>
    public static bool TryParsePairingRecord(ReadOnlySpan<byte> decryptedBody, out HalyardPairingRecord? record)
    {
        record = null;
        var fields = ParseFields(Encoding.ASCII.GetString(decryptedBody));

        // The registkey field's name gives the family, and so the control-KDF variant (PS4 = mode 0,
        // PS5 = mode 1).
        HalyardConsolePlatform platform;
        if (fields.TryGetValue("PS5-RegistKey", out string? registKeyStr))
            platform = HalyardConsolePlatform.Ps5;
        else if (fields.TryGetValue("PS4-RegistKey", out registKeyStr))
            platform = HalyardConsolePlatform.Ps4;
        else
            return false;
        if (!fields.TryGetValue("RP-Key", out string? rpKeyStr))
            return false;

        // The RegistKey field is the hex encoding of the raw registration key bytes (wire-confirmed). The 8
        // raw bytes are themselves ASCII hex digits, so the field carries 16 characters: a key whose raw bytes
        // read "1a2b3c4d" arrives as "3161326233633464" (a synthetic example; never put a real key here).
        // Store the decoded raw bytes: /sess/init re-hex-encodes them for RP-Registkey and RP-Auth encrypts
        // them zero-padded to 16. Storing the hex string double-encodes it, and the console answers 403.
        // Fall back to the raw ASCII only if the value is not valid hex.
        byte[] registrationKey = TryDecodeHex(registKeyStr.Trim(), out byte[] decodedKey)
            ? decodedKey
            : Encoding.ASCII.GetBytes(registKeyStr.Trim());

        if (!TryDecodeHex(rpKeyStr.Trim(), out byte[] companion) || companion.Length != 16)
            return false;

        int keyType = 0;
        if (fields.TryGetValue("RP-KeyType", out string? keyTypeStr))
            _ = int.TryParse(keyTypeStr.Trim(), out keyType);

        record = new HalyardPairingRecord(registrationKey, companion, keyType, platform);
        return true;
    }

    private static Dictionary<string, string> ParseFields(string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in body.Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            fields[line[..colon].Trim()] = line[(colon + 1)..].Trim('\r', ' ', '\t');
        }
        return fields;
    }

    private static string EncodeAccountId(string accountId)
    {
        // Numeric PSN id travels base64-encoded as a little-endian uint64 (wire-confirmed).
        if (ulong.TryParse(accountId, out ulong numeric))
        {
            Span<byte> le = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(le, numeric);
            return Convert.ToBase64String(le);
        }
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(accountId));
    }

    private static bool TryDecodeHex(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length % 2 != 0)
            return false;
        try
        {
            bytes = Convert.FromHexString(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
                return i;
        }
        return -1;
    }
}
