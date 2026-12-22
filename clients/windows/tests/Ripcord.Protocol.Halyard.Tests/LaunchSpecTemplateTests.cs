using System.Text.Json;
using Ripcord.Core.Net.Udp;
using Ripcord.Core.Sessions;
using Ripcord.Protocol.Halyard.Session;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The launchSpec as a whole, pinned against the captured vendor template. The console rejects an
/// incomplete one silently: no SESSION_REPLY and no diagnostic.
/// </summary>
public class LaunchSpecTemplateTests
{
    private static readonly byte[] Handshake = new byte[16];

    private static JsonElement Spec(
        int w = 1920,
        int h = 1080,
        int fps = 60,
        int bitrate = 15_000,
        VideoCodec codec = VideoCodec.H264,
        DynamicRange range = DynamicRange.Sdr,
        int? mtu = null,
        double? rttMs = null)
        => JsonDocument.Parse(
            HalyardStreamingSession.BuildLaunchSpecJson(Handshake, w, h, fps, bitrate, codec, range, mtu, rttMs))
            .RootElement;

    [Fact]
    public void TopLevelKeyOrderMatchesTheVendorTemplate()
    {
        // Order is reproduced verbatim: the console is treated as order-sensitive. This is the complete
        // vendor key set.
        string[] expected =
        [
            "sessionId", "streamResolutions", "network", "slotId", "appSpecification", "konan",
            "requestGameSpecification", "userProfile", "videoCodec", "dynamicRange", "handshakeKey",
            "audioChannels",
        ];

        Assert.Equal(expected, Spec().EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public void MinFpsTracksTheRequestedFrameRate()
    {
        // The vendor sends its target frame rate here. A lower value lets the console reduce the frame rate.
        Assert.Equal(60, Spec(fps: 60).GetProperty("appSpecification").GetProperty("minFps").GetInt32());
        Assert.Equal(30, Spec(fps: 30).GetProperty("appSpecification").GetProperty("minFps").GetInt32());
    }

    [Fact]
    public void DeclaredBandwidthIsTheRequestedBitrate()
    {
        // The console's primary quality lever, confirmed on hardware: it selects a resolution rung from the
        // offered ladder to fit this number.
        Assert.Equal(5_000, Spec(bitrate: 5_000).GetProperty("network").GetProperty("bwKbpsSent").GetInt32());
    }

    [Fact]
    public void VideoCodecIsSpelledTheWayTheConsoleExpects()
    {
        Assert.Equal("avc", Spec(codec: VideoCodec.H264).GetProperty("videoCodec").GetString());
        Assert.Equal("hevc", Spec(codec: VideoCodec.Hevc).GetProperty("videoCodec").GetString());
    }

    [Fact]
    public void DynamicRangeDefaultsToSdr()
    {
        Assert.Equal("SDR", Spec().GetProperty("dynamicRange").GetString());
    }

    [Fact]
    public void HdrIsSpelledTheWayTheConsoleIsExpectedToUnderstand()
    {
        // "SDR" is wire-confirmed from a captured vendor launchSpec; "HDR" is inferred. If the console
        // declines the launchSpec, this token is the first thing to vary.
        Assert.Equal("HDR", Spec(range: DynamicRange.Hdr).GetProperty("dynamicRange").GetString());
    }

    [Fact]
    public void MeasuredMtuAndRttReachTheWire()
    {
        // mtu arrives already in declared form, so the builder forwards it untouched. Converting again would
        // subtract the IP/UDP allowance twice. LinkMetricsTests covers the conversion.
        JsonElement network = Spec(mtu: 1354, rttMs: 4.6).GetProperty("network");

        Assert.Equal(1354, network.GetProperty("mtu").GetInt32());
        Assert.Equal(5, network.GetProperty("rtt").GetInt32());   // rounded: the field is an integer
    }

    [Fact]
    public void AConfirmedMtuIsForwardedWithoutAdjustment()
    {
        // A senkusha-confirmed 1454 reaches the console as 1454.
        Assert.Equal(
            LinkMetrics.VendorMtu,
            Spec(mtu: LinkMetrics.VendorMtu).GetProperty("network").GetProperty("mtu").GetInt32());
    }

    [Fact]
    public void UnmeasuredLinkFallsBackToWhatWasHardcodedBefore()
    {
        // An unmeasurable host declares the vendor defaults.
        JsonElement network = Spec().GetProperty("network");

        Assert.Equal(LinkMetrics.VendorMtu, network.GetProperty("mtu").GetInt32());
        Assert.Equal(0, network.GetProperty("rtt").GetInt32());
    }

    [Fact]
    public void AnAbsurdRttIsClampedRatherThanForwarded()
    {
        // A stalled handshake can time a reply in the tens of seconds; the declared rtt is clamped.
        Assert.Equal(1000, Spec(rttMs: 30_000).GetProperty("network").GetProperty("rtt").GetInt32());
    }

    [Fact]
    public void ASubMillisecondLinkRoundsToZeroAndThatIsCorrect()
    {
        // A LAN can round-trip in under half a millisecond, so a measured zero is declared.
        Assert.Equal(0, Spec(rttMs: 0.4).GetProperty("network").GetProperty("rtt").GetInt32());
    }

    [Fact]
    public void YuvCoefficientIsStillSentEvenThoughTheConsoleIgnoresIt()
    {
        // Kept for vendor parity: the console encodes BT.709 regardless of this field, and the renderer reads
        // the matrix from the bitstream.
        Assert.Equal(
            "bt601",
            Spec().GetProperty("requestGameSpecification").GetProperty("yuvCoefficient").GetString());
    }

    [Fact]
    public void AudioChannelsMatchesWhatTheDecodePathActuallyHandles()
    {
        // These values are declared to the console and must match what the Opus path decodes: 48 kHz stereo
        // 16-bit at 480 samples per frame, with maxFrameDataSize 1920 = 480 x 2 channels x 2 bytes. A
        // mismatch breaks audio with nothing in the logs.
        JsonElement settings = Spec()
            .GetProperty("audioChannels")
            .GetProperty("audioChannelSettings")[0];

        Assert.Equal("opus", Spec().GetProperty("audioChannels").GetProperty("encoderType").GetString());
        Assert.Equal(48_000, settings.GetProperty("sampleRate").GetInt32());
        Assert.Equal(2, settings.GetProperty("channels").GetInt32());
        Assert.Equal(2, settings.GetProperty("sampleSize").GetInt32());          // bytes per sample => 16-bit
        Assert.Equal(480, settings.GetProperty("samplesPerFrame").GetInt32());
        Assert.Equal(
            settings.GetProperty("samplesPerFrame").GetInt32()
                * settings.GetProperty("channels").GetInt32()
                * settings.GetProperty("sampleSize").GetInt32(),
            settings.GetProperty("maxFrameDataSize").GetInt32());
    }

    [Fact]
    public void AudioChannelsIsNotParameterisedOnOurSettings()
    {
        // The same declaration whatever the video request: it mirrors a wire-confirmed vendor template.
        string atOneEnd = Spec(640, 360, 30, 5_000, VideoCodec.H264).GetProperty("audioChannels").GetRawText();
        string atTheOther = Spec(1920, 1080, 60, 40_000, VideoCodec.Hevc, DynamicRange.Hdr)
            .GetProperty("audioChannels").GetRawText();

        Assert.Equal(atOneEnd, atTheOther);
    }

    [Fact]
    public void TheWholeSpecIsValidJson()
    {
        // The template is assembled by string concatenation, so every variant must parse as JSON.
        foreach (int fps in (int[])[30, 60])
        {
            foreach ((int w, int h) in new[] { (640, 360), (1280, 720), (1920, 1080) })
            {
                Assert.Equal(JsonValueKind.Object, Spec(w, h, fps).ValueKind);
            }
        }
    }

    [Fact]
    public void HandshakeKeyIsBase64Encoded()
    {
        byte[] key = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        string? encoded = JsonDocument
            .Parse(HalyardStreamingSession.BuildLaunchSpecJson(key, 1920, 1080, 60, 15_000, VideoCodec.H264))
            .RootElement.GetProperty("handshakeKey").GetString();

        Assert.Equal(Convert.ToBase64String(key), encoded);
    }
}
