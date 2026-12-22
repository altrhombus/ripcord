namespace Ripcord.Core.Launch;

/// <summary>What the command line asked the app to do on startup.</summary>
public enum LaunchAction
{
    /// <summary>Open normally, at whatever surface the paired-console list calls for.</summary>
    Shell,

    /// <summary>Connect to a named console without stopping at the list.</summary>
    Play,

    /// <summary>Connect to whichever console was played most recently.</summary>
    PlayLast,
}

/// <summary>The parsed command line.</summary>
/// <param name="Action">What to do.</param>
/// <param name="Target">
/// For <see cref="LaunchAction.Play"/>, the console's name or id as the caller wrote it. Matching is the
/// caller's job; see <see cref="LaunchIntent.Matches"/>.
/// </param>
public readonly record struct LaunchIntent(LaunchAction Action, string? Target)
{
    /// <summary>Open the shell, which is what an argument-free launch and an unparseable one both mean.</summary>
    public static LaunchIntent Shell => new(LaunchAction.Shell, null);

    /// <summary>
    /// Parse the arguments the shell handed us. An unrecognised argument opens the shell; parsing never fails.
    /// </summary>
    /// <param name="args">The arguments, excluding the executable path.</param>
    public static LaunchIntent Parse(IReadOnlyList<string>? args)
    {
        if (args is null)
        {
            return Shell;
        }

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i]?.Trim() ?? string.Empty;

            if (Is(arg, "--play-last"))
            {
                return new LaunchIntent(LaunchAction.PlayLast, null);
            }

            if (!Is(arg, "--play"))
            {
                continue;
            }

            // Both spellings: "--play=name" and "--play name".
            string? value = arg.Contains('=', StringComparison.Ordinal)
                ? arg[(arg.IndexOf('=', StringComparison.Ordinal) + 1)..]
                : i + 1 < args.Count ? args[i + 1] : null;

            value = value?.Trim().Trim('"');

            // "--play" with nothing after it opens the shell.
            return string.IsNullOrWhiteSpace(value)
                ? Shell
                : new LaunchIntent(LaunchAction.Play, value);
        }

        return Shell;
    }

    /// <summary>
    /// Whether a console with this name and id is the one asked for. Either may match, case-insensitive and
    /// trimmed.
    /// </summary>
    public bool Matches(string? name, string? id)
    {
        if (Action != LaunchAction.Play || Target is not { Length: > 0 } target)
        {
            return false;
        }

        return Same(name, target) || Same(id, target);
    }

    private static bool Same(string? candidate, string target)
        => candidate is { Length: > 0 }
           && string.Equals(candidate.Trim(), target, StringComparison.OrdinalIgnoreCase);

    private static bool Is(string arg, string flag)
    {
        // Leading "/" as well as "-" and "--".
        string normalised = arg.TrimStart('/', '-');
        string bare = flag.TrimStart('-');

        return string.Equals(normalised, bare, StringComparison.OrdinalIgnoreCase)
               || normalised.StartsWith(bare + "=", StringComparison.OrdinalIgnoreCase);
    }
}
