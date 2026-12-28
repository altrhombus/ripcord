using System.Linq;
using Ripcord.Presentation.Halyard;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

public sealed class HalyardPairingTraceTests
{
    [Theory]
    [InlineData("reaching the console at 192.0.2.7:9295; our local port 50000",
                "reaching the console at <addr>:9295; our local port 50000")]
    [InlineData("candidates: Host 10.0.0.7:9303, Reflexive 203.0.113.9:40000",
                "candidates: Host <addr>:9303, Reflexive <addr>:40000")]
    [InlineData("media prelude established with [2001:db8::1]:9296",
                "media prelude established with <addr>:9296")]
    [InlineData("enabledFeatures=[remotePlay,wakeUp]", "enabledFeatures=[remotePlay,wakeUp]")]
    [InlineData("response complete (120 bytes)", "response complete (120 bytes)")]
    public void AnAddressIsReplacedAndItsPortKept(string line, string expected)
        => Assert.Equal(expected, HalyardPairingTrace.Redact(line));

    [Fact]
    public void AHardwareAddressIsReplaced()
    {
        string[] pairs = [.. Enumerable.Range(1, 6).Select(i => i.ToString("x2"))];

        Assert.Equal("woke <mac> on the LAN", HalyardPairingTrace.Redact($"woke {string.Join(':', pairs)} on the LAN"));
        Assert.Equal("woke <mac> on the LAN", HalyardPairingTrace.Redact($"woke {string.Join('-', pairs)} on the LAN"));
    }

    [Fact]
    public void AnIdentifierIsReplacedByItsLength()
    {
        string id = string.Concat(Enumerable.Repeat("a1", 16));

        Assert.Equal("left session <id:32>", HalyardPairingTrace.Redact($"left session {id}"));
    }
}
