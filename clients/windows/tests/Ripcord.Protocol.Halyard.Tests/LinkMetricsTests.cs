using System.Net;
using Ripcord.Core.Net.Udp;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// The MTU and round-trip values declared to the console in the launchSpec: the arithmetic that derives them
/// from measurements, and its clamps.
/// </summary>
public class LinkMetricsTests
{
    // ---- MTU ----

    [Fact]
    public void AnOrdinaryEthernetPathReproducesTheVendorValueExactly()
    {
        // 1500 - 46 = 1454, the wire-confirmed value a real client sends: the source of the 46-byte overhead.
        Assert.Equal(LinkMetrics.VendorMtu, LinkMetrics.MtuToDeclare(1500));
        Assert.Equal(1454, LinkMetrics.MtuToDeclare(1500));
    }

    [Fact]
    public void ASmallerPathIsHonoured()
    {
        // A VPN or PPPoE link below 1500 declares less than 1454.
        Assert.Equal(1400 - LinkMetrics.MtuOverheadBytes, LinkMetrics.MtuToDeclare(1400));
        Assert.Equal(1280 - LinkMetrics.MtuOverheadBytes, LinkMetrics.MtuToDeclare(1280));
    }

    [Fact]
    public void AJumboFrameLinkIsStillCappedAtTheVendorValue()
    {
        // A jumbo-frame LAN is capped at the vendor value: lower is measured, higher would be a guess.
        Assert.Equal(LinkMetrics.VendorMtu, LinkMetrics.MtuToDeclare(9000));
    }

    [Fact]
    public void AnAbsurdlySmallInterfaceMtuIsFlooredNotForwarded()
    {
        // A tunnel adapter reporting something tiny is clamped to the minimum.
        Assert.Equal(LinkMetrics.MinimumMtu, LinkMetrics.MtuToDeclare(100));
        Assert.Equal(LinkMetrics.MinimumMtu, LinkMetrics.MtuToDeclare(1));
    }

    [Fact]
    public void AnUnknownInterfaceMtuFallsBackToTheVendorValue()
    {
        // "Could not measure" declares the vendor value.
        Assert.Equal(LinkMetrics.VendorMtu, LinkMetrics.MtuToDeclare(null));
        Assert.Equal(LinkMetrics.VendorMtu, LinkMetrics.MtuToDeclare(0));
        Assert.Equal(LinkMetrics.VendorMtu, LinkMetrics.MtuToDeclare(-1));
    }

    // ---- round-trip time ----

    [Fact]
    public void TheMinimumSampleIsChosenNotTheMean()
    {
        // Each sample is network delay plus the console's own work for that reply, so the minimum is used.
        Assert.Equal(3.0, LinkMetrics.RoundTripToDeclare([12.0, 3.0, 40.0]));
    }

    [Fact]
    public void NoSamplesMeansNullRatherThanZero()
    {
        // No samples is null, not 0 ms: zero is a measurement.
        Assert.Null(LinkMetrics.RoundTripToDeclare([]));
    }

    [Fact]
    public void NonFiniteAndNegativeSamplesAreIgnored()
    {
        Assert.Equal(5.0, LinkMetrics.RoundTripToDeclare([double.NaN, -3.0, 5.0, double.PositiveInfinity]));
    }

    [Fact]
    public void AllSamplesUnusableMeansNull()
    {
        Assert.Null(LinkMetrics.RoundTripToDeclare([double.NaN, -1.0]));
    }

    [Fact]
    public void AGenuineZeroIsKept()
    {
        // A sub-millisecond LAN round trip is a measurement and survives.
        Assert.Equal(0.0, LinkMetrics.RoundTripToDeclare([0.0, 2.0]));
    }

    // ---- interface lookup ----

    [Fact]
    public void TheInterfaceLookupNeverThrowsAndSendsNothing()
    {
        // Runs during connect, so it never throws: a loopback and an unroutable address are both answered.
        int? loopback = LinkMetrics.InterfaceMtuTowards(IPAddress.Loopback);
        int? documentation = LinkMetrics.InterfaceMtuTowards(IPAddress.Parse("192.0.2.10"));

        Assert.True(loopback is null || loopback > 0);
        Assert.True(documentation is null || documentation > 0);
    }

    [Fact]
    public void WhateverTheLookupReturnsProducesAUsableMtu()
    {
        // The composed result is in range on any host, including CI.
        int declared = LinkMetrics.MtuToDeclare(LinkMetrics.InterfaceMtuTowards(IPAddress.Loopback));

        Assert.InRange(declared, LinkMetrics.MinimumMtu, LinkMetrics.VendorMtu);
    }
}
