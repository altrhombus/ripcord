using Microsoft.UI.Xaml.Controls;

namespace Ripcord_App;

/// <summary>
/// A page's choice of what holds focus when it opens. Optional: without one, focus goes to the first stop in
/// tree order.
/// </summary>
internal interface IInitialFocusTarget
{
    /// <summary>What to focus, or null for tree order, including when the page has not populated yet.</summary>
    Control? InitialFocus { get; }
}
