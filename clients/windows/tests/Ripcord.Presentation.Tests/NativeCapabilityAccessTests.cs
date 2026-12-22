using System.Text.RegularExpressions;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// Structural guard: each native runtime class is reached from one owner file. The native video-capability
/// queries go through one adapter, which marshals them off the UI thread: calling
/// <c>VideoCapabilities.IsCodecDecodeAvailable</c> on the WinUI UI thread terminates the process with a stowed
/// <c>E_UNEXPECTED</c> and no managed exception.
/// </summary>
public class NativeCapabilityAccessTests
{
    /// <summary>The one file allowed to name the native capability class.</summary>
    private const string PermittedFile = "NativeVideoCapabilitiesProbe.cs";

    [Fact]
    public void VideoCapabilities_IsNamedInExactlyOneFile()
    {
        string appRoot = Path.Combine(RepositoryRoot(), "clients", "windows", "src", "Ripcord.App");
        Assert.True(Directory.Exists(appRoot), $"Could not locate the app project at {appRoot}.");

        // Word-boundary match on the type name followed by a dot, so prose mentioning it does not trip it.
        var pattern = new Regex(@"\bVideoCapabilities\s*\.", RegexOptions.Compiled);

        List<string> offenders = [];

        foreach (string file in Directory.EnumerateFiles(appRoot, "*.cs", SearchOption.AllDirectories))
        {
            // Build output, and the generated projections, are not hand-written code.
            if (IsGenerated(file) || Path.GetFileName(file) == PermittedFile)
            {
                continue;
            }

            if (pattern.IsMatch(File.ReadAllText(file)))
            {
                offenders.Add(Path.GetRelativePath(appRoot, file));
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Native video-capability queries must go through IVideoCapabilitiesProbe, whose implementation "
            + $"marshals them off the UI thread. Calling them directly kills the process. Offending files: "
            + string.Join(", ", offenders));
    }

    /// <summary>
    /// Every native runtime class, and the one managed file allowed to name it. Each owner is where the class's
    /// thread is decided, and the reason says which thread that is. Which call exactly cannot run on the UI
    /// thread is <c>[X]</c> (<c>MFStartup</c> from an STA is the suspect).
    /// </summary>
    private static readonly Dictionary<string, (string File, string Thread)> NativeOwners = new()
    {
        ["VideoCapabilities"] = ("NativeVideoCapabilitiesProbe.cs", "every call through Task.Run"),
        ["VideoRenderer"] = ("D3D12VideoDecodePipeline.cs", "Media Foundation starts on the decode worker"),
        ["AudioRenderer"] = ("AudioOutput.cs", "created and fed on the audio thread"),
        ["GamepadReader"] = ("GameInputControllerSource.cs", "polled on a timer thread"),
    };

    [Fact]
    public void EveryNativeClass_HasAnOwner()
    {
        // Read from the IDL, so a new native class fails here until it has an owner file and a thread.
        var runtimeClass = new Regex(@"^\s*runtimeclass\s+(\w+)", RegexOptions.Multiline);
        string[] declared = [.. Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot(), "clients", "windows", "src"), "*.idl", SearchOption.AllDirectories)
            .Where(file => !IsGenerated(file))
            .SelectMany(file => runtimeClass.Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value))
            .Distinct()
            .Order()];

        Assert.NotEmpty(declared);
        Assert.Equal(NativeOwners.Keys.Order(), declared);
    }

    [Fact]
    public void EachNativeClass_IsNamedOnlyByItsOwner()
    {
        string root = RepositoryRoot();
        List<string> offenders = [];

        foreach (string tree in new[] { Path.Combine("clients", "windows", "src"), Path.Combine("clients", "windows", "tools") })
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(root, tree), "*.cs", SearchOption.AllDirectories))
            {
                if (IsGenerated(file))
                {
                    continue;
                }

                // Code only: a doc comment explaining why a class is kept behind its owner is not a use of it.
                string code = string.Join('\n', File.ReadAllLines(file).Where(line => !line.TrimStart().StartsWith("//")));
                string name = Path.GetFileName(file);

                foreach ((string type, (string owner, string _)) in NativeOwners)
                {
                    if (name != owner && Regex.IsMatch(code, $@"\b{type}\b(?!\w)(\s*[.(]|\s+\w)"))
                    {
                        offenders.Add($"{Path.GetRelativePath(root, file)} names {type}");
                    }
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Native interop classes are reached through one owner each, which decides the thread they run on. "
            + "Go through the owner, or add the class to NativeOwners with the thread it runs on. "
            + string.Join("; ", offenders));
    }

    private static bool IsGenerated(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
           || path.Contains("Generated Files", StringComparison.Ordinal)
           || path.EndsWith(".g.cs", StringComparison.Ordinal)
           || path.EndsWith(".g.i.cs", StringComparison.Ordinal);

    /// <summary>Walks up from the test binary to the solution file. The test reads source, not metadata.</summary>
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

        throw new InvalidOperationException(
            $"Could not find Ripcord.slnx above {AppContext.BaseDirectory}.");
    }
}
