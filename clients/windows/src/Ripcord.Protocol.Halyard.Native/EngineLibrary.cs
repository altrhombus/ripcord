using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>
/// Where the bindings find the engine. Cargo names the library <c>ripcord</c> (<c>ripcord.dll</c>), and that is
/// the name the generated bindings import, but on Windows it cannot sit beside the app under that name: the
/// app's own assembly is <c>Ripcord.dll</c>, and Windows file names ignore case, so one would overwrite the
/// other. Every .NET host ships it as <see cref="FileName"/> instead (RipcordEngine.targets copies it so), and
/// this resolver maps the import to that file.
///
/// <para>
/// A missing file is a <see cref="DllNotFoundException"/> naming it, never a fall back to the default search,
/// which on Windows would find the app's own <c>Ripcord.dll</c> first. <see cref="NativeEngine"/> turns that
/// into its reason for being unavailable.
/// </para>
/// </summary>
internal static class EngineLibrary
{
    /// <summary>The library name the generated bindings import (csbindgen's <c>csharp_dll_name</c>).</summary>
    internal const string ImportName = "ripcord";

    /// <summary>The engine's file beside a .NET host.</summary>
    internal static string FileName
        => OperatingSystem.IsWindows() ? "ripcord_engine.dll"
            : OperatingSystem.IsMacOS() ? "libripcord_engine.dylib"
            : "libripcord_engine.so";

#pragma warning disable CA2255 // A module initializer is the one place that runs before any binding can.
    [ModuleInitializer]
    internal static void Register()
        => NativeLibrary.SetDllImportResolver(typeof(EngineLibrary).Assembly, Resolve);
#pragma warning restore CA2255

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != ImportName)
        {
            return IntPtr.Zero;
        }

        string?[] directories = [AppContext.BaseDirectory, Path.GetDirectoryName(assembly.Location)];
        foreach (string? directory in directories)
        {
            if (directory is not null && NativeLibrary.TryLoad(Path.Combine(directory, FileName), out IntPtr handle))
            {
                return handle;
            }
        }

        throw new DllNotFoundException($"the Rust engine ({FileName}) is not beside the app in {AppContext.BaseDirectory}");
    }
}
