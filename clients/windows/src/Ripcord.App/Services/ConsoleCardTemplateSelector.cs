using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Ripcord_App.Services;

/// <summary>
/// The "add a console" tile at the end of the console grid. Carries no data: it makes the tile one more item
/// in the same wrap flow as the real cards.
/// </summary>
public sealed class AddConsolePlaceholder
{
    public static readonly AddConsolePlaceholder Instance = new();

    private AddConsolePlaceholder()
    {
    }
}

/// <summary>Picks the template for a console card, a suggested console or the add tile.</summary>
public sealed partial class ConsoleCardTemplateSelector : DataTemplateSelector
{
    public DataTemplate? ConsoleTemplate { get; set; }

    public DataTemplate? AddTemplate { get; set; }

    public DataTemplate? SuggestionTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        AddConsolePlaceholder => AddTemplate,
        Ripcord.Presentation.Consoles.SuggestedConsoleViewModel => SuggestionTemplate,
        _ => ConsoleTemplate,
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
