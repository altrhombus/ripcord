using Ripcord.Cloud.Halyard;
using Ripcord.Protocol.Halyard.Discovery;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>The candidates advertised for a connection. A wrong set fails silently: the peer never answers.</summary>
public class AccountCandidateTests
{
    private static (string, int) Local => ("10.0.0.7", 63711);

    [Fact]
    public void OffersStunStaticAndLocal_InThatOrder()
    {
        // The mapping the NAT assigned, then the same public address with our own port as a
        // port-preserving guess, then the local address.
        IReadOnlyList<HalyardCandidate> candidates =
            HalyardAccountPairing.OurCandidates(Local, ("198.51.100.202", 1298));

        Assert.Equal(["STUN", "STATIC", "LOCAL"], candidates.Select(c => c.Type));
        Assert.Equal(("198.51.100.202", 1298), (candidates[0].Address, candidates[0].Port));

        // The guess keeps the public address but our own port.
        Assert.Equal(("198.51.100.202", 63711), (candidates[1].Address, candidates[1].Port));
        Assert.Equal(("10.0.0.7", 63711), (candidates[2].Address, candidates[2].Port));
    }

    [Fact]
    public void APortPreservingNat_DoesNotProduceTwoIdenticalCandidates()
    {
        // When the NAT keeps the port, the guess equals the mapping and is not sent twice.
        IReadOnlyList<HalyardCandidate> candidates =
            HalyardAccountPairing.OurCandidates(Local, ("198.51.100.202", 63711));

        Assert.Equal(["STUN", "LOCAL"], candidates.Select(c => c.Type));
    }

    [Fact]
    public void WithNoReflexiveAddress_TheLocalOneStillStands()
    {
        // Without a reflexive address the local candidate is still offered.
        IReadOnlyList<HalyardCandidate> candidates = HalyardAccountPairing.OurCandidates(Local, reflexive: null);

        Assert.Equal(["LOCAL"], candidates.Select(c => c.Type));
    }

    [Fact]
    public void WithNothingKnown_OffersNothingRatherThanSomethingWrong()
        => Assert.Empty(HalyardAccountPairing.OurCandidates(local: null, reflexive: null));
}
