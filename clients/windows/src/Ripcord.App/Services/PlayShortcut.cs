using System;
using System.IO;
using System.Reflection;

namespace Ripcord_App.Services;

/// <summary>
/// Writes a desktop shortcut that launches Ripcord straight into one console. A .lnk works with and without
/// package identity. Written through late-bound <c>WScript.Shell</c>.
/// </summary>
internal static class PlayShortcut
{
    /// <summary>
    /// Writes "Play &lt;name&gt;.lnk" to the desktop, pointing at this executable with <c>--play</c>. Returns
    /// the path written, or null when it could not be. Never throws.
    /// </summary>
    public static string? WriteToDesktop(string consoleName)
    {
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } exe)
            {
                return null;
            }

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(desktop))
            {
                return null;
            }

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return null;
            }

            object? shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return null;
            }

            string path = Path.Combine(desktop, Sanitise($"Play {consoleName}") + ".lnk");

            object? link = shellType.InvokeMember(
                "CreateShortcut", BindingFlags.InvokeMethod, null, shell, [path]);

            if (link is null)
            {
                return null;
            }

            Type linkType = link.GetType();
            Set(linkType, link, "TargetPath", exe);

            // Quoted: console names often have spaces.
            Set(linkType, link, "Arguments", $"--play \"{consoleName}\"");
            Set(linkType, link, "WorkingDirectory", Path.GetDirectoryName(exe) ?? desktop);
            Set(linkType, link, "Description", $"Play {consoleName} with Ripcord");
            Set(linkType, link, "IconLocation", $"{exe}, 0");

            linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);

            return File.Exists(path) ? path : null;
        }
        catch (Exception)
        {
            // Every failure here is environmental.
            return null;
        }
    }

    private static void Set(Type type, object target, string property, string value)
        => type.InvokeMember(property, BindingFlags.SetProperty, null, target, [value]);

    /// <summary>
    /// Replaces what a file name may not contain. The file name is cosmetic: the argument inside the shortcut
    /// carries the real name.
    /// </summary>
    private static string Sanitise(string name)
    {
        foreach (char bad in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(bad, ' ');
        }

        name = name.Trim();
        return name.Length == 0 ? "Ripcord" : name;
    }
}
