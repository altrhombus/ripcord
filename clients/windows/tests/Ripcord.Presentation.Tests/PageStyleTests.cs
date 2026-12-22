using System.Text.RegularExpressions;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// Structural guards on the design system: a page may not declare its own <c>Style</c>, and a page may not
/// hard-code a corner radius the token set already names. Item templates and the container style of an items
/// control are exempt; everything else belongs in <c>Styles/Ripcord.*.xaml</c>.
/// </summary>
public class PageStyleTests
{
    /// <summary>Keys a page may still declare: container styles for items controls only.</summary>
    private static readonly string[] PermittedKeys =
    [
        "ConsoleCardContainerStyle",
    ];

    [Fact]
    public void NoPageDeclaresItsOwnStyle()
    {
        string appRoot = Path.Combine(RepositoryRoot(), "clients", "windows", "src", "Ripcord.App");
        Assert.True(Directory.Exists(appRoot), $"Could not locate the app project at {appRoot}.");

        // Only keyed <Style> declarations. An unkeyed implicit style in a control template is not covered.
        var styleWithKey = new Regex(@"<Style\b[^>]*?x:Key=""([^""]+)""", RegexOptions.Singleline);

        List<string> offenders = [];

        foreach (string file in Directory.EnumerateFiles(appRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (IsGenerated(file))
            {
                continue;
            }

            // Styles/*.xaml is where styles are supposed to live.
            if (Path.GetDirectoryName(file)?.EndsWith("Styles", StringComparison.Ordinal) == true)
            {
                continue;
            }

            foreach (Match match in styleWithKey.Matches(File.ReadAllText(file)))
            {
                string key = match.Groups[1].Value;
                if (!PermittedKeys.Contains(key))
                {
                    offenders.Add($"{Path.GetFileName(file)}:{key}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A page declared its own Style. Shared styles belong in Styles/Ripcord.*.xaml so the next surface "
            + "can find them, and so two pages cannot give the same key two meanings. Offenders: "
            + string.Join(", ", offenders));
    }

    /// <summary>
    /// A page may not hard-code a corner radius at or above the smallest tokenised value (4). Smaller literals
    /// are capsules, not picks from the token set. An asymmetric radius ("8,8,0,0") is not checked.
    /// </summary>
    [Fact]
    public void NoPageHardCodesARadiusTheTokensAlreadyName()
    {
        string appRoot = Path.Combine(RepositoryRoot(), "clients", "windows", "src", "Ripcord.App");
        Assert.True(Directory.Exists(appRoot), $"Could not locate the app project at {appRoot}.");

        // Smallest tokenised radius. At or above this, a literal is a token that was not spent.
        const int smallestTokenisedRadius = 4;

        var literalRadius = new Regex(@"CornerRadius=""(\d+(?:\.\d+)?)""");

        List<string> offenders = [];

        foreach (string file in Directory.EnumerateFiles(appRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (IsGenerated(file))
            {
                continue;
            }

            // Styles/*.xaml is where the tokens are declared and where spending them is the point.
            if (Path.GetDirectoryName(file)?.EndsWith("Styles", StringComparison.Ordinal) == true)
            {
                continue;
            }

            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                Match match = literalRadius.Match(lines[i]);
                if (match.Success
                    && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out double radius)
                    && radius >= smallestTokenisedRadius)
                {
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1} (CornerRadius=\"{match.Groups[1].Value}\")");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A page hard-coded a corner radius the token set already names. Spend a token from "
            + "Styles/Ripcord.Tokens.xaml instead - tag 4, card 8, pill 10, panel 12, hero 16 - so the next "
            + "surface picks from the set rather than inventing a seventh value. Offenders: "
            + string.Join(", ", offenders));
    }

    [Fact]
    public void TheConsoleCardIsDeclaredExactlyOnce()
    {
        // One template at three densities. The wedge is counted because any second copy of the card must draw one.
        string path = Path.Combine(RepositoryRoot(), "clients", "windows", "src", "Ripcord.App", "Pages", "ConsolesPage.xaml");

        // Asserted, because a guard that cannot find its file would pass having counted nothing.
        Assert.True(File.Exists(path), $"Expected the console page at {path}.");

        int wedges = Regex.Matches(File.ReadAllText(path), "<controls:PlayWedge").Count;

        Assert.True(
            wedges == 1,
            $"{path} declares {wedges} PlayWedge elements. There must be exactly one: the console card "
            + "is a single template whose parts vary by CardDensity. A second one means a second card.");
    }

    private static bool IsGenerated(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ripcord.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not find Ripcord.slnx above {AppContext.BaseDirectory}.");
    }
}
