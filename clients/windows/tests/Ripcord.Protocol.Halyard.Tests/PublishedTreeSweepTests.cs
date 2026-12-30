using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Xunit;

namespace Ripcord.Protocol.Halyard.Tests;

/// <summary>
/// Sweeps the committed text, its history and its commit messages for material the project's redaction policy
/// forbids.
///
/// <para><see cref="DetectorContract"/> is a table of inputs this sweep must catch and inputs it must tolerate,
/// each with the <see cref="LineContext"/> it must do so in; finding another gap means adding a row. Every row
/// runs through <see cref="ScanLine"/>, the one function the file sweep also uses.
/// <see cref="EveryAllowlistEntry_SuppressesSomethingReal"/> requires every allowlist entry to match something.
/// What no pattern can reach is pinned by value (<see cref="PinnedDataFiles"/>,
/// <see cref="PinnedConstants"/>).</para>
///
/// <para><see cref="CommitMessages_CarryNoUnredactedValues"/> covers commit messages. Commit metadata other
/// than the message (author identity, timestamps) is outside every guard here.</para>
/// </summary>
public class PublishedTreeSweepTests
{
    /// <summary>Values that are legitimately committed, each with the reason it identifies nobody.</summary>
    // The allowlists must be leak-shaped to work, so the tables are exempt from the sweep. The prose around
    // them is swept like any other prose.
    // <sweep:fixtures>
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["00000000000005ae"] = "the v2 probe-report payload carrying MTU 1454 - a protocol constant, identical for every console",
        ["172.20.0.5"] = "synthetic console address in protocol-lab's redactor tests: it must lie outside the synthetic LANs, which the redactor deliberately prints as they are",
        ["172.20.0.9"] = "synthetic client address in protocol-lab's redactor tests, for the same reason",
        ["271fa4e2"] = "SHA-256 prefix of the vendor DLL we analysed - provenance evidence",
        ["fddb4"] = "the suffix half of that same vendor DLL hash",
        ["01000000d08c9ddf"] = "the DPAPI blob magic - a fixed Windows constant, not per-machine",
        ["0000000700410080"] = "the duid's 8-byte constant prefix - identical for every client",
        ["1a2b3c4d5e6f0011"] = "this project's synthetic registration key",
        ["00112233445566778899aabbccddeeff"] = "synthetic filler used in the 3DS probe examples",
        ["32767"] = "Int16.MaxValue, the wire's full stick deflection; written as a range with an ellipsis in PadSnapshot.swift",
        ["00:11:22:33:44:55"] = "synthetic MAC fixture",
        ["00b18cd0"] = "a Takion TSN sequence number - protocol structure",
        ["4825"] = "a Takion TSN sequence number - protocol structure",
        ["000000215100"] = "a Takion length encoding, given as an observed wire form",
        ["9b4938"] = "an illustrative SourceLink commit suffix in a comment about trimming it",
        ["c200000000000000"] = "the reflected GCM reduction polynomial - a constant from the GCM spec",
        ["01020408102040801b36"] = "the AES Rcon schedule - a constant from FIPS-197",
        ["020004022400551234"] = "a counted-list frame example from the spec's own field tables",
        ["0000000000fe0000"] = "a heartbeat frame - protocol structure, shown to explain a desync",
        ["0000000002010000"] = "a control frame header - protocol structure",
        ["00000000000005ae"] = "the RPCS probe-report payload's 8-byte MTU field (be16 path MTU at offset 6, rest zero) - a protocol byte pattern / network link MTU, identifies no person, console or account",
        ["75ac33636696"] = "six independent single bytes, one per wrong-passcode attempt - the passage's point is that each differs",
        ["080852020a00"] = "a Takion DISCONNECT{reason=\"\"} protobuf - identical across sessions, generic structure",
        ["10111314151617"] = "a Takion chunk-type enumeration, given as a byte list in the specs",
        ["0B0101000100"] = "a session-transport frame header - protocol structure",
        ["84D000000000"] = "a session-transport length field - protocol structure",
        ["080110AE0B2001"] = "a Takion control protobuf in a 3DS test comment - generic structure",
        ["080110AE0B180120AE0B"] = "the same protobuf with an extra field - generic structure",
        ["0000b18ccf000000000000000000010014000048230015000000081ffa01020809"] =
            "a captured Takion DATA chunk, the reassembly parser's ground truth - header structure, tag and TSN, no key material",
        ["0000004823000000000000000003000010000048230001900000000000"] =
            "a captured Takion SACK, same - the retransmit tests parse it and assert the gap blocks",
        ["69c4e0d86a7b0430d8cdb78070b4c55a"] =
            "the FIPS-197 AES-128 ECB known-answer ciphertext - a published NIST vector, in the 3DS test runner",
        ["ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"] =
            "the base64 alphabet itself, in the 3DS port's encoder - RFC 4648 table 1, not a value",

