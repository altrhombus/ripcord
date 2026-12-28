namespace Ripcord.Presentation.Sessions;

using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Resources;

/// <summary>How far along the connect sequence is. Three phases, one per dash of the progress trail.</summary>
public enum ConnectPhase
{
    /// <summary>Bringing up the decoder and checking this build can speak the protocol.</summary>
    Preparing,

    /// <summary>Waiting on the console to leave standby.</summary>
    Waking,

    /// <summary>Opening the session.</summary>
    Connecting,
}

/// <summary>One step of the connect sequence, as the user is told about it.</summary>
/// <param name="Headline">What is happening now, in the player's words.</param>
/// <param name="Detail">Why, or what it is waiting on. Rendered verbatim.</param>
/// <param name="Terminal">The sequence has stopped here and will not continue without the user.</param>
/// <param name="Phase">How far along, for the trail. A terminal stage keeps the phase it failed in.</param>
/// <param name="Technical">A failure's raw reason, shown small beneath it for a bug report; empty otherwise.</param>
public sealed record ConnectStage(string Headline, string Detail, bool Terminal, ConnectPhase Phase, string Technical = "");

/// <summary>Everything a caller needs to open the session.</summary>
/// <param name="Config">The session config, already corrected for the console's generation.</param>
/// <param name="Route">Local or through the account, with the reason already reported as a stage.</param>
/// <param name="Notice">
/// Something the connect changed from what the user chose, such as H.264 in place of HEVC; null if nothing.
/// </param>
public sealed record ConnectPlan(SessionConfig Config, StreamingRoute Route, string? Notice = null);

/// <summary>
/// The connect sequence: guard, configure, bring up video, check the client can speak the protocol at all,
/// wake the console, choose a route. Returns a <see cref="ConnectPlan"/> when a session can be opened, and
/// <see langword="null"/> when it cannot, in which case the last stage reported was terminal and says why.
///
/// <para>
/// Each phase reports its stage before it runs, so a hang leaves the phase's name on screen. Device access is
/// behind <see cref="IVideoPipelinePreparer"/>. The caller builds the session controller and starts the
/// stream from the returned plan.
/// </para>
/// </summary>
public sealed class ConnectFlow
{
    private readonly IStreamingSessionSource _sessions;
    private readonly IConsoleWakeCoordinator _wake;
    private readonly IVideoPipelinePreparer _video;
    private readonly Func<Task<bool>>? _hevcDecodeAvailable;

    /// <param name="hevcDecodeAvailable">
    /// Whether this PC can decode HEVC (<see cref="Settings.IVideoCapabilitiesProbe.IsHevcDecodeAvailableAsync"/>).
    /// Without a decoder the connect asks for H.264 and SDR. Null skips the check.
    /// </param>
    public ConnectFlow(
        IStreamingSessionSource sessions,
        IConsoleWakeCoordinator wake,
        IVideoPipelinePreparer video,
        Func<Task<bool>>? hevcDecodeAvailable = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _wake = wake ?? throw new ArgumentNullException(nameof(wake));
        _video = video ?? throw new ArgumentNullException(nameof(video));
        _hevcDecodeAvailable = hevcDecodeAvailable;
    }

