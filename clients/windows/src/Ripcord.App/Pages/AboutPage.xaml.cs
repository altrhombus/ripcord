using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Ripcord.Core.Platform;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Settings;
using Windows.ApplicationModel.DataTransfer;

namespace Ripcord_App.Pages;

/// <summary>
/// Identity, provenance and environment facts: what a bug report needs (Windows build, runtime, GPU, hardware
/// decoding, where the config lives), with a button that copies them to the clipboard.
/// </summary>
public sealed partial class AboutPage : Page
{
    // Segoe Fluent Icons: CheckMark, Warning, Remove. Escaped so the file stays plain ASCII.
    private const string CheckGlyph = "\uE73E";
    private const string WarningGlyph = "\uE7BA";
    private const string AbsentGlyph = "\uE738";

    /// <summary>
    /// The rendered device facts, in display order. "Copy details" copies these without re-running the probes.
    /// </summary>
    private readonly List<(string Label, string Value)> _details = [];

    private readonly IPlatformPaths _paths = App.Services.Paths;

    public AboutPage()
    {
        InitializeComponent();
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        _details.Clear();

        VersionText.Text = string.Format(CultureInfo.CurrentCulture, Strings.About_Version, ResolveVersion());
        Record("Ripcord", ResolveVersion());

        WindowsText.Text = DescribeWindows();
        Record("Windows", WindowsText.Text);

        // Lowercased: the enum renders "X64" where everything else says "x64".
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        RuntimeText.Text = $".NET {Environment.Version} · {architecture}";
        Record("Runtime", RuntimeText.Text);

        // Seeded in display order so the copied text matches the table even though these three arrive later.
        Record("Graphics", "checking");
        Record("Video decoding", "checking");
        Record("HEVC", "checking");
        Record("Xbox controllers", "checking");

        try
        {
            // Shown in environment-variable form: the expanded path carries the Windows account name. Open uses
            // the real path.
            ConfigPathText.Text = WithoutUserProfile(_paths.ConfigDirectory);
        }
        catch (Exception ex)
        {
            // The folder is a convenience: never take the page down for it.
            Debug.WriteLine($"[Ripcord] config path unavailable: {ex.Message}");
            ConfigPathText.Text = Strings.About_Unavailable;
            OpenConfigButton.IsEnabled = false;
        }

        Record("Settings folder", ConfigPathText.Text);

        // The graphics probes create a D3D12 device per adapter: too much work for the UI thread. The rows read
        // "Checking…" until this lands.
        _ = ProbeGraphicsAsync();
        _ = ProbeControllersAsync();
    }

