using System.Security.Cryptography;

namespace Ripcord.Cloud.Halyard;

/// <summary>
/// This client's <c>localHashedId</c> — the 20-byte value a peer publishes in its signaling OFFER and then
/// names itself by in the 9303 control prelude. It is how the console ties an incoming registration transport
/// back to the OFFER that announced it, and so to the session whose sealed seed the registration must decrypt
/// against.
///
/// <para>
/// <b>It is fresh per connection, not a per-machine constant.</b> Our own capture of the vendor client shows
/// two connections of a single pairing carrying two different ids, so the value is minted anew for each
/// connection rather than derived from anything durable. (An earlier reading took it for a stable per-machine
/// digest; the capture refuted that.) The console holds no preimage it could recompute the id from — the OFFER
/// carries the id, never its source — so its only job is to be identical in the OFFER and the prelude of the
/// same connection and distinct from other connections'. A fresh random value satisfies both.
/// </para>
///
/// <para>
/// <b>[X]</b> — derived from our own capture, not proven against a console as the registration fix. If a fresh
/// random id is still rejected, the id is a per-connection <em>derivation</em> we have yet to recover (digests
/// over the device id and the account id were already eliminated); random is the simplest realisation of what
/// the wire shows the console needing.
/// </para>
/// </summary>
public static class HalyardLocalHashedId
{
    /// <summary>Twenty bytes, matching every observed value.</summary>
    public const int Length = 20;

    /// <summary>
    /// A fresh id for one connection. Draw it once per connection and thread the same bytes into both the OFFER
    /// and the 9303 prelude, so the two agree while differing from any other connection's.
    /// </summary>
    public static byte[] Fresh() => RandomNumberGenerator.GetBytes(Length);
}
