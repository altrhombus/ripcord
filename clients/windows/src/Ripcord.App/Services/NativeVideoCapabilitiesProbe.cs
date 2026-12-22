using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ripcord.Media.Interop;
using Ripcord.Presentation.Settings;

namespace Ripcord_App.Services;

/// <summary>
/// The Windows implementation of the video capabilities seam. Every call goes through <see cref="Task.Run"/>:
/// these do Media Foundation and D3D12 work, and calling them on the WinUI UI thread kills the process with no
/// managed exception and nothing in the crash log. Failures are handled in <see cref="SettingsViewModel"/>.
/// This is the only place in the app that may name <c>VideoCapabilities</c>
/// (<c>NativeCapabilityAccessTests</c>).
/// </summary>
public sealed class NativeVideoCapabilitiesProbe : IVideoCapabilitiesProbe
{
    // The main window's HWND, for the HDR check, which asks about the display the window is on. Zero until
    // AttachWindow, which the native side answers for the primary monitor. Read off the UI thread, hence
    // Volatile.
    private long _windowHandle;

    /// <summary>Called once from the UI thread, when the main window has been created.</summary>
    public void AttachWindow(nint windowHandle) => Volatile.Write(ref _windowHandle, windowHandle);

    public Task<bool> IsHevcDecodeAvailableAsync()
        => Task.Run(() => VideoCapabilities.IsCodecDecodeAvailable(VideoCodecKind.Hevc));

    public Task<bool> IsHardwareDecodeSupportedAsync()
        => Task.Run(VideoCapabilities.IsD3D12VideoDecodeSupported);

    public Task<bool> IsHdrDisplayAvailableAsync()
    {
        ulong window = (ulong)Volatile.Read(ref _windowHandle);
        return Task.Run(() => VideoCapabilities.IsHdrDisplayAvailable(window));
    }

    public Task<IReadOnlyList<VideoAdapterOption>> EnumerateAdaptersAsync()
        => Task.Run<IReadOnlyList<VideoAdapterOption>>(() =>
            VideoCapabilities.EnumerateAdapters()
                .Select(a => new VideoAdapterOption(
                    a.Description, a.Luid, a.SupportsHardwareDecode, a.DrivesADisplay))
                .ToList());
}
