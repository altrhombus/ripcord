using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Presentation.Halyard.Pairing;

/// <summary>
/// What one resolution produced: whether the registration constants are available, where they came from, and
/// the field-cipher context key. The account ("web") pairing route decrypts the console's delivered
/// registration seed with it.
/// </summary>
/// <param name="Source">
/// Which source won and, when a located fixture lost, why. Shown to the user verbatim on a pairing failure.
/// </param>
/// <param name="ContextKey">
/// The 16-byte field-cipher context key from the winning source. Empty when nothing is available, so a
/// caller that needs it checks the length.
/// </param>
public sealed record HalyardRegistrationConstants(
    bool IsAvailable,
    string Source,
    ReadOnlyMemory<byte> ContextKey);

/// <summary>
/// Finds the registration constants for a console family, from whichever source this build and machine can offer.
/// </summary>
public interface IHalyardRegistrationConstantsResolver
{
    /// <summary>
    /// Resolve for <paramref name="platform"/>. Never null: when nothing can serve the family the result says
    /// so, with the reason in <see cref="HalyardRegistrationConstants.Source"/>.
    /// </summary>
    HalyardRegistrationConstants Resolve(HalyardConsolePlatform platform);
}
