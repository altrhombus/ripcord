using System.Reflection;
using Ripcord.Presentation.Threading;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// Structural guard: <c>Ripcord.Presentation</c> must stay linkable by a front end that is not WinUI, so it
/// may reference no UI framework assembly.
/// </summary>
public class PresentationPortabilityTests
{
    /// <summary>
    /// Assembly-name prefixes that mean a UI framework has been let in. Matched case-insensitively against
    /// referenced assembly names.
    /// </summary>
    private static readonly string[] ForbiddenPrefixes =
    [
        "Microsoft.UI",        // WinUI 3
        "Microsoft.Windows",   // Windows App SDK
        "WinRT",               // WinRT projections
        "Windows.",            // Windows metadata projections
        "System.Windows",      // WPF
        "PresentationCore",    // WPF
        "PresentationFramework",
        "Avalonia",
        "Gtk",
        "GtkSharp",
        "Xamarin",
        "Microsoft.Maui",
    ];

    [Fact]
    public void Presentation_ReferencesNoUiFrameworkAssembly()
    {
        Assembly presentation = typeof(IUiDispatcher).Assembly;

        var offenders = presentation.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Where(name => ForbiddenPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .Distinct()
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"{presentation.GetName().Name} must stay free of UI-framework references so a non-WinUI front end "
            + $"can link it, but it references: {string.Join(", ", offenders)}. Presentation concerns belong in "
            + "portable enums and bools that each front end maps to its own types.");
    }

    [Fact]
    public void Presentation_TargetsAPortableFramework()
    {
        // A Windows-specific TFM would defeat the split without adding an assembly reference for the check above.
        string? framework = typeof(IUiDispatcher).Assembly
            .GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()
            ?.FrameworkName;

        Assert.NotNull(framework);
        Assert.DoesNotContain("windows", framework, StringComparison.OrdinalIgnoreCase);
    }
}
