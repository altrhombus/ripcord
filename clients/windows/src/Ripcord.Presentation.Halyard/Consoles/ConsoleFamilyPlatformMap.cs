using Ripcord.Presentation.Consoles;
using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Presentation.Halyard.Consoles;

/// <summary>
/// Translates between a console family and the Halyard platform enum. Kept off <see cref="ConsoleFamily"/>,
/// which is free of protocol references.
/// </summary>
public static class ConsoleFamilyPlatformMap
{
    /// <summary>
    /// The Halyard platform for <paramref name="family"/>. Anything that is not PS4 resolves to PS5, matching
    /// <see cref="ConsoleFamily.ForPlatformName"/>'s rule that an unknown value means PS5.
    /// </summary>
    public static HalyardConsolePlatform ToHalyardPlatform(this ConsoleFamily family)
    {
        ArgumentNullException.ThrowIfNull(family);
        return family == ConsoleFamily.Ps4 ? HalyardConsolePlatform.Ps4 : HalyardConsolePlatform.Ps5;
    }

    /// <summary>The family for a Halyard platform.</summary>
    public static ConsoleFamily ToFamily(this HalyardConsolePlatform platform)
        => platform == HalyardConsolePlatform.Ps4 ? ConsoleFamily.Ps4 : ConsoleFamily.Ps5;
}
