using Ripcord.Protocol.Halyard.Common.Crypto;

namespace Ripcord.Protocol.Halyard.Discovery;

/// <summary>
/// Recovers the account route's 16-byte registration seed from the console's published <c>customData1</c>
/// text, under the <paramref name="data1"/>/<paramref name="data2"/> (16 bytes each) the connect command
/// carried. The engine implements it; this assembly only names the seam.
/// </summary>
/// <returns>
/// The seed, or <see langword="null"/> when the text is malformed or the family's constants are absent. A
/// wrong <paramref name="data1"/>/<paramref name="data2"/> is not detectable here: it yields a seed the
/// registration then fails with.
/// </returns>
public delegate byte[]? HalyardAccountSeedRecovery(
    HalyardConsolePlatform platform, byte[] data1, byte[] data2, string customData1);
