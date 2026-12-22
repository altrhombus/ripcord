using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Ripcord.Core.Platform;
using Ripcord.Core.Launch;
using Ripcord.Presentation;
using Ripcord.Presentation.Halyard;
using Ripcord.Presentation.Resources;
using Ripcord_App.Input;
using Ripcord_App.Services;
using Ripcord_App.Threading;

namespace Ripcord_App;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private Window? _window;

    private static RipcordAppServices? _services;
    private static InputRouter? _input;

    /// <summary>
    /// The main window. Kept for the two things that genuinely need the WinUI <see cref="Window"/> itself —
    /// its content root, for window-wide key routing, and its <c>Activated</c> event. A page reaches window-level
    /// operations through <see cref="RipcordAppServices.Shell"/>, not by casting this to <c>MainWindow</c>.
    /// </summary>
    public static Window? MainWindow { get; private set; }

    /// <summary>
    /// The application graph. Built in <see cref="OnLaunched"/> before anything can navigate, so a surface
    /// reaching it always finds it complete.
    ///
    /// <para>
    /// Throws rather than returning null, and that is the design: a page constructor asking for services before
    /// the graph exists is a startup-ordering bug, and it should fail there with a stack trace naming the page
    /// rather than propagate a null into a field that is dereferenced three interactions later.
    /// </para>
    /// </summary>
    public static RipcordAppServices Services => _services ?? throw new InvalidOperationException(
        "RipcordAppServices was requested before App.OnLaunched built it.");

    /// <summary>
    /// The app's single reader of the controller, and the arbiter of which surface owns it.
    ///
    /// <para>
    /// Alongside the services graph rather than inside it: the graph is portable and this is not — it reaches
    /// GameInput and DualSense HID through Ripcord.Input, which targets Windows. Constructed here so its
    /// lifetime matches the app's; note that it does not start reading until a window asks it to, because
    /// building a GameInput component before window content exists can crash natively.
    /// </para>
    /// </summary>
    public static InputRouter Input => _input ?? throw new InvalidOperationException(
        "InputRouter was requested before App.OnLaunched built it.");

    /// <summary>Full text of the most recent unhandled exception, for the diagnostics UI to surface.</summary>
    public static string? LastCrashReport { get; private set; }

    /// <summary>
    /// What the command line asked for, parsed once at startup.
    ///
    /// <para>
    /// One argument lets a handheld's game launcher, Steam Big Picture, a pinned icon or a controller express
    /// "play on the living room PS5" with no presses in the app, and it works from the zip as well as from a
    /// package.
    /// </para>
    /// </summary>
    public static LaunchIntent Launch { get; private set; } = LaunchIntent.Shell;

    public App()
    {
        InitializeComponent();

        // Left alone, an unhandled exception — a XAML parse error on a page, a bad resource lookup, a faulted
        // event handler — terminates the process with nothing written anywhere. Capture it instead.
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // The graph first, the window second. MainWindow's own constructor reads the settings store, and every
        // page it can navigate to resolves from here before its InitializeComponent runs, so there is no ordering
        // in which a partially-built graph is observable.
        // Parsed before anything can read it. Environment.GetCommandLineArgs rather than the activation
        // args, because those are empty for an ordinary double-click launch with arguments - which is
        // exactly how a shortcut, a launcher and a jump list all start the app.
        string[] command = Environment.GetCommandLineArgs();
        Launch = LaunchIntent.Parse(command.Length > 1 ? command[1..] : []);

        DispatcherQueue uiThread = DispatcherQueue.GetForCurrentThread();

        // Before the window: AccessibilitySettings only raises its change event for an instance created on a
        // thread with a message pump, so the effects gate has to be established here rather than on first use.
        AppEffects.Initialize(uiThread);

        ScaleSettingsWrapToTextSize();

        var capabilities = new NativeVideoCapabilitiesProbe();
        try
        {
            _services = HalyardAppServices.Create(
                new DispatcherQueueUiDispatcher(uiThread),
                capabilities
#if DEBUG
                , registrar: RehearsalRegistrar.IfRequested()
#endif
                );
        }
        catch (EngineUnavailableException ex)
        {
            // No engine, no app: say so in a window and leave. Left to the unhandled-exception handler this would
            // be a line in crash.log and a process with no window, which is the quietest failure there is.
            TryWriteCrashLog(ex.ToString());
            _ = MessageBoxW(
                IntPtr.Zero,
                string.Format(CultureInfo.CurrentCulture, Strings.Engine_Unavailable_Message, ex.Reason),
                Strings.Engine_Unavailable_Title,
                MessageBoxIconError);
            Environment.Exit(1);
            return;
        }

        // The sign-in web view's profile, Sony's sign-in cookies included, lives with the rest of the app's data.
        // Left to its default it is a folder beside the exe, which a zip unpacked under Program Files cannot
        // create, and which leaves personal data wherever the app happens to sit. Set before any web view exists.
        Environment.SetEnvironmentVariable(
            "WEBVIEW2_USER_DATA_FOLDER", Path.Combine(_services.Paths.DataDirectory, "WebView2"));

        _input = new InputRouter(_services.Settings);

        var window = new MainWindow();
        _services.AttachShell(window);
        capabilities.AttachWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));

        _window = window;
        MainWindow = window;
        _window.Activate();
    }

    /// <summary>
    /// A settings row puts its control beside its text until the row is narrower than a threshold, then stacks
    /// it underneath. The threshold is a width, and Windows' text size is not part of it: unscaled, at 225% text
    /// the row never stacks, and the long drop-downs crush their row's text into a column one word wide ("Optio /
    /// ns"). Scaling the threshold with the text makes a row stack once its words stop fitting.
    ///
    /// <para>
    /// The base widths are ours, set where a row at 100% text stops fitting. Read once at start-up, so a text-size
    /// change applies from the next launch.
    /// </para>
    /// </summary>
    private void ScaleSettingsWrapToTextSize()
    {
        double textScale = new Windows.UI.ViewManagement.UISettings().TextScaleFactor;

        Resources["SettingsCardWrapThreshold"] = 476 * textScale;
        Resources["SettingsCardWrapNoIconThreshold"] = 286 * textScale;
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        string report =
            $"""
            Ripcord unhandled exception
            When:    {DateTimeOffset.Now:O}
            Message: {e.Message}

            {e.Exception}
            """;

        LastCrashReport = report;
        System.Diagnostics.Debug.WriteLine(report);
        TryWriteCrashLog(report);

        // Keep the process alive so the report can actually be read and the user can navigate away. Without
        // this the window vanishes and the exception goes with it.
        e.Handled = true;
    }

    private const uint MessageBoxIconError = 0x10;

    // DllImport rather than LibraryImport, for the reason AppEffects gives.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    private static void TryWriteCrashLog(string report)
    {
        try
        {
            // Deliberately NOT App.Services.Paths. Every other surface goes through the graph, but this one runs
            // when something has already gone wrong — including, possibly, the graph's own construction — and a
            // crash reporter that needs the composition root to be intact cannot report the crash you most want
            // to read. Constructing paths directly costs nothing and depends on nothing.
            string path = Path.Combine(new DefaultPlatformPaths().StateDirectory, "crash.log");
            File.AppendAllText(path, report + Environment.NewLine + new string('-', 80) + Environment.NewLine);
        }
        catch (Exception)
        {
            // Diagnostics must never themselves crash the app; the Debug output above is the fallback.
        }
    }
}