    /// <summary>
    /// Fills the Xbox controllers row: whether GameInput's runtime is installed. Probed off the UI thread.
    /// </summary>
    private async Task ProbeControllersAsync()
    {
        bool available = await Task.Run(Ripcord.Input.GameInputControllerSource.IsRuntimeAvailable);

        if (available)
        {
            SetStatus(ControllersStatus, ControllersStatusIcon, ControllersStatusText, RowTone.Success, Strings.About_Ready);
            Record("Xbox controllers", "GameInput installed");
        }
        else
        {
            SetStatus(ControllersStatus, ControllersStatusIcon, ControllersStatusText, RowTone.Caution, Strings.About_GameInputMissing);
            ControllersNoteText.Visibility = Visibility.Visible;

            // Offered only when the installer shipped beside the app.
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, GameInputInstaller)))
            {
                InstallGameInputButton.Content = Strings.About_InstallGameInput;
                InstallGameInputButton.Visibility = Visibility.Visible;
            }
            Record("Xbox controllers", "GameInput not installed");
        }
    }

    /// <summary>Fills the Graphics, Video decoding and HEVC rows from the native capability queries.</summary>
    private async Task ProbeGraphicsAsync()
    {
        GraphicsProbe probe = await RunGraphicsProbeAsync();

        GraphicsText.Text = probe.Graphics;
        Record("Graphics", probe.Graphics);

        if (probe.Failure is { } failure)
        {
            // A failed probe is itself a diagnostic: report it, not "not available".
            SetStatus(DecodeStatus, DecodeStatusIcon, DecodeStatusText, RowTone.Caution, Strings.About_CouldntCheck);
            DecodeNoteText.Text = failure;
            DecodeNoteText.Visibility = Visibility.Visible;
            SetStatus(HevcStatus, HevcStatusIcon, HevcStatusText, RowTone.Caution, Strings.About_CouldntCheck);
            Record("Video decoding", $"could not be checked: {failure}");
            Record("HEVC", "could not be checked");
            return;
        }

        if (probe.HardwareDecode)
        {
            SetStatus(DecodeStatus, DecodeStatusIcon, DecodeStatusText, RowTone.Success, Strings.About_HardwareAccelerated);
            Record("Video decoding", "hardware accelerated");
        }
        else
        {
            SetStatus(DecodeStatus, DecodeStatusIcon, DecodeStatusText, RowTone.Caution, Strings.About_SoftwareFallback);
            DecodeNoteText.Text = Strings.About_SoftwareFallbackNote;
            DecodeNoteText.Visibility = Visibility.Visible;
            Record("Video decoding", "no hardware support reported");
        }

        if (probe.Hevc)
        {
            SetStatus(HevcStatus, HevcStatusIcon, HevcStatusText, RowTone.Success, Strings.About_Available);
            Record("HEVC", "available");
        }
        else
        {
            // Not a fault: HEVC is optional and H.264 is the default, so the row is neutral.
            SetStatus(HevcStatus, HevcStatusIcon, HevcStatusText, RowTone.Neutral, Strings.About_NotInstalled);
            GetHevcButton.Content = Strings.About_GetHevc;
            GetHevcButton.Visibility = Visibility.Visible;
            Record("HEVC", "not installed");
        }
    }

    private readonly record struct GraphicsProbe(string Graphics, bool HardwareDecode, bool Hevc, string? Failure);

    /// <summary>
    /// Asks the shared capability probe, the only owner of the native queries. It marshals them off this thread;
    /// running them on it kills the process.
    /// </summary>
    private static async Task<GraphicsProbe> RunGraphicsProbeAsync()
    {
        IVideoCapabilitiesProbe capabilities = App.Services.VideoCapabilities;

        try
        {
            IReadOnlyList<VideoAdapterOption> adapters = await capabilities.EnumerateAdaptersAsync();

            return new GraphicsProbe(
                DescribeAdapters(adapters),
                await capabilities.IsHardwareDecodeSupportedAsync(),
                await capabilities.IsHevcDecodeAvailableAsync(),
                Failure: null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Ripcord] graphics probe failed: {ex.Message}");
            return new GraphicsProbe("unavailable", false, false, ex.Message);
        }
    }

    /// <summary>
    /// Names the adapter a stream would run on (the decode-capable one driving a display, as the Automatic GPU
    /// preference resolves) and counts the others.
    /// </summary>
    private static string DescribeAdapters(IReadOnlyList<VideoAdapterOption> adapters)
    {
        if (adapters.Count == 0)
        {
            return "no adapters reported";
        }

        int chosen = IndexOfFirst(adapters, a => a.DrivesADisplay && a.SupportsHardwareDecode);
        if (chosen < 0)
        {
            chosen = IndexOfFirst(adapters, a => a.DrivesADisplay);
        }

        VideoAdapterOption adapter = adapters[chosen < 0 ? 0 : chosen];

        // DedicatedVideoMemory is not reported: on an integrated GPU it is a carve-out of system RAM and misleads.
        var text = new StringBuilder(adapter.Description);

        int others = adapters.Count - 1;
        if (others > 0)
        {
            text.Append(others == 1 ? " · 1 other adapter installed" : $" · {others} other adapters installed");
        }

        return text.ToString();
    }

    private static int IndexOfFirst(IReadOnlyList<VideoAdapterOption> adapters, Func<VideoAdapterOption, bool> match)
    {
        for (int i = 0; i < adapters.Count; i++)
        {
            if (match(adapters[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The Windows version for a bug report: the marketing version (25H2) and the full build with its update
    /// revision, which <see cref="Environment.OSVersion"/> leaves at zero.
    /// </summary>
    private static string DescribeWindows()
    {
        Version version = Environment.OSVersion.Version;
        string name = version.Build >= 22000 ? "Windows 11" : "Windows 10";
        string build = version.Build.ToString(CultureInfo.InvariantCulture);

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

            if (key?.GetValue("DisplayVersion") is string display && display.Length > 0)
            {
                name = $"{name} {display}";
            }

            if (key?.GetValue("UBR") is int ubr)
            {
                build = $"{build}.{ubr.ToString(CultureInfo.InvariantCulture)}";
            }
        }
        catch (Exception ex)
        {
            // Registry read denied or the values absent: the build number on its own is still useful.
            Debug.WriteLine($"[Ripcord] Windows version detail unavailable: {ex.Message}");
        }

        return $"{name} · build {build}";
    }

    private enum RowTone
    {
        Neutral,
        Success,
        Caution,
    }

    /// <summary>
    /// Sets a status row: an icon in the tone's colour and a plain sentence. The brush is resolved in code, so
    /// a theme change while the page is open leaves it stale until the next navigation.
    /// </summary>
    private static void SetStatus(Border row, FontIcon icon, TextBlock label, RowTone tone, string text)
    {
        (string foreground, string glyph) = tone switch
        {
            RowTone.Success => ("SystemFillColorSuccessBrush", CheckGlyph),
            RowTone.Caution => ("SystemFillColorCautionBrush", WarningGlyph),
            _ => ("TextFillColorSecondaryBrush", AbsentGlyph),
        };

        if (LookupBrush(foreground) is { } foregroundBrush)
        {
            icon.Foreground = foregroundBrush;
        }

        icon.Glyph = glyph;
        label.Text = text;
    }

    private void OnGetHevcClick(object sender, RoutedEventArgs e)
        => Open("ms-windows-store://search/?query=HEVC%20Video%20Extensions");

    private void OnInstallGameInputClick(object sender, RoutedEventArgs e)
        => Open(Path.Combine(AppContext.BaseDirectory, GameInputInstaller));

    private const string GameInputInstaller = "GameInputRedist.msi";

    private static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Ripcord] opening {target} failed: {ex.Message}");
        }
    }

    /// <summary>A theme brush by key, or null if the platform does not define it.</summary>
    private static Brush? LookupBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;

    /// <summary>
    /// Collapses this machine's profile directories to their environment-variable form: the expanded path carries
    /// the Windows account name, and these details are screenshotted and pasted into public issues. Applied to
    /// every row. Longest prefix first, since LocalApplicationData sits under UserProfile.
    /// </summary>
    private static string WithoutUserProfile(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        foreach ((Environment.SpecialFolder folder, string token) in (ReadOnlySpan<(Environment.SpecialFolder, string)>)
        [
            (Environment.SpecialFolder.LocalApplicationData, "%LocalAppData%"),
            (Environment.SpecialFolder.ApplicationData, "%AppData%"),
            (Environment.SpecialFolder.UserProfile, "%UserProfile%"),
        ])
        {
            string expanded = Environment.GetFolderPath(folder);
            if (expanded.Length > 0 && value.StartsWith(expanded, StringComparison.OrdinalIgnoreCase))
            {
                return string.Concat(token, value.AsSpan(expanded.Length));
            }
        }

        return value;
    }

    /// <summary>Adds or updates a fact by label, keeping insertion order, so the copied text matches the table.</summary>
    private void Record(string label, string value)
    {
        int existing = _details.FindIndex(detail => detail.Label == label);
        if (existing >= 0)
        {
            _details[existing] = (label, value);
        }
        else
        {
            _details.Add((label, value));
        }
    }

    /// <summary>Puts the device table on the clipboard as plain text.</summary>
    private async void OnCopyDetailsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = new StringBuilder();
            foreach ((string label, string value) in _details)
            {
                text.Append(label).Append(": ").AppendLine(WithoutUserProfile(value));
            }

            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(text.ToString());
            Clipboard.SetContent(package);

            CopyButtonText.Text = Strings.About_Copied;
            await Task.Delay(TimeSpan.FromSeconds(2));
            CopyButtonText.Text = Strings.About_CopyDetails;
        }
        catch (Exception ex)
        {
            // async void: this must not throw into the message loop.
            Debug.WriteLine($"[Ripcord] copying details failed: {ex.Message}");
        }
    }

    private void OnOpenConfigFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_paths.ConfigDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Ripcord] opening the settings folder failed: {ex.Message}");
        }
    }

    private static string ResolveVersion()
    {
        Assembly assembly = typeof(AboutPage).Assembly;

        // InformationalVersion carries the full build string when one is set; fall back to the assembly version.
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? assembly.GetName().Version?.ToString()
                         ?? "development build";

        // Trim any SourceLink commit suffix ("1.0.0+9b4938…").
        int plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }
}