        // The PS3 port's arrivals. Four of the six were chosen to be recognisable: a counting pattern, a float
        // whose bytes are its own reverse.
        ["10111213202122303132404142"] =
            "the H.264 level_idc values cellVdec accepts, swept 0..255 on hardware - the published "
            + "level ladder of ITU-T H.264 Annex A, identical on every PS3",
        ["3FF0000000000000"] =
            "IEEE-754 1.0, big-endian. Chosen in control_proto_test.c as the one double whose little-"
            + "endian form is its own reverse, so it cannot hide a byte-order mistake",
        ["000000000000F03F"] =
            "that same 1.0, little-endian - the two halves of the byte-order test, and the reason the "
            + "value was picked",
        ["c0ba8a3cd5620400"] =
            "the little-endian u64 of the account id 1234567890123456, which IsSyntheticFiller already "
            + "names as filler - this is that same made-up id after the encoder under test ran on it",
        ["81985529216486895"] =
            "0x0123456789ABCDEF in decimal. All-digits, so it reads as hex to the detector; the test "
            + "declaring it says it is a counting pattern so nothing there resembles anybody's account",
        ["1a2b"] =
            "the leading hex of this project's own synthetic registration key, quoted as the fragment "
            + "\"1a2b...\" in prose explaining that a hex account id typed into the box travels as its "
            + "characters. The full value is allowlisted above; the ellipsis is what draws the detector",

    };

    /// <summary>
    /// Allowed in <b>commit messages</b> only. Separate from <see cref="Allowed"/> because this corpus can be
    /// absent (a source archive has no history), and its entries must not then read as dead.
    /// <see cref="IsAllowed"/> consults this one for the message sweep only.
    /// </summary>
    private static readonly Dictionary<string, string> AllowedInMessages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0000000000fe"] =
            "the heartbeat frame from that same message, six bytes of it - protocol structure, and the "
            + "longer form is already allowlisted above for the docs explaining the desync",
        ["deadbeefcafebabe1234"] =
            "this file's own synthetic contract value, quoted in two later commit messages explaining the "
            + "gap it exposed - made up, and the whole point of it is that it looks like a secret",
        ["2001:db8a::"] =
            "the RFC 3849 near-miss from the contract table, quoted in the commit message that added it - "
            + "documentation-adjacent by construction and routed nowhere",
        ["00000001674d4028"] =
            "an Annex-B start code and the SPS header behind it - profile 77, level 0x28 - quoted in the "
            + "message that opened vdec at the level the stream declares. Codec structure, and the same "
            + "eight bytes lead every stream of that shape",
        ["a8d751ecc65d1be8"] =
            "a digest of one decoded luma plane, quoted as the point at which ffmpeg and openh264 agreed "
            + "bit-for-bit. A one-way hash of picture content from our own capture: it names no console, "
            + "account or session, and its only use is that two decoders produced the same one",
        ["7.4.1.1"] =
            "ITU-T H.264 section 7.4.1.1, quoted in the message of the commit that allowlists the same "
            + "clause number for the other corpora. Four dotted small integers are indistinguishable "
            + "from an address to the detector and this one is a citation - it routes nowhere, and the "
            + "spec it cites is the reason this project can parse a slice header at all",
    };
    // </sweep:fixtures>

    // A hex run may be introduced by 0x and must not touch other word characters. A \b anchor cannot express
    // this: in "0x4825" there is no boundary between x and 4.
    private const string HexStart = @"(?<![0-9a-zA-Z])(?:0[xX])?";
    private const string HexEnd = @"(?![0-9a-zA-Z])";

    /// <summary>
    /// The one commit message this sweep does not read: the synthetic merge a forge builds for a pull request,
    /// <c>Merge &lt;40 hex&gt; into &lt;40 hex&gt;</c>, whose SHAs trip <see cref="LongHex"/>. Matched as a whole
    /// message, never as a line, so a forge merge carrying any added prose is read like any other commit.
    /// <see cref="ForgeMergeCommit_IsSkippedWholeAndNothingElseIs"/> pins both halves.
    /// </summary>
    private static readonly Regex ForgeMergeCommitMessage =
        new(@"^\s*Merge [0-9a-fA-F]{40} into [0-9a-fA-F]{40}\s*$", RegexOptions.Compiled);

    private static readonly Regex TruncatedHex =
        new(HexStart + @"([0-9a-fA-F]{4,})(?:…|\.\.\.)", RegexOptions.Compiled);

    private static readonly Regex SuffixTruncatedHex =
        new(@"(?:…|\.\.\.)([0-9a-fA-F]{4,})" + HexEnd, RegexOptions.Compiled);

    /// <summary>
    /// Twelve, not eight: eight-character hex collides with RVAs (<c>FUN_101ede80</c>), console error codes
    /// (<c>80108b13</c>) and TSNs, which this repository cites deliberately. A deliberate trade.
    /// </summary>
    private static readonly Regex LongHex =
        new(HexStart + @"([0-9a-fA-F]{12,})" + HexEnd, RegexOptions.Compiled);

    private static readonly Regex SeparatedMac =
        new(@"(?<![0-9a-zA-Z])[0-9a-fA-F]{2}(?:[:-][0-9a-fA-F]{2}){5}" + HexEnd, RegexOptions.Compiled);

    /// <summary>Six bytes and up, any of space/tab/comma: a key wrapped across lines yields short runs.</summary>
    private static readonly Regex SeparatedByteRun =
        new(@"(?<![0-9a-zA-Z])(?:[0-9a-fA-F]{2}[ \t,]+){5,}[0-9a-fA-F]{2}" + HexEnd, RegexOptions.Compiled);

    /// <summary>
    /// Any hex string literal of sixteen bytes or more, wherever it sits on the line. Applied to
    /// <b>product code only</b> (<see cref="IsProductCode"/>), where it is the entire rule: it does not depend
    /// on a declaration, on the literal sharing a line with it, or on the quoting form, and either quote
    /// character serves (product code includes <c>.py</c> files).
    ///
    /// <para>The one such literal product code holds by design is the C core's <c>Client-Type</c>, pinned below; any other
    /// has to be argued into the allowlist. Test code keeps the narrower declaration rule
    /// (<see cref="DeclaredHexConstantInTests"/>), and the forms it misses are contract rows.</para>
    /// </summary>
    private static readonly Regex CodeHexLiteral =
        new(@"[""']([0-9a-fA-F]{32,})[""']", RegexOptions.Compiled);

    /// <summary>
    /// Base64 of thirty bytes or more (40 characters) in shipping code, in both alphabets: standard and
    /// base64url (<c>-_</c>, RFC 4648 §5).
    ///
    /// <para>The 40-character floor is a decision: a 16-byte key is 24 base64 characters and is missed. Lower
    /// floors mostly surface identifier strings, brush names, XAML keys, type names and HTTP header names.</para>
    ///
    /// <para>Costs one allowlist entry, the base64 alphabet itself in the C core's encoder. Pure hex is skipped
    /// at the call site, because the hex rule has already reported it.</para>
    /// </summary>
    private static readonly Regex CodeBase64Literal =
        new(@"[""']([A-Za-z0-9+/_-]{40,}={0,2})[""']", RegexOptions.Compiled);

    private static readonly Regex PureHex = new("^[0-9a-fA-F]+$", RegexOptions.Compiled);

    /// <summary>
    /// An Xcode object identifier, as it appears throughout a <c>.pbxproj</c> and as a scheme's
    /// <c>BlueprintIdentifier</c>: exactly 24 uppercase hex digits, which <see cref="LongHex"/> would report.
    /// Xcode reassigns them whenever the IDE edits the project, so a value allowlist would not hold. Applies
    /// only in those two file types, only to that exact shape, and only to the long-hex rule. A 16-byte value, a
    /// lowercase run, or the same token anywhere else is still reported.
    /// </summary>
    private static readonly Regex XcodeObjectIdentifier = new("^[0-9A-F]{24}$", RegexOptions.Compiled);

    private static bool IsXcodeProjectFile(string relative) =>
        relative.EndsWith(".pbxproj", StringComparison.OrdinalIgnoreCase)
        || relative.EndsWith(".xcscheme", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A package checksum in a Cargo lock file: the SHA-256 of a published crates.io archive, which cargo
    /// rewrites whenever a dependency changes. Applied only in a file named <c>Cargo.lock</c>, only to a whole
    /// line of exactly this form (lowercase, as cargo writes it), and only to the long-hex rule. Hex anywhere
    /// else in the lock file is still reported.
    /// </summary>
    private static readonly Regex CargoLockChecksum = new(@"^checksum = ""[0-9a-f]{64}""$", RegexOptions.Compiled);

    private static bool IsCargoLockFile(string relative) =>
        Path.GetFileName(relative).Equals("Cargo.lock", StringComparison.Ordinal);

    /// <summary>Matches when the text immediately before a literal is a XAML identifier attribute.</summary>
    private static readonly Regex XamlIdentifierAttribute =
        new(@"x:(Uid|Name|Key)=$", RegexOptions.Compiled);

    /// <summary>
    /// The declaration-shaped rule, kept for test code only. What it misses in a test file is an accepted
    /// trade: the risk is a capture-derived constant shipped in the product, and that corpus is covered
    /// without exception above.
    /// </summary>
    private static readonly Regex DeclaredHexConstantInTests =
        new(@"\b(?:const|readonly)\b[^""=]*=\s*""([0-9a-fA-F]{32,})""", RegexOptions.Compiled);

    private static readonly Regex Ipv4 =
        new(@"(?<![0-9.])((?:\d{1,3}\.){3}\d{1,3})(?![0-9.])", RegexOptions.Compiled);

    /// <summary>
    /// The <c>%3d.%3d.%3d.%3d</c> form the console's Host header uses, octets right-aligned in three
    /// columns. <see cref="Ipv4"/> cannot see it, because the spaces break the quad, and a captured request
    /// quoted in prose carries exactly this form.
    /// </summary>
    private static readonly Regex PaddedIpv4 =
        new(@"(?<![0-9.])\d{1,3}\. {0,2}\d{1,3}\. {0,2}\d{1,3}\. {0,2}\d{1,3}(?![0-9.])", RegexOptions.Compiled);

    /// <summary>
    /// An address written as its four bytes, in brackets or braces and nothing else between them:
    /// <c>[172, 31, 0, 1]</c>, <c>{ 10, 0, 0, 1 }</c>, <c>{ 0xac, 0x1f, 0x00, 0x01 }</c>. Only a private
    /// address is reported in this form. Four small numbers in brackets are ordinary data far more often
    /// than a public address, and a private one is what a test fixture copies from a real LAN.
    /// </summary>
    private static readonly Regex ByteArrayIpv4 = new(
        @"[\[{]\s*((?:0x[0-9a-fA-F]{1,2}|\d{1,3}))\s*,\s*((?:0x[0-9a-fA-F]{1,2}|\d{1,3}))\s*,"
        + @"\s*((?:0x[0-9a-fA-F]{1,2}|\d{1,3}))\s*,\s*((?:0x[0-9a-fA-F]{1,2}|\d{1,3}))\s*[\]}]",
        RegexOptions.Compiled);

    private static bool IsPrivateAddress(string ip)
    {
        string[] parts = ip.Split('.');
        if (parts.Length != 4 || !parts.All(p => byte.TryParse(p, out _))) return false;
        byte[] o = parts.Select(byte.Parse).ToArray();
        return o[0] == 10 || (o[0] == 172 && o[1] >= 16 && o[1] <= 31) || (o[0] == 192 && o[1] == 168);
    }

    private static string ByteArrayAddress(Match m) => string.Join('.', m.Groups.Cast<Group>().Skip(1).Select(g =>
        g.Value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt32(g.Value[2..], 16).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : g.Value));

    /// <summary>Compressed form included: addresses are written with <c>::</c> in practice.</summary>
    private static readonly Regex Ipv6 = new(
        @"(?<![0-9a-zA-Z:.])(?:"
        + @"(?:[0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}"                                    // eight full groups
        + @"|(?:[0-9a-fA-F]{1,4}:)+:(?:[0-9a-fA-F]{1,4}:)*[0-9a-fA-F]{1,4}"              // groups, gap, groups
        + @"|(?:[0-9a-fA-F]{1,4}:)+:"                                                     // groups, then a gap
        + @"|::(?:[0-9a-fA-F]{1,4}:)+[0-9a-fA-F]{1,4}"                                    // gap, then two or more
                                                                                           // groups, so a C++ scope
                                                                                           // resolution is not an address
        + @")(?![0-9a-zA-Z:.])",
        RegexOptions.Compiled);

    /// <summary>
    /// Dotted decimals that are not addresses: a version attribute, and a specification clause reference. An
    /// exactly-four-part clause number like <c>sec 7.4.1.1</c> is indistinguishable from an IPv4 address to a
    /// pattern.
    ///
    /// <para>The citation word must be immediately followed by the dotted number, so "in section 3" beside a
    /// real address suppresses nothing. It is tested per line, so a genuine address sharing a line with a
    /// clause citation is missed. Both properties are contract rows.</para>
    /// </summary>
    private static readonly Regex NotAnAddressContext =
        new(@"(?i)version|net\d|\bv\d+\.\d+|TargetFramework|MaxVersionTested|MinVersion"
            + @"|\b(?:sec|section|clause|annex)\.?\s*\d+(?:\.\d+)+", RegexOptions.Compiled);

    /// <summary>
    /// The extensions swept as text. <see cref="EveryCommittedTextFile_IsSwept"/> checks on every run that no
    /// committed file falls outside this list and <see cref="BinaryExtensions"/>.
    /// </summary>
    private static readonly string[] TextExtensions =
        [".md", ".cs", ".c", ".h", ".cpp", ".hpp", ".idl", ".def", ".json", ".yml", ".yaml", ".xaml",
         ".py", ".props", ".targets", ".csproj", ".vcxproj", ".slnx", ".proto", ".sh", ".ps1",
         ".editorconfig", ".gitattributes", ".appxmanifest", ".manifest", ".svg", ".resx", ".resw",
         ".html", ".swift", ".xcconfig", ".modulemap", ".pbxproj", ".xcscheme", ".rs", ".toml",
         ".entitlements", ".plist", ".xcstrings", ".txt", ".tsv"];

    private static readonly string[] NamedFiles =
        ["NOTICE", "LICENSE", ".gitignore", "Makefile", "Cargo.lock", "pre-commit", "commit-msg", "pre-push", "find-python"];

    /// <summary>
    /// Extensions that are not text. <see cref="EveryCommittedTextFile_IsSwept"/> verifies each declaration.
    ///
    /// <para><c>.svg</c> and <c>.html</c> do not belong here and are in <see cref="TextExtensions"/>: both are
    /// text a person wrote.</para>
    ///
    /// <para>Capture types do not belong here either: "declared binary" would give a committed capture a route
    /// past the corpus guard. They are on <see cref="NeverCommitted"/>, where the answer is "fail", not "skip".
    /// <c>.gz</c> and <c>.zip</c> are absent for the same reason: a gzipped capture resolves to <c>.gz</c> and
    /// would be skipped as declared binary, so an opaque container fails as unclassified.</para>
    /// </summary>
    private static readonly string[] BinaryExtensions =
        [".png", ".ico", ".jpg", ".jpeg", ".gif", ".bmp", ".ttf", ".otf", ".pfx", ".dll", ".pri",
         ".exe", ".lib", ".pdb"];

    /// <summary>
    /// Every extension in a filename, not just the last: a gzipped capture yields its capture extension and
    /// <c>.gz</c>. <see cref="NeverCommitted"/> is matched against these, because <c>Path.GetExtension</c> sees
    /// only the last.
    /// </summary>
    private static IEnumerable<string> Extensions(string path)
    {
        string name = Path.GetFileName(path);
        for (int i = name.IndexOf('.'); i >= 0 && i < name.Length - 1; i = name.IndexOf('.', i + 1))
        {
            int next = name.IndexOf('.', i + 1);
            yield return next < 0 ? name[i..] : name[i..next];
        }
    }

    /// <summary>
    /// File types that must never be committed, whatever directory they are in. They hold raw session material:
    /// OAuth access and refresh tokens, authorization codes, WebAuthn material, account identifiers, date of
    /// birth, device ids, console names, candidate IP addresses. A <c>.gitignore</c> line naming the captures
    /// folder does not cover a capture saved anywhere else; this does. An outright refusal: not a skip, and not
    /// an allowlist entry.
    /// </summary>
    private static readonly string[] NeverCommitted =
        [".pcap", ".pcapng", ".cap", ".saz", ".har", ".etl", ".utrace", ".bin"];

    /// <summary>
    /// The two files that deliberately carry secret-shaped data, pinned by content hash so that a change is
    /// noticed. This is the only value-level check on them.
    ///
    /// <para>If one fails, do not re-pin reflexively: open the file, confirm against NOTICE's inventory that
    /// nothing per-console has appeared, and only then update the hash.</para>
    ///
    /// <para>Hashed with line endings normalised to LF, which is how git stores them.</para>
    /// </summary>
    private static readonly Dictionary<string, string> PinnedDataFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["engine/data/halyard-v1-constants.json"] =
            "9a23934f1dfa20559feda4ecc0d0aaf57a18682cd4774b3d8041a49f859e7f87",
        ["clients/windows/src/Ripcord.Cloud.Halyard/Data/halyard-oauth-client.json"] =
            "0befbe2d758c6a9349650ef3412720846d53a41eda3c021721d500cf29595cff",
    };

    /// <summary>
    /// Former paths of the pinned files. Older commits carry them there, so the history sweep skips them there
    /// too; the hash pin above covers the current content.
    /// </summary>
    private static readonly HashSet<string> PinnedDataFilesFormerPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "src/Ripcord.Protocol.Halyard/Data/halyard-v1-constants.json",
        "clients/windows/src/Ripcord.Protocol.Halyard/Data/halyard-v1-constants.json",
        "src/Ripcord.Cloud.Halyard/Data/halyard-oauth-client.json",
    };

    /// <summary>
    /// Where on a line a candidate value sits. <see cref="LongHex"/> and <see cref="SeparatedByteRun"/> see only
    /// <see cref="ProsePortion"/>, while the address, MAC and truncation patterns see the whole line.
    /// </summary>
    public enum LineContext
    {
        /// <summary>A line of a <c>.md</c>, <c>.json</c> or <c>NOTICE</c>-class file: all of it is prose.</summary>
        Prose,

        /// <summary>A trailing <c>//</c> comment on a line of code: prose the policy reaches.</summary>
        Comment,

        /// <summary>Code with no comment: a string literal, an initialiser, a fixture array.</summary>
        Code,

        /// <summary>
        /// A hex string bound to a named <c>const</c> in a <b>test</b> file: the one shape swept for value there.
        /// </summary>
        DeclaredConstant,

        /// <summary>
        /// A line of product code as <see cref="IsProductCode"/> classifies it. Every hex literal of sixteen
        /// bytes or more is swept here, in any syntax.
        /// </summary>
        ProductCode,

        /// <summary>A XAML <c>x:Uid</c>. The language allows only an identifier there, so it cannot carry data.</summary>
        XamlIdentifier,

        /// <summary>A line of an Xcode project file. See <see cref="XcodeObjectIdentifier"/>.</summary>
        XcodeProject,

        /// <summary>A package checksum line of a <c>Cargo.lock</c>. See <see cref="CargoLockChecksum"/>.</summary>
        CargoLock,
    }

    /// <summary>
    /// Values purged from this repository's history, identified by length and SHA-256 and never written down.
    /// Matched with <b>no floor, no prose scoping and no allowlist</b>, in every corpus: the detector's floors
    /// would pass a short form of a purged value. Hashes, because a literal list would put the values back.
    /// </summary>
    private static readonly (int Length, string Sha256)[] PurgedValues =
    [
        (16, "4293ff14142dd3be6bace0049d591d960bf0fe2545f59a63716443225351dca9"),
        // A session-id frame payload that had been committed under a comment asserting it was synthetic. It
        // was a real captured 0x0033 payload. CaptureProvenanceTests checks provenance claims of that kind.
        (34, "2c7b51060080c732a5c57e7d2720c389e854e912a00aaefbd0607291568b0f51"),
    ];

    /// <summary>
    /// Purged values too short to publish even as a digest: a hash of a few hex characters is recovered by
    /// trying them all. Kept as <c>length&lt;TAB&gt;sha256</c> lines in <c>docs/protocol/captures/purged-values.tsv</c>,
    /// which is private, and matched exactly like <see cref="PurgedValues"/> wherever that folder is present.
    /// </summary>
    private static readonly Lazy<(int Length, string Sha256)[]> PrivatePurgedValues = new(() =>
    {
        string path = Path.Combine(RepoRoot(), "docs", "protocol", "captures", "purged-values.tsv");
        if (!File.Exists(path)) return [];
        return File.ReadLines(path)
            .Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => line.Split('	'))
            .Select(parts => (int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts[1].Trim()))
            .ToArray();
    });

    /// <summary>
    /// Hex, possibly written with separators, from which a purged value could be reassembled. Runs of
    /// separators are allowed, and <c>:</c> and <c>.</c> are in the class.
    /// </summary>
    private static readonly Regex HexRun =
        new(@"[0-9a-fA-F](?:[ ,\t:._-]*[0-9a-fA-F])*", RegexOptions.Compiled);

    /// <summary>Every character <see cref="HexRun"/> will step over, and therefore every one to strip.</summary>
    private static readonly char[] HexRunSeparators = [' ', (char)0x09, ',', ':', '.', '-', '_'];

    /// <summary>
    /// Flattens a hex run to bare lowercase hex by dropping every character in <see cref="HexRunSeparators"/>.
    /// Not <see cref="Normalise"/>, which keeps <c>:</c>, <c>.</c> and <c>_</c>: a run has to lose every
    /// separator <see cref="HexRun"/> steps over, or its windows match no recorded digest.
    /// </summary>
    private static string FlattenHex(string run)
    {
        Span<char> buffer = stackalloc char[run.Length];
        int n = 0;
        foreach (char c in run)
        {
            if (!HexRunSeparators.Contains(c)) buffer[n++] = char.ToLowerInvariant(c);
        }

        return new string(buffer[..n]);
    }

    /// <summary>
    /// Any window of any hex run on this line whose digest is a purged value. Separator-blind, and it looks for
    /// exactly the lengths recorded, wherever they sit inside a longer run.
    /// </summary>
    private static IEnumerable<string> PurgedValueHits(string line)
    {
        foreach (Match run in HexRun.Matches(line))
        {
            string flat = FlattenHex(run.Value);
            foreach ((int length, string sha) in PurgedValues.Concat(PrivatePurgedValues.Value))
            {
                for (int i = 0; i + length <= flat.Length; i++)
                {
                    string window = flat.Substring(i, length);
                    string digest = Convert.ToHexString(
                        SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(window))).ToLowerInvariant();
                    if (digest == sha) yield return $"{length} chars, sha {sha[..12]}";
                }
            }
        }
    }

    /// <summary>
    /// What this sweep must catch, what it must tolerate, and where. One row per gap ever found: when the next
    /// gap turns up, add the row first, then change a regex to satisfy it. The <see cref="LineContext"/> column
    /// states where on the line the value sits, because the sweep does not treat every context alike.
    /// </summary>
    // Everything to the closing marker is deliberately leak-shaped and is not swept.
    // <sweep:fixtures>
    public static TheoryData<string, LineContext, bool, string> DetectorContract() => new()
    {
        // --- must catch in prose: shapes that have concealed a real value at some point ----------------
        { "0xdeadbeefcafebabe1234", LineContext.Prose, true, "the 0x prefix defeated the old \\b anchor" },
        { "deadbeefcafebabe1234", LineContext.Prose, true, "plain long hex" },
        { "0x4825abcd…", LineContext.Prose, true, "0x plus truncation" },
        { "4825abcd…", LineContext.Prose, true, "a truncated prefix - the shape of every leak found in round 1" },
        { "…fddb4c", LineContext.Prose, true, "suffix truncation, the mirror shape" },
        { "AA:BB:CC:DD:EE:FF", LineContext.Prose, true, "MAC, uppercase" },
        { "00-11-22-33-44-55", LineContext.Prose, true, "MAC, dash-separated" },
        { "001122334455aa", LineContext.Prose, true, "bare hex below the old 16-character floor" },
        { "b7 4e 2c 91 6a d3 58 0f", LineContext.Prose, true, "space-separated byte run" },
        { "b7 4e 2c 91 6a d3", LineContext.Prose, true, "six bytes - a key wrapped across lines yields short runs" },
        { "b7\t4e\t2c\t91\t6a\td3\t58", LineContext.Prose, true, "tab-separated byte run" },
        { "b7,4e,2c,91,6a,d3,58", LineContext.Prose, true, "comma-separated byte run" },
        { "172.217.16.14", LineContext.Prose, true, "public IPv4" },
        { "2600:1f18:1a2b:3c4d:5e6f:7a8b:9c0d:1e2f", LineContext.Prose, true, "global IPv6, uncompressed" },
        { "2600:1700:abcd::5", LineContext.Prose, true, "global IPv6, compressed - how a real address is actually written" },
        { "fe80::1c2d:3e4f:5a6b:7c8d", LineContext.Prose, true, "link-local, compressed" },

        // --- must catch in a trailing comment: the policy reaches a comment wherever it sits -----------
        { "0xdeadbeefcafebabe1234", LineContext.Comment, true, "a trailing comment is prose; ProsePortion must return it" },
        { "b7 4e 2c 91 6a d3 58 0f", LineContext.Comment, true, "a captured-frame shape in a trailing comment - the 3DS port carried one exactly here" },
        { "2600:1700:abcd::5", LineContext.Comment, true, "an address is caught wherever it appears" },

        // --- must catch in code: patterns that deliberately ignore the prose boundary ------------------
        { "AA:BB:CC:DD:EE:FF", LineContext.Code, true, "a MAC is a MAC in a fixture too - SeparatedMac runs on the whole line" },
        { "172.217.16.14", LineContext.Code, true, "addresses are never prose-scoped" },
        { "fe80::1c2d:3e4f:5a6b:7c8d", LineContext.Code, true, "addresses are never prose-scoped" },
        { "4825abcd…", LineContext.Code, true, "an ellipsis in code is redacted output, not a fixture" },

        // --- must TOLERATE in code: the prose-only scope, stated as a decision -------------------------
        // Sweeping bare code lines for long hex would put every crypto fixture, test vector and KDF table into
        // scope. The cost: a capture-derived constant assigned to a string literal is invisible here, so those
        // are pinned by value instead. See PinnedDataFiles and PinnedConstants.
        { "0xdeadbeefcafebabe1234", LineContext.Code, false, "long hex in a code literal is out of scope by decision, not by accident" },
        { "deadbeefcafebabe1234", LineContext.Code, false, "same trade: a bare fixture is not swept for value" },
        { "001122334455aa", LineContext.Code, false, "same trade" },
        { "b7 4e 2c 91 6a d3 58 0f", LineContext.Code, false, "a byte-array initialiser is the archetype of the noise this excludes" },

        // --- must catch in a declaration: the one exception to the prose-only scope --------------------
        { "a3f19c4e0d86a7b0430d8cdb78070b4c55a2e6f81b9d3c07a4e5f60918273645", LineContext.DeclaredConstant, true,
          "a 32-byte constant in a string literal - exactly how Client-Type is written, and it was invisible" },
        { "a3f19c4e0d86a7b0430d8cdb78070b4c", LineContext.DeclaredConstant, true, "16 bytes, the floor" },
        { "deadbeefcafebabe1234", LineContext.DeclaredConstant, false,
          "20 characters - under the 16-byte floor, a trade against 61 distinct crypto vectors in tests" },

        // --- must catch in shipping code: every syntax, because the corpus costs nothing to sweep whole ---
        // Each row is a form a declaration-shaped rule misses; .editorconfig caps lines at 120, so a long
        // constant is wrapped. The 32-byte fixture below is synthetic, generated for this table and tied to no
        // console, account or session.
        { "a3f19c4e0d86a7b0430d8cdb78070b4c55a2e6f81b9d3c07a4e5f60918273645", LineContext.ProductCode, true,
          "a synthetic 32-byte constant in shipping code - the Client-Type shape, and this rule's whole reason" },
        { "a3f19c4e0d86a7b0430d8cdb78070b4c", LineContext.ProductCode, true, "16 bytes, the floor" },
        { "        \"a3f19c4e0d86a7b0430d8cdb78070b4c55a2e6f81b9d3c07a4e5f60918273645\";",
          LineContext.Prose, true, "the value wrapped onto its own line - what the 120-column rule produces" },

        // --- must tolerate: the boundary itself, stated so it reads as a decision -----------------------
        // A hex literal in a test file is swept only when it is a const declaration. Test files hold published
        // NIST vectors and captured protocol frames; the corpus shipped to users is swept without exception.
        // This is the gap, and it is chosen.
        { "a3f19c4e0d86a7b0430d8cdb78070b4c55a2e6f81b9d3c07a4e5f60918273645", LineContext.Code, false,
          "a bare literal in a test file is out of value scope - the accepted half of the trade above" },

        // --- XAML identifier attributes: long, base64-alphabet, and structurally incapable of data ----
        { "SettingsPage_CredentialsAreProtectedWithDpapi", LineContext.XamlIdentifier, false,
          "a descriptive x:Uid is 40+ base64-alphabet characters and is an identifier, not a value" },
        { "SettingsPage_CredentialsAreProtectedWithDpapi", LineContext.ProductCode, true,
          "the same text as a bare literal is not an identifier attribute and is reported" },

        // --- Xcode object identifiers: twelve bytes of hex on every line of a project file ----------------
        { "0A1B2C3D4E5F60718293A4B5", LineContext.XcodeProject, false,
          "Xcode names every object with 24 uppercase hex digits; they are assigned, not derived from anything" },
        { "0a1b2c3d4e5f60718293a4b5", LineContext.XcodeProject, true,
          "lowercase is not the form Xcode writes, so it is not assumed to be an identifier" },
        { "0A1B2C3D4E5F60718293A4B5C6D7E8F9", LineContext.XcodeProject, true,
          "sixteen bytes in a project file is a value, not an identifier, and is reported" },
        { "0A1B2C3D4E5F60718293A4B5", LineContext.Prose, true,
          "the same token outside a project file has no such excuse and is reported" },

        // --- Cargo lock checksums: the SHA-256 of a public crate archive, one per dependency -------------
        { "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff", LineContext.CargoLock, false,
          "a lock file's checksum line names a published package, and cargo rewrites it on every update" },
        { "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF", LineContext.CargoLock, true,
          "uppercase is not the form cargo writes, so it is not assumed to be a checksum" },
        { "00112233445566778899aabbccddeeff", LineContext.CargoLock, true,
          "sixteen bytes on a checksum line is not a SHA-256 and is reported" },
        { "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff", LineContext.Prose, true,
          "the same digest outside a lock file's checksum line has no such excuse and is reported" },

        // --- must tolerate: things that are not disclosures --------------------------------------------
        { "and so on, continued…", LineContext.Prose, false, "an ordinary prose ellipsis" },
        { "192.0.2.1", LineContext.Prose, false, "RFC 5737 documentation address" },
        { "10.0.0.7", LineContext.Prose, false, "a private address in the synthetic 10.0.0.0/24 LAN" },
        { "172.20.0.5", LineContext.Prose, true, "a private address outside the synthetic LANs" },
        { "172.20.0.5", LineContext.Code, true, "and in code" },
        { "Host: 172.217. 16. 14:9295", LineContext.Prose, true, "a public address in the padded %3d Host form" },
        { "Host: 192.  0.  2.104:9295", LineContext.Prose, false, "the padded form of a documentation address" },
        { "byte[] peer = [172, 20, 0, 5];", LineContext.Code, true, "a private address outside the LANs, as bytes" },
        { "uint8_t a[4] = { 0xac, 0x14, 0x00, 0x05 };", LineContext.Code, true, "the same, as hex bytes" },
        { "{ { 192, 168, 1, 20 }, { 255, 255, 255, 0 } }", LineContext.Code, false, "a synthetic LAN address and its mask" },
        { "video_packet(10, 0, 2, 0, 0, &slice)", LineContext.Code, false, "small numbers in an argument list, not an address" },
        { "224.0.0.251", LineContext.Prose, false, "the mDNS multicast group" },
        { "239.255.255.250", LineContext.Prose, false, "the SSDP multicast group, higher in the 224.0.0.0/4 range" },
        { "Version=\"1.0.0.0\"", LineContext.Prose, false, "a version quad, not an address - decided rather than discovered" },
        { "ITU-T H.264 sec 7.4.1.1", LineContext.Prose, false,
          "a four-part specification clause is not an address - ripcord-ps3 is full of them" },
        { "the console answered from 172.217.16.14 in section 3", LineContext.Prose, true,
          "a citation word with no dotted clause after it must not suppress a real address" },
        { "fd00:1a2b:3c4d:5e6f:0011:2233:4455:6677", LineContext.Prose, false, "the declared synthetic ULA, allowed by value" },
        { "fd00:abcd:1234:5678::9", LineContext.Prose, true, "a different address in the same /8 - the prefix test used to wave this through" },
        { "2001:db8::1", LineContext.Prose, false, "RFC 3849 documentation prefix" },
        { "2001:db8a::1", LineContext.Prose, true, "2001:db8a::/32 is not RFC 3849 - the prefix test was not colon-terminated" },
        { "00000000000000000000", LineContext.Prose, false, "filler, not a value" },
    };
    // </sweep:fixtures>

    /// <summary>
    /// Values that are not in a file the sweep can usefully read, pinned by the SHA-256 of the value itself.
    ///
    /// <para><c>Client-Type</c>'s home is the bundle's <c>clientType</c> (<c>NOTICE</c> lists it), and the C core
    /// keeps one checked copy as a string literal with no comment, which the prose-scoped rules cannot see.
    /// The hash is of the constant's text, so the value is not restated here.</para>
    /// </summary>
    private static readonly Dictionary<string, (string Sha256, Func<string> Read)> PinnedConstants = new()
    {
        ["the bundle's clientType"] =
            ("426f45089cb8f0af6360e69974ba40dc249b60d8a3c98a7d6d5eac232969b010",
             () => System.Text.Json.JsonDocument
                 .Parse(File.ReadAllText(Path.Combine(RepoRoot(), "engine", "data", "halyard-v1-constants.json")))
                 .RootElement.GetProperty("clientType").GetString() ?? ""),
    };

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ripcord.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.True(dir is not null, "could not locate the repository root (no Ripcord.slnx above the test binary)");
        return dir!.FullName;
    }

    /// <summary>
    /// Lines between these markers are not swept. They bracket the tables that have to hold leak-shaped
    /// fixtures: the allowlists and <see cref="DetectorContract"/>. Everything else in this file, the docstrings
    /// included, is swept like any other file.
    /// </summary>
    private const string FixturesBegin = "// <sweep:fixtures>";
    private const string FixturesEnd = "// </sweep:fixtures>";

    /// <summary>How many fixture regions this file has. Asserted, so a wrong number of regions fails.</summary>
    private const int ExpectedFixtureRegions = 2;

    /// <summary>
    /// Which lines of the sweep's own file are exempt, and what is wrong with the markers if anything is.
    /// Fails closed: it is caller-gated to this file, markers are whole lines and not substrings, the count
    /// must match, and a marker left open is an error. Anything else is reported as an offender.
    /// </summary>
    private static (bool[] Exempt, string? Problem) FixtureRegions(string[] lines)
    {
        bool[] exempt = new bool[lines.Length];
        int open = -1;
        int pairs = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();

            if (trimmed == FixturesBegin)
            {
                if (open >= 0) return (exempt, $"fixture marker reopened at line {i + 1} without closing the one at line {open + 1}");
                open = i;
            }
            else if (trimmed == FixturesEnd)
            {
                if (open < 0) return (exempt, $"fixture marker closed at line {i + 1} without being opened");
                for (int j = open; j <= i; j++) exempt[j] = true;
                open = -1;
                pairs++;
            }
        }

        if (open >= 0) return (exempt, $"fixture marker opened at line {open + 1} is never closed, so the rest of the file would go unswept");
        if (pairs != ExpectedFixtureRegions) return (exempt, $"expected {ExpectedFixtureRegions} fixture regions, found {pairs}");

        return (exempt, null);
    }

    /// <summary>
    /// The sweep's own file, which is swept like any other except for the fixture blocks.
    ///
    /// <para>Excluded wholesale from the <em>historical</em> corpus: revisions predating the markers have
    /// leak-shaped fixtures spread through the file.</para>
    ///
    /// <para><b>The consequence:</b> three historical blobs of this file carry a dash-separated form of a
    /// purged value, eight characters of a ciphertext prefix that identify nothing, and no guard in this
    /// repository can see them. Removing them needs a history rewrite.</para>
    /// </summary>
    private static bool IsSweepOwnFile(string relative) =>
        relative.EndsWith("PublishedTreeSweepTests.cs", StringComparison.Ordinal);

    /// <summary>
    /// Build scratch and the captures folder. The doubled dot in <c>Ripcord..</c> is deliberate: MSBuild names
    /// its per-project tracking-log folder <c>&lt;Project&gt;..&lt;hash&gt;</c>, for example
    /// <c>clients/windows/src/Ripcord.Input.Interop/Ripcord..7A5F5E4B/</c>. Written with one dot it would drop
    /// every project directory under <c>src/</c> and <c>tests/</c>.
    /// </summary>
    private static bool Excluded(string relative) =>
        relative.Split('/').Any(s =>
            s is "captures" or "bin" or "obj" or "build" or ".git" or ".vs" or ".claude"
              or "node_modules" or "packages" or "Generated Files" or "ARM64" or "x64"
            || s.StartsWith("Ripcord..", StringComparison.Ordinal));

    /// <summary>
    /// Code that ships, as opposed to code that tests it: everything under <c>src/</c> and <c>tools/</c>, and
    /// everything under <c>ports/</c> or <c>ports/libripcord/</c> with no <c>tests</c> path segment.
    ///
    /// <para>It names the test segment, not the source one, so it fails closed: anything new under
    /// <c>ports/</c> is product code until a <c>tests</c> segment says otherwise.
    /// <see cref="ProductCodeClassification"/> pins both halves.</para>
    ///
    /// <para>That holds only inside a prefix this rule names. No other top-level directory is named:
    /// <c>engine/</c> is not, so its files take the test-code rules.</para>
    /// </summary>
    private static bool IsProductCode(string relative) =>
        relative.StartsWith("tools/", StringComparison.Ordinal)
        || ((relative.StartsWith("clients/", StringComparison.Ordinal)
                || relative.StartsWith("ports/", StringComparison.Ordinal))
            && !relative.Split('/').Contains("tests", StringComparer.Ordinal));

    /// <summary>
    /// The files this sweep reads: the ones git tracks. A gitignored file is not published, so it is not swept:
    /// a directory walk would report the upstream test constants under the gitignored
    /// <c>ports/*/third-party/</c>. <see cref="NeverCommitted"/> is enforced inside
    /// <see cref="EveryCommittedTextFile_IsSwept"/>, against git's list.
    ///
    /// <para>If git cannot answer (an archive, not a clone) this falls back to a directory walk filtered by
    /// <see cref="Excluded"/>, because an empty corpus would pass every assertion while checking nothing.
    /// <see cref="SweptCorpus_ContainsOnlyTrackedFiles"/> pins the property.</para>
    /// </summary>
    private static IEnumerable<string> CommittedText()
    {
        string root = RepoRoot();
        string? listing = RunGit(root, "ls-files");

        IEnumerable<string> relatives = listing is null
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/'))
            : listing.Split((char)0x0a).Select(r => r.TrimEnd((char)0x0d));

        foreach (string rel in relatives)
        {
            if (rel.Length == 0) continue;
            if (Excluded(rel)) continue;
            if (PinnedDataFiles.ContainsKey(rel)) continue;   // covered by hash instead

            if (!TextExtensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase)
                && !NamedFiles.Contains(Path.GetFileName(rel), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // Tracked but deleted in the working tree: reading it would throw.
            string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) continue;

            yield return full;
        }
    }

    /// <summary>
    /// Whether a value is tolerated <em>in this corpus</em>. The dictionaries fold case. Message-corpus entries
    /// are readable from the message sweep only, so the file sweep cannot swallow a value allowlisted only for
    /// messages.
    /// </summary>
    private static bool IsAllowed(string value, bool inMessages)
    {
        string n = Normalise(value);
        return Allowed.ContainsKey(n) || (inMessages && AllowedInMessages.ContainsKey(n));
    }

    /// <summary>
    /// A declared constant already covered by <see cref="PinnedConstants"/>. Matched against the recorded hash,
    /// not the constant's current value, so a changed value loses the exemption and fails both.
    /// </summary>
    private static bool IsPinnedConstant(string hex)
    {
        string sha = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hex)))
            .ToLowerInvariant();
        return PinnedConstants.Values.Any(c => c.Sha256.Equals(sha, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>So a dash-separated MAC is looked up as its colon-separated twin.</summary>
    private static string Normalise(string value) =>
        value.Replace('-', ':').Replace(" ", "").Replace("\t", "").Replace(",", "");

    private static bool IsSyntheticFiller(string hex)
    {
        if (hex.Distinct().Count() <= 2) return true;
        string[] whole =
        [
            "1234567890123456", "1234567890123456789", "4200000000000000042",
            "3161326233633464", "6162636431323334", "0123456789abcdef",
        ];
        return whole.Contains(hex, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether an IPv4 address may be committed without an allowlist entry: the RFC 5737 documentation
    /// ranges, loopback, the unspecified and broadcast addresses, multicast, two public examples the code
    /// names, and the three synthetic LANs this project draws private addresses from - <c>10.0.0.0/24</c>,
    /// <c>172.31.0.0/24</c> and <c>192.168.1.0/24</c>. The rest of RFC 1918 is held to the same rule as a
    /// public address. An address seen on a real network is a fact about that network whether it routes
    /// or not, and a test that needs a private address can take one from a synthetic LAN or state why not.
    /// </summary>
    private static bool IsDocumentationAddress(string ip)
    {
        // A quad that does not parse is not an address, so it is tolerated: `999.1.2.3` passes here.
        string[] parts = ip.Split('.');
        if (parts.Length != 4 || !parts.All(p => byte.TryParse(p, out _))) return true;
        byte[] o = parts.Select(byte.Parse).ToArray();

        return o[0] switch
        {
            127 or 0 or 255 => true,
            10 when o[1] == 0 && o[2] == 0 => true,
            172 when o[1] == 31 && o[2] == 0 => true,
            192 when o[1] == 168 && o[2] == 1 => true,
            192 when o[1] == 0 && o[2] == 2 => true,
            198 when o[1] == 51 && o[2] == 100 => true,
            203 when o[1] == 0 && o[2] == 113 => true,
            >= 224 and <= 239 => true,   // multicast, the whole 224.0.0.0/4 (SSDP 239.255.255.250 included)
            8 when o[1] == 8 && o[2] == 8 && o[3] == 8 => true,
            1 when o[1] == 2 && o[2] == 3 && o[3] == 4 => true,
            _ => false,
        };
    }

    /// <summary>
    /// The one synthetic ULA is allowed <em>by value</em>, not by prefix: <c>fd00:</c> is a whole /8, and a real
    /// console's address can sit in it. RFC 3849's test is colon-terminated for the same reason:
    /// <c>2001:db8abc::1</c> is not a documentation address.
    /// </summary>
    private static bool IsAllowedIpv6(string value)
    {
        string v = value.ToLowerInvariant();
        return v is "fd00:1a2b:3c4d:5e6f:0011:2233:4455:6677"      // the declared synthetic, exactly
            || v.StartsWith("2001:db8:", StringComparison.Ordinal)  // RFC 3849, incl. the "2001:db8::x" form
            // A bare range name in prose ("a ULA in fc00::/7") names a family, not a host. A full address
            // in the same range still reports, which is the distinction that matters.
            || v is "fc00::" or "fd00::" or "fe80::";
    }

    /// <summary>
    /// The prose part of a line. A comment is prose and the policy reaches it, including a trailing one, but
    /// only the comment, not the code beside it.
    /// </summary>
    private static string ProsePortion(string line)
    {
        string s = line.TrimStart();
        if (s.StartsWith("*", StringComparison.Ordinal) || s.StartsWith("#", StringComparison.Ordinal)
            || s.StartsWith("<!--", StringComparison.Ordinal) || s.StartsWith("//", StringComparison.Ordinal)
            || s.StartsWith("/*", StringComparison.Ordinal))
        {
            return line;
        }

        int slash = line.IndexOf("//", StringComparison.Ordinal);
        int block = line.IndexOf("/*", StringComparison.Ordinal);
        int at = slash >= 0 && block >= 0 ? Math.Min(slash, block) : Math.Max(slash, block);
        return at >= 0 ? line[at..] : string.Empty;
    }

    private static string Where(string root, string path, int line)
        => $"{Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')}:{line}";

    /// <summary>
    /// The whole detector, for one line. Everything that reports lives here and nowhere else, so the file sweep
    /// and the contract cannot drift apart.
    /// </summary>
    private static List<string> ScanLine(
        string line, bool isProse, bool applyAllowlist, string at, bool isProductCode = false,
        bool isMessage = false, bool isXcodeProject = false, bool isCargoLock = false)
    {
        bool Allow(string v) => applyAllowlist && IsAllowed(v, isMessage);

        List<string> found = [];

        // First, and unconditionally: no floor, no scoping, no allowlist. A purged value has no legitimate
        // presence.
        foreach (string hit in PurgedValueHits(line))
        {
            found.Add($"{at}|purged-value|{hit}");
        }

        foreach (Match m in TruncatedHex.Matches(line))
        {
            if (Allow(m.Groups[1].Value)) continue;
            found.Add($"{at}|truncated|{m.Groups[1].Value}");
        }

        foreach (Match m in SuffixTruncatedHex.Matches(line))
        {
            if (Allow(m.Groups[1].Value)) continue;
            found.Add($"{at}|suffix|{m.Groups[1].Value}");
        }

        string prose = isProse ? line : ProsePortion(line);
        if (prose.Length > 0)
        {
            foreach (Match m in LongHex.Matches(prose))
            {
                string hex = m.Groups[1].Value;
                if (IsSyntheticFiller(hex)) continue;
                if (isXcodeProject && XcodeObjectIdentifier.IsMatch(hex)) continue;
                if (isCargoLock && CargoLockChecksum.IsMatch(line)) continue;
                if (Allow(hex)) continue;
                found.Add($"{at}|hex|{hex}");
            }

            foreach (Match m in SeparatedByteRun.Matches(prose))
            {
                string flat = Normalise(m.Value);
                if (IsSyntheticFiller(flat)) continue;
                if (Allow(flat)) continue;
                found.Add($"{at}|byte-run|{flat}");
            }
        }

        foreach (Match m in (isProductCode ? CodeHexLiteral : DeclaredHexConstantInTests).Matches(line))
        {
            string hex = m.Groups[1].Value;
            if (IsSyntheticFiller(hex)) continue;
            if (IsPinnedConstant(hex)) continue;   // guarded by hash instead, like the two data files
            if (Allow(hex)) continue;
            found.Add($"{at}|{(isProductCode ? "shipped-hex" : "declared-const")}|{hex}");
        }

        if (isProductCode)
        {
            foreach (Match m in CodeBase64Literal.Matches(line))
            {
                string b64 = m.Groups[1].Value;
                if (PureHex.IsMatch(b64)) continue;   // the hex rule above already reported it

                // A XAML x:Uid, x:Name or x:Key can hold only an identifier. A property of the attribute, not
                // an exemption for a place: nothing else on the line is skipped, and the hex rule still
                // applies to all of it.
                if (XamlIdentifierAttribute.IsMatch(line[..m.Index])) continue;
                if (IsSyntheticFiller(b64)) continue;
                if (Allow(b64)) continue;
                found.Add($"{at}|shipped-base64|{b64}");
            }
        }

        foreach (Match m in SeparatedMac.Matches(line))
        {
            if (Allow(m.Value)) continue;
            found.Add($"{at}|mac|{m.Value}");
        }

        foreach (Match m in Ipv4.Matches(line))
        {
            if (IsDocumentationAddress(m.Groups[1].Value)) continue;
            if (NotAnAddressContext.IsMatch(line)) continue;
            // An allowlist hook, as the IPv6 branch has, so a benign four-dotted value can be tolerated by
            // exact value with a reason.
            if (Allow(m.Value)) continue;
            found.Add($"{at}|ipv4|{m.Value}");
        }

        foreach (Match m in PaddedIpv4.Matches(line))
        {
            if (!m.Value.Contains(' ')) continue;   // the plain form is Ipv4's
            string ip = m.Value.Replace(" ", "", StringComparison.Ordinal);
            if (IsDocumentationAddress(ip)) continue;
            if (NotAnAddressContext.IsMatch(line)) continue;
            if (Allow(ip)) continue;
            found.Add($"{at}|ipv4-padded|{ip}");
        }

        foreach (Match m in ByteArrayIpv4.Matches(line))
        {
            string ip = ByteArrayAddress(m);
            if (!IsPrivateAddress(ip) || IsDocumentationAddress(ip)) continue;
            if (Allow(ip)) continue;
            found.Add($"{at}|ipv4-bytes|{ip}");
        }

        foreach (Match m in Ipv6.Matches(line))
        {
            if (SeparatedMac.IsMatch(m.Value)) continue;   // a MAC, not an address
            if (IsAllowedIpv6(m.Value)) continue;
            if (Allow(m.Value)) continue;   // this family had no allowlist hook
            found.Add($"{at}|ipv6|{m.Value}");
        }

        return found;
    }

    /// <summary>Everything the detector reports over the committed text, so the tests and the contract share one code path.</summary>
    private static List<string> Offenders(bool applyAllowlist = true)
    {
        string root = RepoRoot();
        List<string> found = [];

        foreach (string path in CommittedText())
        {
            string ext = Path.GetExtension(path);
            bool isProse = ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                           || ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                           || NamedFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

            string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            bool isProductCode = IsProductCode(relative);

            string[] lines = File.ReadAllLines(path);

            // Only this file's markers mean anything. Anywhere else the string is just text.
            bool[] exempt = new bool[lines.Length];
            if (IsSweepOwnFile(relative))
            {
                (exempt, string? problem) = FixtureRegions(lines);
                if (problem is not null) found.Add($"{relative}|fixture-markers|{problem}");
            }

            for (int i = 0; i < lines.Length; i++)
            {
                if (exempt[i]) continue;

                found.AddRange(
                    ScanLine(lines[i], isProse, applyAllowlist, Where(root, path, i + 1), isProductCode,
                             isXcodeProject: IsXcodeProjectFile(relative), isCargoLock: IsCargoLockFile(relative)));
            }
        }

        return found;
    }

    [Fact]
    public void CommittedText_CarriesNoUnredactedValues()
    {
        List<string> offenders = Offenders();
        Assert.True(
            offenders.Count == 0,
            "Unredacted values in committed text. Replace with a placeholder from the canonical table in "
            + "docs/README.md (Redaction placeholders), or allowlist it with the reason it identifies "
            + "nobody — that sentence is the guard, not the list:\n  " + string.Join("\n  ", offenders));
    }

    /// <summary>The two data files that hold secret-shaped material by design, checked by content hash.</summary>
    [Fact]
    public void PinnedDataFiles_HaveNotChanged()
    {
        string root = RepoRoot();
        List<string> drifted = [];

        foreach ((string rel, string expected) in PinnedDataFiles)
        {
            string path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"pinned file missing: {rel}");

            // Line endings normalised before hashing: git stores these LF, so the LF hash is the repository's
            // content whatever a checkout does.
            byte[] bytes = File.ReadAllBytes(path);
            string actual = Convert.ToHexString(SHA256.HashData(Normalised(bytes))).ToLowerInvariant();
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                drifted.Add($"{rel}\n      expected {expected}\n      actual   {actual}");
            }
        }

        Assert.True(
            drifted.Count == 0,
            "A pinned data file changed. This is the only value-level check on the files the name-based guard "
            + "cannot see into. Open it, confirm against NOTICE's inventory that nothing per-console has "
            + "appeared, and only then re-pin:\n    " + string.Join("\n    ", drifted));
    }

    /// <summary>
    /// Whether the message corpus is readable here, and if not, why. <c>Reason</c> is null when it is.
    ///
    /// <para>A shallow clone is reported: <c>git log</c> in a <c>--depth 1</c> checkout returns one commit and
    /// exits <b>0</b>, and <c>actions/checkout</c> defaults to that. No <c>.git</c> and no <c>git</c> are honest
    /// absences and return quietly.</para>
    /// </summary>
    private static (bool Readable, string? Reason) MessageCorpusState()
    {
        string root = RepoRoot();

        // Either form counts: a worktree or a submodule has .git as a file pointing at the real git dir. The
        // guard stops an archive unpacked inside some other repository from sweeping that history.
        string dotGit = Path.Combine(root, ".git");
        if (!Directory.Exists(dotGit) && !File.Exists(dotGit)) return (false, null);
        string? shallow = RunGit(root, "rev-parse --is-shallow-repository");
        if (shallow is null) return (false, null);

        if (shallow.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
            || (Directory.Exists(dotGit) && File.Exists(Path.Combine(dotGit, "shallow"))))
        {
            return (false,
                "This is a SHALLOW clone, so the commit-message corpus is truncated — `git log` here answers "
                + "successfully with a fraction of the history, which is why this fails instead of passing. "
                + "In CI, set `fetch-depth: 0` on the actions/checkout step (the default is 1). Locally, "
                + "`git fetch --unshallow`.");
        }

        return (true, null);
    }

    /// <summary>Runs git and returns stdout, or null if it could not be run or exited non-zero.</summary>
    private static string? RunGit(string root, string arguments)
    {
        try
        {
            using var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = root,
                // UTF-8 explicitly: otherwise .NET decodes a redirected child's stdout with the console's ANSI
                // code page on Windows, and the truncated-fragment detector keys on the ellipsis.
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (git is null) return null;
            string output = git.StandardOutput.ReadToEnd();
            git.WaitForExit(120_000);
            return git.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;   // no git on PATH
        }
    }

    /// <summary>
    /// Every commit message in the history, through the same detector in prose mode. A commit message is
    /// published with the clone, and a value in one can only be removed by a history rewrite. Returns empty
    /// when git is unavailable: a source archive has no such corpus.
    /// </summary>
    private static List<string> CommitMessageOffenders(bool applyAllowlist = true)
    {
        string root = RepoRoot();
        if (!MessageCorpusState().Readable) return [];

        string? log = RunGit(root, "log --no-color --format=%H%x1f%B%x1e");
        if (log is null) return [];

        const char RecordSeparator = (char)0x1e;
        const char UnitSeparator = (char)0x1f;
        const char Lf = (char)0x0a;
        const char Cr = (char)0x0d;

        List<string> found = [];
        foreach (string record in log.Split(RecordSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = record.Split(UnitSeparator, 2);
            if (parts.Length != 2) continue;

            string sha = parts[0].Trim();
            sha = sha[..Math.Min(8, sha.Length)];

            // Generated by the forge, not by anybody here. See ForgeMergeCommitMessage.
            if (ForgeMergeCommitMessage.IsMatch(parts[1])) continue;

            string[] lines = parts[1].Split(Lf);
            for (int i = 0; i < lines.Length; i++)
            {
                found.AddRange(
                    ScanLine(
                        lines[i].TrimEnd(Cr), isProse: true, applyAllowlist, $"commit {sha}:{i + 1}",
                        isMessage: true));
            }
        }

        return found;
    }

    /// <summary>
    /// Every blob that has ever been committed, swept with the rules for the path it lived at. The rule:
    /// <b>a value is gone when no reachable object contains it</b>.
    ///
    /// <para>Absent history is an honest absence and returns empty, exactly as the message sweep does. A
    /// shallow clone is not, and takes the same loud failure.</para>
    /// </summary>
    private static List<string> HistoricalBlobOffenders(bool applyAllowlist = true)
    {
        string root = RepoRoot();
        if (!MessageCorpusState().Readable) return [];

        string? listing = RunGit(root, "rev-list --all --objects");
        if (listing is null) return [];

        // One path per blob: `rev-list --all --objects` names each object once even when the same content lived
        // at several paths, and that name decides exclusion, pin membership, extension eligibility and
        // product-code status. A blob shared between a swept path and an excluded one is classified by
        // whichever name git emits first. Known and latent; `log --all --raw` would fix it, much more slowly.
        Dictionary<string, string> pathOf = [];
        foreach (string line in listing.Split((char)0x0a))
        {
            string[] parts = line.TrimEnd((char)0x0d).Split(' ', 2);
            if (parts.Length == 2 && parts[1].Length > 0) pathOf.TryAdd(parts[0], parts[1]);
        }

        Dictionary<string, string> wanted = [];
        foreach ((string sha, string rel) in pathOf)
        {
            if (Excluded(rel) || IsSweepOwnFile(rel)) continue;   // see IsSweepOwnFile: history has no markers
            if (PinnedDataFiles.ContainsKey(rel) || PinnedDataFilesFormerPaths.Contains(rel)) continue;

            string e = Path.GetExtension(rel);
            if (TextExtensions.Contains(e, StringComparer.OrdinalIgnoreCase)
                || NamedFiles.Contains(Path.GetFileName(rel), StringComparer.OrdinalIgnoreCase))
            {
                wanted[sha] = rel;
            }
        }

        List<string> found = [];
        foreach ((string sha, string body) in CatFileBatch(root, wanted.Keys))
        {
            string rel = wanted[sha];
            string ext = Path.GetExtension(rel);

            bool isProse = ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
                           || ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
                           || NamedFiles.Contains(Path.GetFileName(rel), StringComparer.OrdinalIgnoreCase);
            bool isProductCode = IsProductCode(rel);

            string[] lines = body.Split((char)0x0a);
            for (int i = 0; i < lines.Length; i++)
            {
                found.AddRange(ScanLine(
                    lines[i].TrimEnd((char)0x0d), isProse, applyAllowlist,
                    $"{sha[..8]} {rel}:{i + 1}", isProductCode, isXcodeProject: IsXcodeProjectFile(rel),
                    isCargoLock: IsCargoLockFile(rel)));
            }
        }

        return found;
    }

    /// <summary>
    /// Reads many objects through a single <c>git cat-file --batch</c>. Content is decoded as Latin-1, which is
    /// a lossless byte-to-char mapping and cannot throw on a non-UTF-8 blob; the patterns are all ASCII.
    /// </summary>
    private static IEnumerable<(string Sha, string Body)> CatFileBatch(string root, IEnumerable<string> shas)
    {
        using var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            Arguments = "cat-file --batch",
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });
        if (git is null) yield break;

        // Feed stdin on another thread. Writing it all first deadlocks once git fills the stdout pipe.
        var feeder = System.Threading.Tasks.Task.Run(() =>
        {
            foreach (string sha in shas) git.StandardInput.Write(sha + (char)0x0a);
            git.StandardInput.Close();
        });

        using var raw = new MemoryStream();
        git.StandardOutput.BaseStream.CopyTo(raw);
        feeder.Wait(300_000);
        git.WaitForExit(300_000);

        byte[] all = raw.ToArray();
        int i = 0;
        while (i < all.Length)
        {
            int nl = Array.IndexOf(all, (byte)0x0a, i);
            if (nl < 0) yield break;

            string[] header = System.Text.Encoding.ASCII.GetString(all, i, nl - i).Split(' ');
            if (header.Length != 3 || !int.TryParse(header[2], out int size)) yield break;

            if (header[1] == "blob")
            {
                yield return (header[0], System.Text.Encoding.Latin1.GetString(all, nl + 1, size));
            }

            i = nl + 1 + size + 1;
        }
    }

    /// <summary>
    /// Every committed file is either swept, or a declared binary. Nothing is outside both, so a new extension
    /// fails here until someone classifies it.
    ///
    /// <para>A file declared binary is verified with a NUL-byte test, and a capture type has no legitimate
    /// classification at all: <see cref="NeverCommitted"/> fails outright instead of resolving to skip.</para>
    /// </summary>
    [Fact]
    public void EveryCommittedTextFile_IsSwept()
    {
        string root = RepoRoot();
        string? listing = RunGit(root, "ls-files");
        if (listing is null) return;   // no git: an archive has no committed-file list to check against

        List<string> unclassified = [];
        List<string> mislabelled = [];
        List<string> forbidden = [];
        foreach (string raw in listing.Split((char)0x0a))
        {
            string rel = raw.TrimEnd((char)0x0d);
            if (rel.Length == 0 || Excluded(rel)) continue;

            string ext = Path.GetExtension(rel);

            if (Extensions(rel).Any(e => NeverCommitted.Contains(e, StringComparer.OrdinalIgnoreCase)))
            {
                forbidden.Add(rel);
                continue;
            }

            if (TextExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
                || NamedFiles.Contains(Path.GetFileName(rel), StringComparer.OrdinalIgnoreCase))
            {
                // Verified in this direction too: a capture renamed to .md is declared text, and every other
                // capture layer keys on the name. Content is the one thing a rename cannot change.
                if (HasNulByte(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))))
                {
                    mislabelled.Add($"{rel}  (declared text, contains NUL)");
                }

                continue;
            }

            if (BinaryExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                // Verify the declaration: a text file on the binary list is a file nothing reads. A real
                // binary has a NUL in its first few KB.
                if (File.Exists(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)))
                    && !HasNulByte(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))))
                {
                    mislabelled.Add($"{rel}  (declared binary, no NUL)");
                }

                continue;
            }

            unclassified.Add(rel);
        }

        Assert.True(
            forbidden.Count == 0,
            "Committed files of a type that must never be committed. These hold raw session material by "
            + "definition - tokens, account identifiers, device ids, console names, addresses - and there "
            + "is no benign reason for one to be in the tree. Remove it, then purge it from history while "
            + "that is still cheap, and check why .gitignore did not stop it:\n  "
            + string.Join("\n  ", forbidden));

        Assert.True(
            mislabelled.Count == 0,
            "Files whose declared kind does not match their content. Declared binary but text means a "
            + "file nothing sweeps; declared text but binary means a renamed blob being read as prose, "
            + "which is the one route past every capture rule here since all of them key on the name. "
            + "Move the extension, or find out why the content is not what the name says:\n  "
            + string.Join("\n  ", mislabelled));

        Assert.True(
            unclassified.Count == 0,
            "Committed files that no sweep opens and that are not declared binary. Add the extension to "
            + "TextExtensions (or the name to NamedFiles) if it is text, or to BinaryExtensions if it is "
            + "not. Leaving it unclassified means it is neither swept nor knowingly skipped, which is how "
            + "fourteen product-code files stayed unread for eight rounds:\n  "
            + string.Join("\n  ", unclassified));
    }

    /// <summary>CRLF to LF, so a hash describes content rather than whichever checkout produced it.</summary>
    private static byte[] Normalised(byte[] bytes)
    {
        List<byte> outBytes = new(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0x0d && i + 1 < bytes.Length && bytes[i + 1] == 0x0a) continue;
            outBytes.Add(bytes[i]);
        }

        return [.. outBytes];
    }

    /// <summary>A file is binary if its first 8 KB contain a NUL. Cheap, and content cannot be renamed.</summary>
    private static bool HasNulByte(string path)
    {
        if (!File.Exists(path)) return false;

        byte[] head = new byte[Math.Min(8192, (int)new FileInfo(path).Length)];
        using FileStream fs = File.OpenRead(path);
        fs.ReadExactly(head);
        return Array.IndexOf(head, (byte)0) >= 0;
    }

    /// <summary>
    /// The third corpus: every revision of every file a clone carries. See
    /// <see cref="HistoricalBlobOffenders"/>.
    /// </summary>
    [Fact]
    public void HistoricalBlobs_CarryNothingUnredacted()
    {
        (bool readable, string? reason) = MessageCorpusState();
        Assert.True(reason is null, reason);
        if (!readable) return;

        List<string> offenders = HistoricalBlobOffenders();
        Assert.True(
            offenders.Count == 0,
            "Unredacted values in historical blobs. Redacting the file is not enough — the revision before "
            + "the redaction still ships with every clone. While this repository is unpublished a "
            + "`git filter-repo --replace-text` pass is cheap and total; once it is public it is neither. "
            + "Allowlist the value with its reason only if it is genuinely benign:\n  "
            + string.Join("\n  ", offenders.Take(40))
            + (offenders.Count > 40 ? $"\n  ... and {offenders.Count - 40} more" : string.Empty));
    }

    /// <summary>The other published corpus. See <see cref="CommitMessageOffenders"/>.</summary>
    [Fact]
    public void CommitMessages_CarryNoUnredactedValues()
    {
        (bool readable, string? reason) = MessageCorpusState();
        Assert.True(reason is null, reason);
        if (!readable) return;   // no git, or no .git: an honest absence, not a truncated corpus

        List<string> offenders = CommitMessageOffenders();
        Assert.True(
            offenders.Count == 0,
            "Unredacted values in commit messages. If the commit is not yet pushed, `git commit --amend` is "
            + "the whole fix and it is worth doing now - afterwards this needs a history rewrite. Describe "
            + "the class of value instead of repeating it, the way the docs do:" + (char)10 + "  "
            + string.Join((char)10 + "  ", offenders));
    }

    /// <summary>
    /// Each row is a gap that was once real, or a value that must not be reported. The value runs through
    /// <see cref="ScanLine"/> on a line of the shape its context names. The allowlist is off: this asks what the
    /// detector can <em>see</em> (with it on, the dash-MAC row would be suppressed by the synthetic-fixture
    /// entry and prove nothing).
    /// </summary>
    [Theory]
    [MemberData(nameof(DetectorContract))]
    public void Detector_HonoursItsContract(string input, LineContext context, bool shouldMatch, string why)
    {
        string line = context switch
        {
            LineContext.Prose => input,
            LineContext.DeclaredConstant or LineContext.ProductCode =>
                $"    private const string Fixture = \"{input}\";",
            LineContext.XamlIdentifier => $"                    x:Uid=\"{input}\" />",
            LineContext.XcodeProject =>
                $"\t\t{input} /* RipcordKit.framework in Frameworks */ = {{isa = PBXBuildFile; fileRef = {input}; }};",
            LineContext.CargoLock => $"checksum = \"{input}\"",
            LineContext.Comment => $"        StartSession();   // as captured: {input}",
            LineContext.Code => $"        var fixture = Decode(\"{input}\");",
            _ => throw new ArgumentOutOfRangeException(nameof(context)),
        };

        List<string> hits = ScanLine(
            line,
            // A lock file is on NamedFiles, so the file sweep reads it as prose; the contract has to as well.
            isProse: context is LineContext.Prose or LineContext.CargoLock,
            applyAllowlist: false,
            at: "contract",
            isProductCode: context == LineContext.ProductCode,
            isXcodeProject: context == LineContext.XcodeProject,
            isCargoLock: context == LineContext.CargoLock);

        Assert.True(
            hits.Count > 0 == shouldMatch,
            shouldMatch
                ? $"the sweep must catch \"{input}\" in {context} — {why}"
                : $"the sweep must tolerate \"{input}\" in {context} — {why}\n  reported: "
                  + string.Join(", ", hits));
    }

    /// <summary>The corpus named "committed text" contains only committed text, and is not empty.</summary>
    [Fact]
    public void SweptCorpus_ContainsOnlyTrackedFiles()
    {
        string root = RepoRoot();
        string? listing = RunGit(root, "ls-files");
        if (listing is null) return;   // no git: the fallback walk is deliberate, and this cannot judge it

        HashSet<string> tracked = new(
            listing.Split((char)0x0a).Select(r => r.TrimEnd((char)0x0d)).Where(r => r.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        List<string> untracked = CommittedText()
            .Select(p => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(rel => !tracked.Contains(rel))
            .ToList();

        Assert.True(
            untracked.Count == 0,
            "The sweep opened files git does not track. A finding in one of these is not a finding — the "
            + "file cannot be published — and noise here is what gets a real finding skimmed past:\n  "
            + string.Join("\n  ", untracked.Take(20)));

        // And the corpus is not empty, because an empty one passes everything.
        Assert.True(CommittedText().Any(), "the swept corpus is empty, so every assertion in this file is vacuous");
    }

    /// <summary>
    /// Which paths get the strict scope. <see cref="IsProductCode"/> decides which of two hex rules applies and
    /// whether <see cref="CodeBase64Literal"/> runs at all. The last two rows matter most: a new directory
    /// layout under <c>ports/</c> must land on the strict side by default.
    /// </summary>
    [Theory]
    [InlineData("clients/windows/src/Ripcord.Protocol.Halyard.Native/NativeAccountSeed.cs", true)]
    [InlineData("clients/windows/tools/Ripcord.ProtocolLab/Program.cs", true)]
    [InlineData("clients/windows/tests/Ripcord.Protocol.Halyard.Tests/CaptureProvenanceTests.cs", false)]
    [InlineData("ports/ripcord-3ds/source/util/rc_random.c", true)]
    [InlineData("ports/ripcord-ps3/source/media/rc_h264_bits.c", true)]
    [InlineData("ports/ripcord-ps3/tests/h264_test.c", false)]
    [InlineData("ports/libripcord/crypto/rc_aes.c", true)]
    [InlineData("ports/libripcord/util/rc_base64.c", true)]
    [InlineData("ports/libripcord/tests/fec_test.c", false)]
    [InlineData("ports/a-port-that-does-not-exist-yet/media/decoder.c", true)]
    [InlineData("ports/a-port-that-does-not-exist-yet/tests/decoder_test.c", false)]
    public void ProductCodeClassification(string relative, bool expected)
        => Assert.Equal(expected, IsProductCode(relative));

    /// <summary>
    /// A committed constant the prose-only scope cannot see, checked by the hash of its value. The two data
    /// files beside it are pinned the same way.
    /// </summary>
    [Fact]
    public void PinnedConstants_HaveNotChanged()
    {
        List<string> drifted = [];

        foreach ((string name, (string expected, Func<string> read)) in PinnedConstants)
        {
            string actual = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(read())))
                .ToLowerInvariant();
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                drifted.Add($"{name}\n      expected {expected}\n      actual   {actual}");
            }
        }

        Assert.True(
            drifted.Count == 0,
            "A pinned constant changed. It is committed under a bounded exception, so confirm against "
            + "NOTICE's inventory that the new value is still generic — identical for every console and "
            + "every account — and amend NOTICE with it before re-pinning:\n    "
            + string.Join("\n    ", drifted));
    }

    /// <summary>
    /// An allowlist entry matching nothing asserts a coverage that does not exist: either the detector's
    /// regex cannot reach the text the entry was written for, or a scope rule has put that text out of range.
    /// </summary>
    [Fact]
    public void EveryAllowlistEntry_SuppressesSomethingReal()
    {
        HashSet<string> Values(IEnumerable<string> offenders) =>
            new(offenders.Select(o => Normalise(o.Split('|')[^1])), StringComparer.OrdinalIgnoreCase);

        HashSet<string> fromFiles = Values(Offenders(applyAllowlist: false));

        // Each dictionary is asserted against the corpus it silences, and only that one. A shallow clone is not
        // a legitimate absence: MessageCorpusState reports it and the assertion below leads with that.
        (bool readable, string? corpusProblem) = MessageCorpusState();
        HashSet<string> fromMessages =
            readable ? Values(CommitMessageOffenders(false)) : new(StringComparer.OrdinalIgnoreCase);

        // The historical blobs are a third corpus Allowed silences, so an entry justified only by a value in
        // history is live. Gated on git being present, like the message corpus.
        HashSet<string> fromHistory =
            readable ? Values(HistoricalBlobOffenders(false)) : new(StringComparer.OrdinalIgnoreCase);

        // Exact, because exact is what IsAllowed does: an entry whose text only occurs inside a longer reported
        // run suppresses nothing.
        List<string> inert = Allowed
            .Where(e => !fromFiles.Contains(Normalise(e.Key)) && !fromHistory.Contains(Normalise(e.Key)))
            .Select(e => $"{e.Key}  (\"{e.Value}\")  [file corpus]")
            .Concat(readable
                ? AllowedInMessages
                    .Where(e => !fromMessages.Contains(Normalise(e.Key)))
                    .Select(e => $"{e.Key}  (\"{e.Value}\")  [message corpus]")
                : [])
            .ToList();

        Assert.True(
            inert.Count == 0,
            (corpusProblem is null
                ? string.Empty
                : "READ THIS FIRST — the entries below are probably fine and the corpus is not: "
                  + corpusProblem + "\n\n")
            + "Allowlist entries that suppress nothing. Each states a reason for tolerating a value the detector "
            + "never produces, which asserts a coverage that does not exist. Either the value is gone (delete "
            + "the entry) or the detector cannot reach it (fix the detector):\n  "
            + string.Join("\n  ", inert));
    }

    /// <summary>
    /// The forge's generated merge message is skipped whole, and nothing that merely resembles it is.
    ///
    /// <para>The SHAs here are built, not written, because this file is swept by the sweep it defines. They are
    /// built out of distinct digits so that <see cref="IsSyntheticFiller"/> does not wave them through: the
    /// last assertion depends on them being values the detectors would report.</para>
    /// </summary>
    [Fact]
    public void ForgeMergeCommit_IsSkippedWholeAndNothingElseIs()
    {
        string head = string.Concat(Enumerable.Repeat("0123456789abcdef", 3))[..40];
        string bas = string.Concat(Enumerable.Repeat("fedcba9876543210", 3))[..40];
        string generated = $"Merge {head} into {bas}";

        Assert.True(ForgeMergeCommitMessage.IsMatch(generated),
            "the forge's own merge message must be skipped, or every pull request fails");
        Assert.True(ForgeMergeCommitMessage.IsMatch(generated + "\n"),
            "a trailing newline is how git hands the message over, so it must match with one");

        // Anything beyond that one generated sentence is somebody's writing, and is read like any other.
        Assert.False(
            ForgeMergeCommitMessage.IsMatch(generated + "\n\nand the handshake key was " + head),
            "a forge merge carrying added prose must NOT be skipped - the prose is where a value would sit");
        Assert.False(ForgeMergeCommitMessage.IsMatch("Merge branch 'feat/ps3-port' into main"),
            "an ordinary merge message is not this shape and never was the problem");
        Assert.False(ForgeMergeCommitMessage.IsMatch($"See {head} for the fix"),
            "a SHA quoted in prose is not a forge merge, and stays subject to every detector");

        // Read as a line, this message does produce findings, so it is dropped before the lines are scanned.
        Assert.NotEmpty(
            ScanLine(generated, isProse: true, applyAllowlist: true, "contract", isMessage: true));
    }
}
