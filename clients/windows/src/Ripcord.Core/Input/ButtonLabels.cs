namespace Ripcord.Core.Input;

/// <summary>Which family of pad is in the user's hands, for labelling purposes only.</summary>
public enum PadFamily
{
    /// <summary>Anything reporting through GameInput/XInput, and the assumption before a pad identifies itself.</summary>
    Generic,

    /// <summary>A pad on our own raw-HID engine, whose face buttons are named rather than lettered.</summary>
    Vendor,
}

/// <summary>A face button a prompt can refer to. Positional, never by any vendor's name for it.</summary>
public enum PromptButton
{
    South,
    East,
    West,
    North,
}

/// <summary>
/// One thing the user can do right now: a button, what it does, and optionally the key that does the same.
/// </summary>
/// <param name="Button">The face button, positionally.</param>
/// <param name="Verb">What it does here: "Select", "Back", "Options". Always shown; see <see cref="ButtonLabels"/>.</param>
/// <param name="KeyLabel">
/// The keyboard equivalent, only where it is not obvious. Null for the obvious ones (Enter selects, Escape
/// goes back).
/// </param>
public readonly record struct InputPrompt(PromptButton Button, string Verb, string? KeyLabel = null);

/// <summary>
/// What a button prompt says. The badge is ours and holds a word or a letter, never a vendor symbol or a
/// symbol font containing one: a vendor pad's face buttons are named, everything else is lettered A/B/X/Y.
/// The verb always accompanies the badge ("Cross · Select"); there is no way to render one without the other.
/// </summary>
public static class ButtonLabels
{
    /// <summary>The text inside the badge. For a vendor pad, the name of the shape, never a drawing of it.</summary>
    public static string BadgeText(PromptButton button, PadFamily family) => family switch
    {
        PadFamily.Vendor => button switch
        {
            PromptButton.South => "Cross",
            PromptButton.East => "Circle",
            PromptButton.West => "Square",
            PromptButton.North => "Triangle",
            _ => "?",
        },

        // Letters, in our own badge.
        _ => button switch
        {
            PromptButton.South => "A",
            PromptButton.East => "B",
            PromptButton.West => "X",
            PromptButton.North => "Y",
            _ => "?",
        },
    };

    /// <summary>
    /// The whole prompt as one string, badge text and verb together. Also what a screen reader reads.
    /// </summary>
    public static string Describe(InputPrompt prompt, PadFamily family)
        => $"{BadgeText(prompt.Button, family)}: {prompt.Verb}";

    /// <summary>
    /// What the accept button does on the focused control, when "Select" would undersell it. The front end picks
    /// one by the control's kind; a console card says its own action ("Play", "Wake &amp; play") instead. Only
    /// the verb changes, never the bar's shape.
    /// </summary>
    public const string VerbSelect = "Select";

    /// <inheritdoc cref="VerbSelect"/>
    public const string VerbToggle = "Toggle";

    /// <inheritdoc cref="VerbSelect"/>
    public const string VerbType = "Type";

    /// <inheritdoc cref="VerbSelect"/>
    public const string VerbOpen = "Open";

    /// <summary>
    /// The prompts with the accept button's verb replaced, for the control that has focus. Anything but the accept
    /// button is left as the scope declared it; a null or empty verb leaves the prompts untouched.
    /// </summary>
    public static IReadOnlyList<InputPrompt> WithAcceptVerb(IReadOnlyList<InputPrompt> prompts, string? verb)
    {
        ArgumentNullException.ThrowIfNull(prompts);

        if (string.IsNullOrEmpty(verb))
        {
            return prompts;
        }

        var result = new InputPrompt[prompts.Count];
        for (int i = 0; i < prompts.Count; i++)
        {
            result[i] = prompts[i].Button == PromptButton.South ? prompts[i] with { Verb = verb } : prompts[i];
        }

        return result;
    }

    /// <summary>
    /// What a surface offers by default, by the kind of claim it has on the pad. A scope may override.
    /// </summary>
    public static IReadOnlyList<InputPrompt> DefaultFor(InputScopeKind kind) => kind switch
    {
        InputScopeKind.Chrome =>
        [
            new(PromptButton.South, VerbSelect),
            new(PromptButton.East, "Back"),

            // The one key label worth showing: the Menu key opens the context menu.
            new(PromptButton.North, "Options", KeyLabel: "Menu"),
        ],

        InputScopeKind.Modal =>
        [
            new(PromptButton.South, VerbSelect),
            new(PromptButton.East, "Cancel"),
        ],

        // A stream forwards every button to the console, so there is nothing to prompt.
        _ => [],
    };
}
