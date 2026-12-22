using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Windows.UI.ViewManagement;

namespace Ripcord_App.Services;

/// <summary>
/// Decides how much visual effect the app is allowed, from two Windows settings: transparency effects and high
/// contrast. In high contrast the decorative vendor accents go to zero. High contrast is read through
/// <c>SystemParametersInfo</c>: subscribing to <c>AccessibilitySettings.HighContrastChanged</c> throws
/// <c>0x80070490</c> in a WinUI 3 desktop app and takes the process down on launch.
/// <see cref="UISettings.ColorValuesChanged"/> fires when high contrast is toggled.
/// </summary>
internal static class AppEffects
{
    private const uint SpiGetHighContrast = 0x0042;
    private const uint HighContrastOn = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr DefaultScheme;
    }

    // DllImport, not LibraryImport: LibraryImport's source generator emits unsafe code, which would need
    // AllowUnsafeBlocks for the whole app project.
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, ref HighContrastInfo info, uint update);

    // Held statically: UISettings stops raising events once collected.
    private static readonly UISettings Settings = new();
    private static DispatcherQueue? _dispatcher;

    /// <summary>Raised when either setting changes, already marshalled onto the UI thread.</summary>
    public static event Action? Changed;

    /// <summary>
    /// True when the user permits transparency. When false, every acrylic must resolve to a solid brush.
    /// </summary>
    public static bool TransparencyEnabled => Read(() => Settings.AdvancedEffectsEnabled, fallback: true);

    /// <summary>True while a high-contrast theme is active.</summary>
    public static bool HighContrast => Read(IsHighContrastActive, fallback: false);

    /// <summary>How strongly a decorative vendor accent may show. Zero in high contrast.</summary>
    public static double AccentWashOpacity(double requested) => HighContrast ? 0 : requested;

    /// <summary>
    /// Wires up change notification. Call once at startup from the UI thread. Never throws: a failed
    /// subscription costs live updates only.
    /// </summary>
    public static void Initialize(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;

        try
        {
            Settings.AdvancedEffectsEnabledChanged += (_, _) => Raise();

            // Also the high-contrast signal: toggling it changes the system colours, so this fires.
            Settings.ColorValuesChanged += (_, _) => Raise();
        }
        catch (Exception ex)
        {
            // The app still reads both settings correctly on every query; only live updates are lost.
            Debug.WriteLine($"[Ripcord] effect-change notifications unavailable: {ex.Message}");
        }
    }

    private static bool IsHighContrastActive()
    {
        var info = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
        return SystemParametersInfo(SpiGetHighContrast, info.Size, ref info, 0)
               && (info.Flags & HighContrastOn) != 0;
    }

    /// <summary>
    /// Answers a system query, returning <paramref name="fallback"/> instead of throwing. The fallback is always
    /// the less restrictive answer.
    /// </summary>
    private static bool Read(Func<bool> query, bool fallback)
    {
        try
        {
            return query();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Ripcord] effect setting unreadable, assuming {fallback}: {ex.Message}");
            return fallback;
        }
    }

    private static void Raise()
    {
        Action? handler = Changed;
        if (handler is null)
        {
            return;
        }

        if (_dispatcher is { } dispatcher)
        {
            dispatcher.TryEnqueue(() => handler());
            return;
        }

        handler();
    }
}
