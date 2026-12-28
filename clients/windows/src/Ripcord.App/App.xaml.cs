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
    /// The main window, kept for its content root and its <c>Activated</c> event. A page reaches window-level
    /// operations through <see cref="RipcordAppServices.Shell"/>, not by casting this to <c>MainWindow</c>.
    /// </summary>
    public static Window? MainWindow { get; private set; }

    /// <summary>
    /// The application graph, built in <see cref="OnLaunched"/> before anything can navigate. Throws if
    /// requested before then.
    /// </summary>
    public static RipcordAppServices Services => _services ?? throw new InvalidOperationException(
        "RipcordAppServices was requested before App.OnLaunched built it.");

    /// <summary>
    /// The app's single reader of the controller, and the arbiter of which surface owns it. It does not start
    /// reading until a window asks: building a GameInput component before window content exists can crash
    /// natively.
    /// </summary>
    public static InputRouter Input => _input ?? throw new InvalidOperationException(
        "InputRouter was requested before App.OnLaunched built it.");

    /// <summary>Full text of the most recent unhandled exception, for the diagnostics UI to surface.</summary>
    public static string? LastCrashReport { get; private set; }

    /// <summary>An unhandled exception was survived and nothing has told the person yet.</summary>
    public static bool RecoveryUnseen { get; set; }

    /// <summary>Where crash.log is written.</summary>
    public static string CrashLogDirectory => new DefaultPlatformPaths().StateDirectory;

    /// <summary>What the command line asked for, parsed once at startup.</summary>
    public static LaunchIntent Launch { get; private set; } = LaunchIntent.Shell;

    public App()
    {
        InitializeComponent();

        // Without this an unhandled exception terminates the process with nothing written anywhere.
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // The graph is built before the window: MainWindow's constructor and every page resolve from it.
        // Environment.GetCommandLineArgs, because the activation args are empty for an ordinary launch with
        // arguments.
        string[] command = Environment.GetCommandLineArgs();
        Launch = LaunchIntent.Parse(command.Length > 1 ? command[1..] : []);

        DispatcherQueue uiThread = DispatcherQueue.GetForCurrentThread();

        // Before the window: AccessibilitySettings only raises its change event for an instance created on a
        // thread with a message pump.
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
            // No engine, no app: say so in a window and leave.
            TryWriteCrashLog(ex.ToString());
            _ = MessageBoxW(
                IntPtr.Zero,
                string.Format(CultureInfo.CurrentCulture, Strings.Engine_Unavailable_Message, ex.Reason),
                Strings.Engine_Unavailable_Title,
                MessageBoxIconError);
            Environment.Exit(1);
            return;
        }

        // The sign-in web view's profile lives with the rest of the app's data. The default is a folder beside
        // the exe, which may not be writable. Set before any web view exists.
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
    /// Scales the width below which a settings row stacks its control under its text by Windows' text size, so
    /// a row stacks once its words stop fitting. Read once at start-up: a text-size change applies from the next
    /// launch.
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
        RecoveryUnseen = true;
        System.Diagnostics.Debug.WriteLine(report);
        TryWriteCrashLog(report);

        // Keep the process alive so the report can be read.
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
            // Not App.Services.Paths: this must work when the graph's own construction is what failed.
            string path = Path.Combine(new DefaultPlatformPaths().StateDirectory, "crash.log");
            File.AppendAllText(path, report + Environment.NewLine + new string('-', 80) + Environment.NewLine);
        }
        catch (Exception)
        {
            // Diagnostics must never themselves crash the app; the Debug output above is the fallback.
        }
    }
}
