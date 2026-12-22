using System.Linq;
using System.Text;
using System.Text.Json;
using Ripcord.Protocol.Halyard.Common.Control;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The account-route control transport, against the datagrams of a captured pairing: the codec must agree
/// with the console's own bytes about where every field sits
/// (<c>docs/protocol/ps5-session-transport.md</c>).
///
/// <para>
/// Fixture: <c>docs/protocol/captures/account_transport_vectors.json</c> (gitignored: per-session material
/// and the encrypted pairing record). Skips when absent.
/// </para>
/// </summary>
public class LiveAccountTransportVectorTests
{
    [SkippableFact]
    public void Prelude_ParsesTheCapturedInitExchange()
    {
        Fixture fx = LoadOrSkip();

        Assert.True(HalyardControlPrelude.TryParse(Hex.Bytes(fx.PreludeClientInit!), out var client));
        Assert.True(HalyardControlPrelude.TryParse(Hex.Bytes(fx.PreludeConsoleInit!), out var console));
        Assert.True(HalyardControlPrelude.TryParse(Hex.Bytes(fx.PreludeClientCookieEcho!), out var echo));

        Assert.Equal(HalyardControlPrelude.Init, client.Type);
        Assert.Equal(HalyardControlPrelude.Init, console.Type);
        Assert.Equal(HalyardControlPrelude.CookieEcho, echo.Type);

        // Each side names itself first and its peer second, so the console's view mirrors ours: the 20-byte
        // blobs are the two localHashedIds.
        Assert.Equal(client.SenderId.ToArray(), console.PeerId.ToArray());
        Assert.Equal(client.PeerId.ToArray(), console.SenderId.ToArray());

        // The pair comes back with its halves exchanged.
        Assert.Equal(client.SwappedTagPair, console.TagPair);

        // Each side announces its own token in its Init, and the echo returns the console's.
        Assert.NotEqual(0u, client.Token);
        Assert.NotEqual(0u, console.Token);
        Assert.NotEqual(client.Token, console.Token);
        Assert.Equal(console.Token, echo.Token);

        // The echo re-asserts our own identity, unchanged from the Init.
        Assert.Equal(client.SenderId.ToArray(), echo.SenderId.ToArray());
        Assert.Equal(client.PeerId.ToArray(), echo.PeerId.ToArray());
    }

    [SkippableFact]
    public void Handshake_ChunksParseWithTheExpectedTypes()
    {
        Fixture fx = LoadOrSkip();

        Assert.Equal(HalyardControlChunkType.Hello, Single(fx.HelloClient!).Type);
        Assert.Equal(HalyardControlChunkType.Cookie, Single(fx.CookieConsole!).Type);
        Assert.Equal(HalyardControlChunkType.HelloEcho, Single(fx.HelloEchoClient!).Type);
        Assert.Equal(HalyardControlChunkType.Accept, Single(fx.AcceptConsole!).Type);
        Assert.Equal(HalyardControlChunkType.Close, Single(fx.CloseConsole!).Type);
    }

    [SkippableFact]
    public void HelloEcho_RepeatsTheHelloBodyAndAppendsTheConsolesCookieRegion()
    {
        // The cookie echo: the console commits no state until it has seen its own cookie come back, so the
        // handshake is four packets.
        Fixture fx = LoadOrSkip();

        HalyardControlChunk hello = Single(fx.HelloClient!);
        HalyardControlChunk echo = Single(fx.HelloEchoClient!);
        HalyardControlChunk cookie = Single(fx.CookieConsole!);

        Assert.Equal(hello.Body.ToArray(), echo.Body[..hello.Body.Length].ToArray());

        byte[] appended = echo.Body[hello.Body.Length..].ToArray();
        Assert.Equal(cookie.Body[^appended.Length..].ToArray(), appended);
    }

    [SkippableFact]
    public void Request_IsAnAcknowledgementFollowedByTheHttpPost_InOneDatagram()
    {
        // The registration POST is two chunks in one datagram; the reader must not stop after the first.
        Fixture fx = LoadOrSkip();

        List<HalyardControlChunk> chunks = HalyardControlChunkCodec.ReadAll(Hex.Bytes(fx.RequestClient!));

        Assert.Equal(2, chunks.Count);
        Assert.Equal(HalyardControlChunkType.Ack, chunks[0].Type);
        Assert.Equal(HalyardControlChunkType.Data, chunks[1].Type);

        // The data chunk's body is a 2-byte sequence then the HTTP request itself.
        string http = Encoding.ASCII.GetString(chunks[1].Body[2..].Span);
        Assert.StartsWith("POST /sie/ps5/rp/sess/rgst HTTP/1.1\r\n", http);
    }

    [SkippableFact]
    public void Response_IsOneDataChunkCarryingTheHttpReply()
    {
        Fixture fx = LoadOrSkip();

        HalyardControlChunk response = Single(fx.ResponseConsole!);

        Assert.Equal(HalyardControlChunkType.Data, response.Type);
        string http = Encoding.ASCII.GetString(response.Body[2..].Span);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", http);

        // The existing HTTP splitter reads it: the application layer above the transport is unchanged.
        Assert.True(Common.Crypto.HalyardRegistrationMessage.TrySplitResponse(
            Encoding.ASCII.GetBytes(http), out int status, out byte[] body, out _));
        Assert.Equal(200, status);
        Assert.NotEmpty(body);
    }

