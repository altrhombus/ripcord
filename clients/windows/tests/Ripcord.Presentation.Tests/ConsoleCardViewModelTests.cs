using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Threading;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// The console card. Per reachability, the label, the action, the glyph, the tone and connectability are
/// asserted together, so a status and an action can never disagree.
/// </summary>
public class ConsoleCardViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 5, 12, 0, 0, TimeSpan.Zero);

    private static PairedConsole Console(
        string platform = "Ps5",
        string? nickname = null,
        DateTimeOffset? lastConnected = null) =>
        new(Id: "host-id", Name: "PlayStation 5", Host: "10.0.0.7", Platform: platform, CredentialBlob: "")
        {
            Nickname = nickname,
            LastConnectedUtc = lastConnected,
        };

    private static ConsoleCardViewModel NewCard(PairedConsole? console = null) =>
        new(console ?? Console(), new ImmediateUiDispatcher(), () => Now);

    [Fact]
    public void StartsAsChecking_SoARowNeverClaimsToKnowBeforeItsProbeResolves()
    {
        ConsoleCardState state = NewCard().State;

        Assert.Equal(ConsoleReachability.Checking, state.Reachability);
        Assert.True(state.IsChecking);
        Assert.Equal("Checking…", state.StatusLabel);
        Assert.Equal(StatusTone.Unknown, state.StatusTone);
    }

    [Fact]
    public void Online_IsReadyAndConnectable()
    {
        var card = NewCard();
        card.Reachability = ConsoleReachability.Online;

        ConsoleCardState s = card.State;
        Assert.Equal("Ready", s.StatusLabel);
        Assert.Equal(StatusTone.Positive, s.StatusTone);
        Assert.Equal("Play", s.PrimaryActionLabel);
        Assert.Equal(ActionGlyph.Play, s.ActionGlyph);
        Assert.True(s.IsReachable);
        Assert.False(s.IsChecking);
    }

    [Theory]
    [InlineData(ConsoleReachability.Resting, "Rest mode")]
    [InlineData(ConsoleReachability.PreparingForRest, "Going to sleep…")]
    public void Resting_PromisesTheWakeRatherThanDemandingItFirst(ConsoleReachability reachability, string label)
    {
        // Connecting wakes a resting console, so the action promises both. Both resting states share a tone.
        var card = NewCard();
        card.Reachability = reachability;

        ConsoleCardState s = card.State;
        Assert.Equal(label, s.StatusLabel);
        Assert.Equal(StatusTone.Caution, s.StatusTone);
        Assert.Equal("Wake & play", s.PrimaryActionLabel);
        Assert.Equal(ActionGlyph.Wake, s.ActionGlyph);
        Assert.True(s.IsReachable);
    }

    [Fact]
    public void Offline_IsNeutralNotCritical_AndKeepsThePlayGlyph()
    {
        // A powered-off console is a normal state, not an error. The glyph stays Play: the card is already dimmed.
        var card = NewCard();
        card.Reachability = ConsoleReachability.Offline;

        ConsoleCardState s = card.State;
        Assert.Equal("Offline", s.StatusLabel);
        Assert.Equal(StatusTone.Neutral, s.StatusTone);
        Assert.Equal("Can't reach it", s.PrimaryActionLabel);
        Assert.Equal(ActionGlyph.Play, s.ActionGlyph);
        Assert.False(s.IsReachable);
    }

    [Fact]
    public void StatusAndActionAlwaysAgree_ForEveryReachability()
    {
        // A "cannot" status must never sit beside a "can" action.
        foreach (ConsoleReachability reachability in Enum.GetValues<ConsoleReachability>())
        {
            var card = NewCard();
            card.Reachability = reachability;
            ConsoleCardState s = card.State;

            // The labels use the player's verb: Play / Wake & play, against "Can't reach it".
            bool actionOffersPlay = s.PrimaryActionLabel.Contains("play", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(s.IsReachable, actionOffersPlay);
        }
    }

    [Fact]
    public void Details_AreTheFamily_WithoutTheAddress()
        => Assert.Equal("PS5", NewCard().State.Details);

    [Fact]
    public void Accent_ComesFromTheConsolesOwnFamily()
    {
        // A PS4 record must not be drawn with, or described as, a PS5.
        var ps4 = NewCard(Console(platform: "Ps4"));
        Assert.Equal(AccentRole.PlayStation, ps4.State.Accent);
        Assert.Equal("PS4", ps4.State.Details);
    }

    [Fact]
    public void AutomationName_IsOneSentence_NotFourFragments()
    {
        var card = NewCard(Console(nickname: "Front room"));
        card.Reachability = ConsoleReachability.Resting;

        Assert.Equal("Front room, PS5, Rest mode. Wake & play", card.State.AutomationName);
    }

    [Fact]
    public void AutomationName_TracksStatus_SoAScreenReaderIsNeverStale()
    {
        var card = NewCard();
        card.Reachability = ConsoleReachability.Online;
        Assert.Contains("Ready", card.State.AutomationName);

        card.Reachability = ConsoleReachability.Offline;
        Assert.Contains("Offline", card.State.AutomationName);
    }

    [Fact]
    public void LastConnected_IsAbsentUntilThereIsOne()
    {
        Assert.Null(NewCard().State.LastConnectedLabel);
        Assert.False(NewCard().State.HasLastConnected);

        var played = NewCard(Console(lastConnected: Now.AddMinutes(-30)));
        Assert.Equal("Played 30 min ago", played.State.LastConnectedLabel);
        Assert.True(played.State.HasLastConnected);
    }

    [Fact]
    public void Update_ReplacesTheRecordInPlace_AndEverythingDerivedFollows()
    {
        // In place, because rebuilding the list would destroy gamepad focus.
        var card = NewCard();
        card.Reachability = ConsoleReachability.Online;

        card.Update(Console(nickname: "Front room", lastConnected: Now.AddHours(-2)));

        ConsoleCardState s = card.State;
        Assert.Equal("Front room", s.DisplayName);
        Assert.Equal("Played 2 hours ago", s.LastConnectedLabel);
        Assert.Contains("Front room", s.AutomationName);

        // The live status is not part of the stored record, so a record swap must not reset it.
        Assert.Equal(ConsoleReachability.Online, s.Reachability);
    }

    [Fact]
    public void Highlight_IsPortableTruth_NotAnOpacity()
    {
        // This layer only says whether the card is highlighted. How strongly it reads is the front end's.
        var card = NewCard();
        Assert.False(card.State.IsHighlighted);

        card.IsHighlighted = true;
        Assert.True(card.State.IsHighlighted);
    }

    [Fact]
    public void SettingTheSameReachabilityTwice_ProducesNoNewState()
    {
        var card = NewCard();
        card.Reachability = ConsoleReachability.Online;
        ConsoleCardState first = card.State;

        card.Reachability = ConsoleReachability.Online;

        Assert.Same(first, card.State);
    }

    [Fact]
    public void RefreshElapsed_RecomposesWithoutAFieldChange()
    {
        // The last-played caption goes stale as the clock moves, with no field to change.
        DateTimeOffset now = Now;
        var card = new ConsoleCardViewModel(
            Console(lastConnected: Now.AddMinutes(-1)), new ImmediateUiDispatcher(), () => now);

        Assert.Equal("Played just now", card.State.LastConnectedLabel);

        now = Now.AddMinutes(30);
        card.RefreshElapsed();

        Assert.Equal("Played 31 min ago", card.State.LastConnectedLabel);
    }

    [Fact]
    public void Constructor_RejectsANullConsole()
        => Assert.Throws<ArgumentNullException>(
            () => new ConsoleCardViewModel(null!, new ImmediateUiDispatcher()));
}
