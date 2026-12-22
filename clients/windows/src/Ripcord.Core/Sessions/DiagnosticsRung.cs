namespace Ripcord.Core.Sessions;

/// <summary>
/// How much of the stream HUD is on screen: the disclosure ladder. The rung-1 notice is not a member: it
/// appears and clears on its own and cannot be selected. In Core because it is also a persisted preference.
/// </summary>
public enum DiagnosticsRung
{
    /// <summary>Nothing but the game, and the rung-1 notice if there is something to say.</summary>
    Hidden,

    /// <summary>The summary strip: verdict, four numbers, capability pills.</summary>
    Summary,

    /// <summary>The full instrument panel.</summary>
    Full,
}