    [SkippableFact]
    public void EveryCapturedDatagram_ParsesWholly_WithNothingLeftOver()
    {
        // Every byte of every datagram is accounted for by the chunk layer, so no field is the wrong width.
        Fixture fx = LoadOrSkip();

        foreach ((string name, string hex) in new[]
                 {
                     (nameof(fx.HelloClient), fx.HelloClient!),
                     (nameof(fx.CookieConsole), fx.CookieConsole!),
                     (nameof(fx.HelloEchoClient), fx.HelloEchoClient!),
                     (nameof(fx.AcceptConsole), fx.AcceptConsole!),
                     (nameof(fx.RequestClient), fx.RequestClient!),
                     (nameof(fx.ResponseConsole), fx.ResponseConsole!),
                     (nameof(fx.CloseConsole), fx.CloseConsole!),
                 })
        {
            byte[] datagram = Hex.Bytes(hex);

            int consumed = 0;
            while (consumed < datagram.Length
                   && HalyardControlChunkCodec.TryRead(datagram.AsSpan(consumed), out _, out int step))
            {
                consumed += step;
            }

            Assert.Equal(datagram.Length, consumed);
        }
    }

    // ---- fixture ------------------------------------------------------------------------------

    private static HalyardControlChunk Single(string hex)
    {
        List<HalyardControlChunk> chunks = HalyardControlChunkCodec.ReadAll(Hex.Bytes(hex));
        return Assert.Single(chunks);
    }

    [SkippableFact]
    public void Prelude_TheEchosTailReflectsTheConsolesOwnEndpoint()
    {
        // The six-byte tail once carried as [X] and sent as zeroes: it is the peer's address and port XORed
        // with the tag pair, as STUN's XOR-MAPPED-ADDRESS does with its magic cookie. Recomputed from the
        // console endpoint the captured client was sending to, it must equal the captured bytes.
        Fixture fx = LoadOrSkip();
        Skip.If(string.IsNullOrEmpty(fx.ConsoleAddress), "Fixture predates consoleAddress/consolePort.");

        Assert.True(HalyardControlPrelude.TryParse(Hex.Bytes(fx.PreludeClientCookieEcho!), out var echo));

        byte[] address = [.. fx.ConsoleAddress!.Split('.').Select(byte.Parse)];
        byte[] expected = HalyardControlPrelude.ReflectPeerEndpoint(
            address, (ushort)fx.ConsolePort, echo.TagPair);

        Assert.Equal(expected, echo.Tail.ToArray());

        // The Init carries none of it: only the echo reflects.
        Assert.True(HalyardControlPrelude.TryParse(Hex.Bytes(fx.PreludeClientInit!), out var init));
        Assert.True(init.Tail.ToArray().All(b => b == 0));
    }

    [SkippableFact]
    public void HelloEcho_ReturnsTheCookieMinusItsEightByteHeader()
    {
        // The echo is our hello body followed by the cookie's body from offset 8, not the whole body:
        // 14 + 34 = 48 and a 56-byte chunk. Returning all 42 gives 64, which the console does not accept.
        Fixture fx = LoadOrSkip();

        HalyardControlChunk hello = Assert.Single(
            HalyardControlChunkCodec.ReadAll(Hex.Bytes(fx.HelloClient!)));
        HalyardControlChunk cookie = Assert.Single(
            HalyardControlChunkCodec.ReadAll(Hex.Bytes(fx.CookieConsole!)));
        HalyardControlChunk echo = Assert.Single(
            HalyardControlChunkCodec.ReadAll(Hex.Bytes(fx.HelloEchoClient!)));

        byte[] expected = [.. hello.Body.ToArray(), .. cookie.Body.ToArray()[8..]];

        Assert.Equal(expected, echo.Body.ToArray());
        Assert.Equal(hello.Body.Length + cookie.Body.Length - 8, echo.Body.Length);
        Assert.Equal(new byte[] { 0, 0, 0, 2, 0, 0, 0, 0 }, cookie.Body.ToArray()[..8]);
    }

    private static Fixture LoadOrSkip()
    {
        string path = Locate();
        Skip.IfNot(File.Exists(path), $"no account-transport fixture at {path}");
        return JsonSerializer.Deserialize<Fixture>(File.ReadAllText(path), JsonOpts)
               ?? throw new InvalidOperationException("Fixture failed to deserialize.");
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static string Locate()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 12 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "docs", "protocol", "captures", "account_transport_vectors.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        return Path.Combine(AppContext.BaseDirectory, "account_transport_vectors.json");
    }

    private sealed class Fixture
    {
        public string? PreludeClientInit { get; set; }
        public string? PreludeConsoleInit { get; set; }
        public string? PreludeClientCookieEcho { get; set; }
        public string? ConsoleAddress { get; set; }
        public int ConsolePort { get; set; }
        public string? HelloClient { get; set; }
        public string? CookieConsole { get; set; }
        public string? HelloEchoClient { get; set; }
        public string? AcceptConsole { get; set; }
        public string? RequestClient { get; set; }
        public string? ResponseConsole { get; set; }
        public string? CloseConsole { get; set; }
    }
}
