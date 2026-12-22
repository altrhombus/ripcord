using Ripcord.Core.Consoles;

namespace Ripcord.Presentation;

/// <summary>Where in settings a caller wants somebody to land.</summary>
public enum SettingsDestination
{
    /// <summary>The top of the page, as the gear button opens it.</summary>
    Top,

    /// <summary>The account section, for an offer to sign in.</summary>
    Account,
}

/// <summary>
/// The window-level operations a surface cannot perform on its own: showing and tearing down the stream layer,
/// the fullscreen presenter, and opening settings. The front end implements it on its shell. Page-to-page
/// navigation stays with the front end's own frame.
/// </summary>
public interface IShellNavigator
{
    /// <summary>True while the stream layer is showing.</summary>
    bool IsStreaming { get; }

    /// <summary>True while the shell is in its fullscreen presentation.</summary>
    bool IsFullScreen { get; }

    /// <summary>Shows the stream layer for <paramref name="console"/>.</summary>
    void ShowStream(PairedConsole console);

    /// <summary>
    /// Tears the stream layer down and restores normal navigation. <paramref name="closedConsoleHost"/> and
    /// <paramref name="restRequested"/> carry the just-ended session's console and whether it was asked to rest,
    /// so the console list can re-probe on return and show a rest-requested console settling.
    /// </summary>
    void CloseStream(string? closedConsoleHost = null, bool restRequested = false);

    /// <summary>Enters or leaves fullscreen.</summary>
    void SetFullScreen(bool fullScreen);

    /// <summary>Shows the settings surface at <paramref name="destination"/>.</summary>
    void ShowSettings(SettingsDestination destination = SettingsDestination.Top);
}
