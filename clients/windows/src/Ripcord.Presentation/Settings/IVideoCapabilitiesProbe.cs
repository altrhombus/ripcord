namespace Ripcord.Presentation.Settings;

/// <summary>One graphics adapter, as much of it as a settings picker needs.</summary>
/// <param name="SupportsHardwareDecode">False means streaming would fall back to the CPU on this adapter.</param>
/// <param name="DrivesADisplay">
/// False means an extra copy per frame: the decoded surface has to cross to the adapter that presents.
/// </param>
public readonly record struct VideoAdapterOption(
    string Description,
    ulong Luid,
    bool SupportsHardwareDecode,
    bool DrivesADisplay);

/// <summary>
/// What this machine can do, for the settings page: the device seam over the native decoder, display and
/// adapter queries.
///
/// <para>
/// Asynchronous as a correctness requirement. On Windows these are Media Foundation and D3D12 calls that must
/// not be made from the WinUI UI thread: doing so takes the process down with a stowed <c>E_UNEXPECTED</c>
/// that no <c>try</c>/<c>catch</c> can intercept. Implementations move the work off-thread.
/// </para>
///
/// <para>
/// Implementations may throw. Callers degrade each answer on its own.
/// </para>
/// </summary>
public interface IVideoCapabilitiesProbe
{
    /// <summary>Whether an HEVC decoder exists here. HEVC is also the prerequisite for HDR.</summary>
    Task<bool> IsHevcDecodeAvailableAsync();

    /// <summary>
    /// Whether hardware video decoding is available at all. False means streaming falls back to the CPU, which
    /// works and costs far more power.
    /// </summary>
    Task<bool> IsHardwareDecodeSupportedAsync();

    /// <summary>
    /// Whether the display the app's window is on is in HDR mode. That display, not any display. True only
    /// while Windows' "Use HDR" is on.
    /// </summary>
    Task<bool> IsHdrDisplayAvailableAsync();

    /// <summary>Every installed adapter. Expensive (a device per adapter), so ask once and only when it will be shown.</summary>
    Task<IReadOnlyList<VideoAdapterOption>> EnumerateAdaptersAsync();
}
