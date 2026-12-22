using Ripcord.Core.Input;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>Guards the button-prompt position: our own badge, text inside it, never a vendor symbol set.</summary>
public class ButtonLabelTests
{
    /// <summary>
    /// The geometric shapes a console vendor's face buttons are drawn as. Their names are fine to use. The
    /// glyphs are not.
    /// </summary>
    private const string ForbiddenGlyphs = "✕✖×⨯○◯◦△▲▵□■▫◻";

    [Theory]
    [InlineData(PadFamily.Generic)]
    [InlineData(PadFamily.Vendor)]
    public void BadgeTextIsNeverAVendorGlyph(PadFamily family)
    {
        foreach (PromptButton button in Enum.GetValues<PromptButton>())
        {
            string text = ButtonLabels.BadgeText(button, family);

            Assert.False(
                text.AsSpan().IndexOfAny(ForbiddenGlyphs) >= 0,
                $"Badge text for {button} on a {family} pad is '{text}', which contains a vendor button glyph. "
                + "The badge is ours and the text inside it is a word or a letter — see ButtonLabels.");

            Assert.False(string.IsNullOrWhiteSpace(text), $"Badge text for {button} on a {family} pad is empty.");
        }
    }

    /// <summary>The API cannot produce a badge alone: one is silent to a screen reader.</summary>
    [Fact]
    public void DescribeAlwaysCarriesTheVerb()
    {
        var prompt = new InputPrompt(PromptButton.South, "Select");

        foreach (PadFamily family in Enum.GetValues<PadFamily>())
        {
            string described = ButtonLabels.Describe(prompt, family);

            Assert.Contains("Select", described, StringComparison.Ordinal);
            Assert.Contains(ButtonLabels.BadgeText(PromptButton.South, family), described, StringComparison.Ordinal);
        }
    }

    /// <summary>A stream forwards every button to the console, so no prompt is shown over one.</summary>
    [Fact]
    public void ASessionOffersNoPrompts()
        => Assert.Empty(ButtonLabels.DefaultFor(InputScopeKind.Session));

    [Theory]
    [InlineData(InputScopeKind.Chrome)]
    [InlineData(InputScopeKind.Modal)]
    public void EveryPromptHasAVerb(InputScopeKind kind)
    {
        foreach (InputPrompt prompt in ButtonLabels.DefaultFor(kind))
        {
            Assert.False(string.IsNullOrWhiteSpace(prompt.Verb), $"A {kind} prompt for {prompt.Button} has no verb.");
        }
    }

    /// <summary>Enter and Escape get no key label: a key label means "nobody would guess this".</summary>
    [Fact]
    public void OnlyTheNonObviousPromptsCarryAKeyLabel()
    {
        IReadOnlyList<InputPrompt> chrome = ButtonLabels.DefaultFor(InputScopeKind.Chrome);

        Assert.All(
            chrome.Where(p => p.Button is PromptButton.South or PromptButton.East),
            p => Assert.Null(p.KeyLabel));

        Assert.Contains(chrome, p => p.KeyLabel is not null);
    }

    /// <summary>
    /// The accept verb follows focus: only the accept button's verb changes, and the other prompts, their order
    /// and their key labels stay as the scope declared them.
    /// </summary>
    [Fact]
    public void WithAcceptVerb_ChangesOnlyTheAcceptButton()
    {
        IReadOnlyList<InputPrompt> chrome = ButtonLabels.DefaultFor(InputScopeKind.Chrome);

        IReadOnlyList<InputPrompt> onCard = ButtonLabels.WithAcceptVerb(chrome, "Wake & play");

        Assert.Equal(chrome.Count, onCard.Count);
        Assert.Equal("Wake & play", onCard.Single(p => p.Button == PromptButton.South).Verb);
        Assert.Equal(
            chrome.Where(p => p.Button != PromptButton.South),
            onCard.Where(p => p.Button != PromptButton.South));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithAcceptVerb_LeavesThePromptsAloneWithoutOne(string? verb)
    {
        IReadOnlyList<InputPrompt> chrome = ButtonLabels.DefaultFor(InputScopeKind.Chrome);

        Assert.Same(chrome, ButtonLabels.WithAcceptVerb(chrome, verb));
    }
}