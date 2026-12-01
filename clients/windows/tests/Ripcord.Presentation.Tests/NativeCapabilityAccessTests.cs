using System.Text.RegularExpressions;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>
/// Structural guard: the native video-capability queries must be reached through exactly one adapter, which
/// marshals them off the UI thread.
///
/// <para>
/// <c>VideoCapabilities.IsCodecDecodeAvailable</c> is <c>MFStartup</c> plus <c>MFTEnumEx</c>, and calling it on
/// the WinUI UI thread terminates the process with a stowed <c>E_UNEXPECTED</c> — no managed exception, nothing
/// in the crash log, the window simply gone. A call site that does not wrap its calls in <c>Task.Run</c>
/// crashes on every open. So there is one call site, and this fails the build if a second appears.
/// </para>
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

        // Word-boundary match on the type name, so a comment mentioning "video capabilities" in prose does not
        // trip it but `VideoCapabilities.Anything(` does.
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
    /// thread is decided, and the reason says which thread that is.
    ///
    /// <para>
    /// The capability query above is one of four native classes, all held to the same rule. Which call exactly
    /// cannot run on the UI thread is <c>[X]</c> (<c>MFStartup</c> from an STA is the suspect). This guard
    /// does not need the answer: it keeps each class behind one owner whose threading is stated, so there is
    /// one place per class to apply it.
    /// </para>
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
        // Read from the IDL rather than listed by hand, so a fifth native class fails here until someone decides
        // which file owns it and on which thread.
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

    /// <summary>
    /// Walk up from the test binary until the solution file appears. The test needs to read source rather than
    /// metadata, because the rule is about how code is written, not about what it compiles to.
    /// </summary>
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
