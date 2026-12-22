using Ripcord.Core.Consoles;
using Ripcord.Core.Sessions;

namespace Ripcord.Presentation.Sessions;

/// <summary>How a session reached the console.</summary>
public enum StreamingRoute
{
    /// <summary>Straight at the console's address on this network.</summary>
    Local,

    /// <summary>Through the signed-in account's rendezvous, which also reaches a console on another network.</summary>
    Account,
}

/// <summary>Which route a console would take, and why.</summary>
/// <param name="Reason">Shown to the user.</param>
public sealed record StreamingRouteChoice(StreamingRoute Route, string Reason);

/// <summary>Whether this build can stream at all, and if not, what to tell the user.</summary>
/// <param name="Detail">Shown verbatim. Names what is missing and where to put it.</param>
public sealed record StreamingAvailability(bool Available, string Detail);

/// <summary>
/// Opens a streaming session against a paired console, by whichever route can reach it. Choosing the route
/// and opening it are separate calls so a surface can say which route it is about to take.
/// </summary>
public interface IStreamingSessionSource
{
    /// <summary>
    /// Whether a session can be opened by any route. False when the build is missing the protocol constants
    /// streaming needs.
    /// </summary>
    StreamingAvailability Availability { get; }

    /// <summary>
    /// Which route this console would take right now. Never throws: an implementation that cannot tell says
    /// so in the reason and picks the one more likely to work.
    /// </summary>
    Task<StreamingRouteChoice> ChooseRouteAsync(PairedConsole console, CancellationToken cancellationToken);

    /// <summary>
    /// Open a session by <paramref name="route"/>. Disposing the returned session releases everything the
    /// route holds open. Throws on failure, with a message meant for the user.
    /// </summary>
    /// <param name="loginPin">
    /// Asked for the console's login passcode when its user is locked. The bool says whether a previous
    /// attempt was rejected.
    /// </param>
    /// <param name="progress">Connect-stage lines for the UI.</param>
    Task<IStreamingSession> OpenAsync(
        PairedConsole console,
        StreamingRoute route,
        Func<bool, CancellationToken, Task<string?>>? loginPin,
        IProgress<string>? progress,
        CancellationToken cancellationToken);
}
