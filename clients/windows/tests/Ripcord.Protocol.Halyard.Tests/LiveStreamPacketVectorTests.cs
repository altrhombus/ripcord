using System.Text.Json;
using System.Text.Json.Serialization;
using Ripcord.Protocol.Halyard.Common.Crypto.V1;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Pins the <b>control-plane GMAC AAD rule</b> (spec §5.5b) against captured packets: control zeroes the
/// 4-byte keystream_offset field <i>in addition to</i> the 4-byte tag, unlike A/V and input which zero only the tag.
/// <see cref="LiveStreamKeyVectorTests"/> pins the key schedule that produces the keys used here.
///
/// <para>Fixture: <c>docs/protocol/captures/stream_packet_vectors.json</c> (gitignored: real session keys and
/// packet bytes). Skips when absent.</para>
/// </summary>
public class LiveStreamPacketVectorTests
{
    private static readonly string FixturePath = LocateFixture();

    /// <summary>Every captured control packet's on-wire tag reproduces under the tag+keystream_offset AAD rule.</summary>
    [SkippableFact]
    public void ControlGmac_ReproducesCapturedTags()
    {
        var fx = LoadOrSkip();
        int checkedPackets = 0;

        foreach (var (name, dir) in fx.EnumerateDirections())
        {
            var crypto = new HalyardPacketCrypto(Hex.Bytes(dir.AesKey!), Hex.Bytes(dir.BaseIv!));
            foreach (var v in dir.Packets!)
            {
                byte[] packet = Hex.Bytes(v.Packet!);
                byte[] tag = crypto.ComputeTag(v.KeystreamOffset, packet, fx.ControlTagOffset, zeroKeystreamOffset: true);
                Assert.Equal(v.Tag, Hex.String(tag));
                checkedPackets++;
            }
        }

        Assert.True(checkedPackets > 0, "Fixture contained no packets.");
    }

    /// <summary>
    /// The negative control: zeroing only the tag, the A/V rule, must not reproduce these tags. The fixture
    /// excludes <c>keystream_offset == 0</c> packets, where the two rules are byte-identical.
    /// </summary>
    [SkippableFact]
    public void ControlGmac_TagOnlyAad_DoesNotReproduceTags()
    {
        var fx = LoadOrSkip();
        int discriminating = 0;

        foreach (var (name, dir) in fx.EnumerateDirections())
        {
            var crypto = new HalyardPacketCrypto(Hex.Bytes(dir.AesKey!), Hex.Bytes(dir.BaseIv!));
            foreach (var v in dir.Packets!)
            {
                Assert.NotEqual(0u, v.KeystreamOffset); // a zero keystream_offset would make the two rules identical
                byte[] packet = Hex.Bytes(v.Packet!);
                byte[] tagOnly = crypto.ComputeTag(v.KeystreamOffset, packet, fx.ControlTagOffset, zeroKeystreamOffset: false);
                Assert.NotEqual(v.Tag, Hex.String(tagOnly));
                discriminating++;
            }
        }

        Assert.True(discriminating > 0, "Fixture contained no discriminating packets.");
    }

    /// <summary>
    /// Loss reports (base type 0x05, tag @7, keystream_offset @0xb) follow the same rule as control, measured
    /// and not assumed. Their vectors come from a different session, with their own keys in the fixture. Both
    /// the rule and the failure of the tag-only rule are asserted.
    /// </summary>
    [SkippableFact]
    public void LossReportGmac_ReproducesCapturedTags_AndTagOnlyDoesNot()
    {
        var fx = LoadOrSkip();
        Skip.If(fx.LossReport is null, "Fixture has no loss-report section (regenerate to run).");
        var c = fx.LossReport!;
        int checkedPackets = 0;

        foreach (var dir in c.Directions!.Values)
        {
            var crypto = new HalyardPacketCrypto(Hex.Bytes(dir.AesKey!), Hex.Bytes(dir.BaseIv!));
            foreach (var v in dir.Packets!)
            {
                Assert.NotEqual(0u, v.KeystreamOffset); // else the two rules coincide and nothing is proven
                byte[] packet = Hex.Bytes(v.Packet!);

                byte[] both = crypto.ComputeTag(v.KeystreamOffset, packet, c.TagOffset, zeroKeystreamOffset: true);
                Assert.Equal(v.Tag, Hex.String(both));

                byte[] tagOnly = crypto.ComputeTag(v.KeystreamOffset, packet, c.TagOffset, zeroKeystreamOffset: false);
                Assert.NotEqual(v.Tag, Hex.String(tagOnly));
                checkedPackets++;
            }
        }

        Assert.True(checkedPackets > 0, "Fixture loss-report section contained no packets.");
    }

    private static Fixture LoadOrSkip()
    {
        Skip.IfNot(File.Exists(FixturePath),
            $"Captures-folder fixture not present ({FixturePath}). Run make_stream_packet_vectors.py to generate it.");
        var json = File.ReadAllText(FixturePath);
        return JsonSerializer.Deserialize<Fixture>(json, JsonOpts)
               ?? throw new InvalidOperationException("Fixture failed to deserialize.");
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static string LocateFixture()
    {
        string? env = Environment.GetEnvironmentVariable("RIPCORD_PACKET_FIXTURE");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
            return env;

        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 12 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "docs", "protocol", "captures", "stream_packet_vectors.json");
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.Combine(AppContext.BaseDirectory, "stream_packet_vectors.json"); // non-existent -> skip
    }

    // ---- fixture schema ----
    private sealed class Fixture
    {
        public int ControlTagOffset { get; set; } = 5;
        [JsonPropertyName("controlKeyPosOffset")] // the private fixture's key
        public int ControlKeystreamOffsetAt { get; set; } = 9;
        public Dictionary<string, DirectionVectors>? Directions { get; set; }
        [JsonPropertyName("congestion")] // the private fixture's key
        public LossReportVectors? LossReport { get; set; }

        public IEnumerable<(string Name, DirectionVectors Vectors)> EnumerateDirections()
        {
            foreach (var kv in Directions ?? [])
            {
                if (kv.Value.Packets is { Count: > 0 })
                    yield return (kv.Key, kv.Value);
            }
        }
    }

    private sealed class LossReportVectors
    {
        public int TagOffset { get; set; } = 7;
        [JsonPropertyName("keyPosOffset")] // the private fixture's key
        public int KeystreamOffsetAt { get; set; } = 0xB;
        public Dictionary<string, DirectionVectors>? Directions { get; set; }
    }

    private sealed class DirectionVectors
    {
        public string? AesKey { get; set; }
        public string? BaseIv { get; set; }
        public List<PacketVector>? Packets { get; set; }
    }

    private sealed class PacketVector
    {
        public string? Packet { get; set; }
        [JsonPropertyName("keyPos")] // the private fixture's key
        public ulong KeystreamOffset { get; set; }
        public string? Tag { get; set; }
    }
}
