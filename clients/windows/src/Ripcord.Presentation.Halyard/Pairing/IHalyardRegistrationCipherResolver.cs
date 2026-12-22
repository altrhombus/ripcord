using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Presentation.Halyard.Pairing;

/// <summary>
/// What one resolution produced: the cipher, where it came from, and the field-cipher context key that came
/// with it. The account ("web") pairing route decrypts the console's delivered registration seed with the same
/// context key the registration cipher was built with, so both come from one source.
/// </summary>
/// <param name="Source">
/// Which source won and, when a located fixture lost, why. Shown to the user verbatim on a pairing failure.
/// </param>
/// <param name="ContextKey">
/// The 16-byte field-cipher context key from the winning source. Empty when <see cref="Cipher"/> is
/// unavailable, so a caller that needs it checks the length.
/// </param>
public sealed record HalyardRegistrationCipherResolution(
    IHalyardRegistrationCipher Cipher,
    string Source,
    ReadOnlyMemory<byte> ContextKey);

/// <summary>
/// Finds the registration cipher for a console family, from whichever source this build and machine can offer.
/// </summary>
public interface IHalyardRegistrationCipherResolver
{
    /// <summary>
    /// Resolve for <paramref name="platform"/>. The cipher is never null: when nothing can serve the family the
    /// result carries an unavailable cipher, so check <see cref="IHalyardRegistrationCipher.IsAvailable"/>.
    /// </summary>
    HalyardRegistrationCipherResolution Resolve(HalyardConsolePlatform platform);
}
