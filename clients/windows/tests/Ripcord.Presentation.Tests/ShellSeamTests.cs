using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// Structural guard: the WinUI shell reaches the protocol only through the seams, which is what lets
/// <c>RIPCORD_ENGINE</c> swap an engine underneath it (docs/engine-plan.md, Phase 4). The shell's one route is
/// <c>Ripcord.Presentation.Halyard</c>, whose composition root builds every seam; it never names a
/// <c>Ripcord.Protocol.*</c> or <c>Ripcord.Cloud.*</c> type, and never references those projects. A shell that
/// did would keep running the managed engine whatever the switch said.
/// </summary>
public class ShellSeamTests
{
    /// <summary>A namespace the shell must not name: the protocol, the native engine's bindings and the cloud client.</summary>
    private static readonly Regex Forbidden = new(@"\bRipcord\.(Protocol|Cloud|Engine)\.", RegexOptions.Compiled);

    [Fact]
    public void Shell_NamesNoProtocolNamespace()
    {
        string appRoot = AppRoot();
        List<string> offenders = [];

        foreach (string file in Directory.EnumerateFiles(appRoot, "*.*", SearchOption.AllDirectories))
        {
            if (!(file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".xaml", StringComparison.Ordinal))
                || IsGenerated(file))
            {
                continue;
            }

            foreach (Match match in Forbidden.Matches(File.ReadAllText(file)))
            {
                offenders.Add($"{Path.GetRelativePath(appRoot, file)} ({match.Value})");
            }
        }

        Assert.True(
            offenders.Count == 0,
            "The shell reaches the protocol only through Ripcord.Presentation.Halyard's seams. Offending files: "
            + string.Join(", ", offenders));
    }

    [Fact]
    public void Shell_ReferencesNoProtocolProject()
    {
        string project = Path.Combine(AppRoot(), "Ripcord.App.csproj");
        // The project writes its paths with Windows separators, which Path doesn't split on Linux or macOS.
        string[] references =
        [
            .. XDocument.Load(project).Descendants("ProjectReference")
                .Select(r => Path.GetFileNameWithoutExtension(((string?)r.Attribute("Include") ?? "").Replace('\\', '/'))),
        ];

        Assert.Contains("Ripcord.Presentation.Halyard", references);
        Assert.DoesNotContain(references, r => r.StartsWith("Ripcord.Protocol.", StringComparison.Ordinal));
        Assert.DoesNotContain(references, r => r.StartsWith("Ripcord.Cloud.", StringComparison.Ordinal));
    }

    private static string AppRoot()
    {
        string appRoot = Path.Combine(RepositoryRoot(), "clients", "windows", "src", "Ripcord.App");
        Assert.True(Directory.Exists(appRoot), $"Could not locate the app project at {appRoot}.");
        return appRoot;
    }

    private static bool IsGenerated(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains("Generated Files", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ripcord.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Ripcord.slnx not found above the test binary.");
    }
}
