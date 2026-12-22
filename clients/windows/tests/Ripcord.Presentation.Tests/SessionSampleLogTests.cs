using System.Globalization;
using Ripcord.Core.Sessions;
using Ripcord.Presentation.Sessions;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>The session trace's format.</summary>
public class SessionSampleLogTests
{
    private static SessionSample Sample(
        double loss = 3.4, int receiveQueue = 18, double fps = 48, int decodeMode = 2)
        => new(
            ElapsedSeconds: 12.5,
            PresentFps: fps,
            DecodeFps: fps + 1,
            LossPercent: loss,
            RttMs: 34.2,
            BitrateMbps: 14.25,
            ReceiveQueueDepth: receiveQueue,
            DecodeQueueDepth: 1,
            PipelineLatencyMs: 22.4,
            DecodeMode: decodeMode,
            HealthLevel: StreamHealthLevel.Warning);

    [Fact]
    public void EveryHeaderColumnGetsExactlyOneValue()
    {
        // A row with one field too many shifts every column after it, and the numbers still look like numbers.
        int columns = SessionSampleLog.Header.Split(',').Length;
        int values = SessionSampleLog.Row(Sample()).Split(',').Length;

        Assert.Equal(columns, values);
    }

    [Fact]
    public void TheHeaderIsTheLastLineOfThePreamble()
    {
        // So a reader can skip '#' lines and land on the header without knowing how many there are.
        IReadOnlyList<string> preamble = SessionSampleLog.Preamble("1.0", "Test GPU", "HEVC", 1920, 1080, 60, 40_000);

        Assert.Equal(SessionSampleLog.Header, preamble[^1]);
        Assert.All(preamble.Take(preamble.Count - 1), line => Assert.StartsWith("#", line, StringComparison.Ordinal));
    }

    [Fact]
    public void ThePreambleCarriesTheThresholdsTheTraceIsBeingJudgedAgainst()
    {
        // A trace read later should not need the reader to guess which build's constants produced it.
        string text = string.Join("\n", SessionSampleLog.Preamble("1.0", "Test GPU", "HEVC", 1920, 1080, 60, 40_000));

        Assert.Contains("receive_queue_busy=" + StreamHealthAssessor.ReceiveQueueBusyDepth, text, StringComparison.Ordinal);
        Assert.Contains("loss_warn=2%", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NumbersAreInvariantWhateverTheMachineSaysAboutDecimalPoints()
    {
        // Commas are the delimiter, so a comma-decimal culture would corrupt the row and it would still parse.
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            string row = SessionSampleLog.Row(Sample());

            Assert.Equal(SessionSampleLog.Header.Split(',').Length, row.Split(',').Length);
            Assert.Contains("14.25", row, StringComparison.Ordinal);
            Assert.DoesNotContain("14,25", row, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void TheReceiveQueueSurvivesAsAnInteger()
    {
        // This column must never be rounded or formatted.
        Assert.Contains(",18,", SessionSampleLog.Row(Sample(receiveQueue: 18)), StringComparison.Ordinal);
        Assert.Contains(",0,", SessionSampleLog.Row(Sample(receiveQueue: 0)), StringComparison.Ordinal);
    }

    [Fact]
    public void DecodeModeDistinguishesTheDeviceStarvedRun()
    {
        // This column tells a software-decode run apart afterwards, without relying on file labels.
        Assert.EndsWith(",0,Warning", SessionSampleLog.Row(Sample(decodeMode: 0)), StringComparison.Ordinal);
        Assert.EndsWith(",2,Warning", SessionSampleLog.Row(Sample(decodeMode: 2)), StringComparison.Ordinal);
    }

    [Fact]
    public void ARowCarriesTheConsolesTargetBesideWhatArrived()
    {
        string row = SessionSampleLog.Row(Sample() with { ConsoleTargetKbps = 14_563 });

        Assert.Contains(",14.25,14563,", row, StringComparison.Ordinal);
    }

    [Fact]
    public void ARowCarriesNothingThatIdentifiesAnyone()
    {
        // A trace is the thing most likely to be pasted into an issue. Measurements, not identity.
        string row = SessionSampleLog.Row(Sample());

        Assert.Matches(@"^[0-9.,\-]+,[A-Za-z]+$", row);
    }
}