    /// <summary>
    /// Run the sequence. <paramref name="stages"/> is reported synchronously on whichever thread the flow is
    /// on; a UI caller marshals, for example through <c>ObservableState.Mutate</c>.
    /// </summary>
    public async Task<ConnectPlan?> RunAsync(
        PairedConsole? console,
        RipcordSettings settings,
        IProgress<ConnectStage> stages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(stages);

        if (console is null)
        {
            Report(stages, Strings.Connect_NoConsoleHeadline, Strings.Connect_NoConsoleDetail, terminal: true, ConnectPhase.Preparing);
            return null;
        }

        SessionConfig config = ConfigureFor(console, settings);

        // Checked before the decoder is built. Awaited on the caller's context, unlike the awaits below: the
        // video pipeline is prepared next and builds XAML, which only the UI thread may touch.
        string? codecNote = null;
        if (config.CodecPreference == VideoCodec.Hevc)
        {
            HevcCheck hevc = await CheckHevcDecodeAsync(cancellationToken);
            if (hevc == HevcCheck.Cancelled)
            {
                return null;   // the user left while the check ran
            }

            if (hevc != HevcCheck.Available)
            {
                // The note tells a PC that can't decode HEVC from a check that failed or timed out.
                config = config with { CodecPreference = VideoCodec.H264, RequestedDynamicRange = DynamicRange.Sdr };
                codecNote = hevc == HevcCheck.Unavailable
                    ? Strings.Connect_HevcUnavailable
                    : Strings.Connect_HevcCheckFailed;
            }
        }

        Report(stages, Strings.Connect_PreparingVideoHeadline, Strings.Connect_PreparingVideoDetail, terminal: false, ConnectPhase.Preparing);
        PreparedVideo prepared;
        try
        {
            prepared = await _video.PrepareAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null; // the user left before the device came up
        }
        catch (Exception ex)
        {
            // The exception message is the diagnosis; see IVideoPipelinePreparer.
            stages.Report(new ConnectStage(
                Strings.Connect_VideoFailedHeadline, Strings.Connect_VideoFailedDetail, Terminal: true,
                ConnectPhase.Preparing, ex.Message));
            return null;
        }

        // HDR is requested when it will reach the panel or Ripcord can tone-map it for an SDR one. SDR only
        // where neither is possible.
        if (config.RequestedDynamicRange == DynamicRange.Hdr && !prepared.CanPresentHdr && !prepared.CanToneMapHdr)
        {
            config = config with { RequestedDynamicRange = DynamicRange.Sdr };
        }

        Report(stages, Strings.Connect_CheckingCredentialsHeadline, Strings.Connect_CheckingCredentialsDetail, terminal: false, ConnectPhase.Preparing);

        // Fatal: without the interop constants the handshake can never complete.
        StreamingAvailability streaming = _sessions.Availability;
        if (!streaming.Available)
        {
            stages.Report(new ConnectStage(
                Strings.Connect_NoConstantsHeadline, Strings.Connect_NoConstantsDetail, Terminal: true,
                ConnectPhase.Preparing, streaming.Detail));
            return null;
        }

        if (!await EnsureAwakeAsync(console, stages, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // The route and its reason are reported before it is taken: the account route takes tens of seconds.
        StreamingRouteChoice choice;
        try
        {
            choice = await _sessions.ChooseRouteAsync(console, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Reported, not thrown: the page runs this fire-and-forget.
            ReportFailure(stages, Strings.Session_CouldNotConnect, ex, ConnectPhase.Connecting);
            return null;
        }

        Report(
            stages,
            Strings.Connect_ConnectingHeadline,
            codecNote is null ? choice.Reason : $"{choice.Reason} {codecNote}",
            terminal: false,
            ConnectPhase.Connecting);
        return new ConnectPlan(config, choice.Route, codecNote);
    }

    /// <summary>How long the HEVC check may take before the connect goes ahead with H.264.</summary>
    public static readonly TimeSpan HevcCheckTimeout = TimeSpan.FromSeconds(5);

    private enum HevcCheck { Available, Unavailable, CouldNotCheck, Cancelled }

    /// <summary>
    /// Whether HEVC can be decoded here. No check given means assume so. A check that fails or takes longer than
    /// <see cref="HevcCheckTimeout"/> could not tell, and the connect goes ahead with H.264.
    /// </summary>
    private async Task<HevcCheck> CheckHevcDecodeAsync(CancellationToken cancellationToken)
    {
        if (_hevcDecodeAvailable is null)
        {
            return HevcCheck.Available;
        }

        try
        {
            return await _hevcDecodeAvailable().WaitAsync(HevcCheckTimeout, cancellationToken).ConfigureAwait(false)
                ? HevcCheck.Available
                : HevcCheck.Unavailable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HevcCheck.Cancelled;
        }
        catch (Exception)
        {
            return HevcCheck.CouldNotCheck;
        }
    }

    /// <summary>
    /// The session config for this console. PS4 Remote Play is H.264 / SDR only, so both are forced whatever the
    /// user's setting: requesting HEVC makes the console reject the launchSpec silently (no SESSION_REPLY, so no
    /// stream). The same config feeds the launchSpec and the decode pipeline, which must agree.
    /// </summary>
    private static SessionConfig ConfigureFor(PairedConsole console, RipcordSettings settings)
    {
        SessionConfig config = settings.ToSessionConfig();

        return string.Equals(console.Platform, "Ps4", StringComparison.OrdinalIgnoreCase)
            ? config with { CodecPreference = VideoCodec.H264, RequestedDynamicRange = DynamicRange.Sdr }
            : config;
    }

    /// <summary>
    /// Wake the console if it is in standby. Returns false when the wake timed out, threw or was cancelled;
    /// a terminal stage is reported for the first two. A console that does not answer discovery still proceeds.
    /// </summary>
    private async Task<bool> EnsureAwakeAsync(
        PairedConsole console,
        IProgress<ConnectStage> stages,
        CancellationToken cancellationToken)
    {
        // The coordinator's progress lines replace the headline. Not Progress<T>: it posts to the captured
        // SynchronizationContext, so a wake line could arrive after the stage that follows it.
        var wakeProgress = new SynchronousProgress<string>(
            line => Report(stages, line, Strings.Connect_WakeDetail, terminal: false, ConnectPhase.Waking));

        ConsoleWakeOutcome outcome;
        try
        {
            outcome = await _wake.EnsureAwakeAsync(console, wakeProgress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false; // the user left mid-wake
        }
        catch (Exception ex)
        {
            // Reported, not thrown, as for the route.
            ReportFailure(stages, Strings.Connect_DidNotWakeHeadline, ex, ConnectPhase.Waking);
            return false;
        }

        if (outcome == ConsoleWakeOutcome.TimedOut)
        {
            Report(stages, Strings.Connect_DidNotWakeHeadline, Strings.Connect_DidNotWakeDetail, terminal: true, ConnectPhase.Waking);
            return false;
        }

        return true;
    }

    private static void Report(
        IProgress<ConnectStage> stages, string headline, string detail, bool terminal, ConnectPhase phase)
        => stages.Report(new ConnectStage(headline, detail, terminal, phase));

    /// <summary>A final stage from an exception: plain words (FailureCopy), with the raw message beneath.</summary>
    private static void ReportFailure(IProgress<ConnectStage> stages, string headline, Exception ex, ConnectPhase phase)
    {
        PlainFailure failure = FailureCopy.ForConnect(ex.Message);
        stages.Report(new ConnectStage(headline, failure.Message, Terminal: true, phase, failure.Technical));
    }

    /// <summary>An <see cref="IProgress{T}"/> that calls its handler synchronously instead of posting it.</summary>
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
