using System.Buffers.Binary;
using System.Net;
using Ripcord.Core.Accounts;
using Ripcord.Core.Discovery;
using Ripcord.Core.Platform;
using Ripcord.Core.Input;
using Ripcord.Core.Sessions;
using Ripcord.Cloud.Halyard;
using Ripcord.Cloud.Halyard.Rendezvous;
using Ripcord.Core.Net.WebSockets;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Halyard.Pairing;
using Ripcord.Presentation.Halyard.Sessions;
using Ripcord.Presentation.Pairing;
using Ripcord.Protocol.Halyard.Common.Crypto;
using Ripcord.Protocol.Halyard.Common.Discovery;
using Ripcord.Protocol.Halyard.Discovery;
using Ripcord.Protocol.Halyard.Native;
using Ripcord.Protocol.Halyard.Session;
using Ripcord.Protocol.Halyard.Transport;

namespace Ripcord.ProtocolLab;

internal static class LabCommands
{
    /// <summary>
    /// Warn once, before anything sensitive reaches the terminal. This harness prints registration keys, the
    /// RP-Key companion, passcodes, account ids and online ids; the key and companion are long-term
    /// per-console secrets.
    /// </summary>
    private static void WarnSecretsFollow()
    {
        if (_warnedSecrets) return;
        _warnedSecrets = true;

        // On stdout, where the secrets go, so a redirect or pipe carries the warning with them.
        ConsoleColor previous = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("!! The output below contains long-term secrets for YOUR console and account —");
        Console.WriteLine("!! registration key, RP-Key companion, passcode, account id, online ID. Do not");
        Console.WriteLine("!! paste this into an issue, a gist, or a chat log. Redact as the docs do.");
        Console.ForegroundColor = previous;
    }

    private static bool _warnedSecrets;
    // ---- registration (PIN pairing) ----

    /// <summary>
    /// register &lt;consoleIp&gt; &lt;passcode&gt; &lt;accountId&gt; [ps4|ps5] [v1|v2]
    /// Drives a live first-time pairing through <see cref="NativeConsoleRegistrar"/>, the object the app builds.
    /// A PS5 pairs as <see cref="NativeConsoleRegistrar.PairPs5AsV2ByDefault"/> says (v2) unless <c>v1</c> or
    /// <c>v2</c> is given.
    /// </summary>
    public static async Task<int> RegisterAsync(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: register <consoleIp> <passcode> <accountId> [ps4|ps5] [v1|v2]");
            return 1;
        }

        string consoleIp = args[1];
        bool ps4 = args.Any(a => a.Equals("ps4", StringComparison.OrdinalIgnoreCase));
        bool? v2 = args.Any(a => a.Equals("v2", StringComparison.OrdinalIgnoreCase)) ? true
            : args.Any(a => a.Equals("v1", StringComparison.OrdinalIgnoreCase)) ? false
            : null;
        var registrar = new NativeConsoleRegistrar(v2);
        ConsoleFamily family = ps4 ? ConsoleFamily.Ps4 : ConsoleFamily.Ps5;

        RegistrarAvailability availability = registrar.CheckAvailability(family);
        Console.WriteLine($"registration: available={availability.Available}  family={family.ShortName}  ({availability.Detail})");
        if (!availability.Available)
        {
            return 1;
        }

        bool asV2 = !ps4 && (v2 ?? NativeConsoleRegistrar.PairPs5AsV2ByDefault);
        Console.WriteLine($"pairing {family.ShortName} at {consoleIp} as {(asV2 ? "v2 (RP-Hmac sent)" : "v1")}...");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ConsoleRegistrationResult result = await registrar.RegisterAsync(
            new ConsoleRegistration(consoleIp, args[3], args[2], family), cts.Token);
        if (!result.Succeeded || !HalyardPairingRecord.TryDeserialize(result.CredentialRecord, out HalyardPairingRecord? rec))
        {
            Console.Error.WriteLine($"registration FAILED: {result.FailureReason}");
            return 1;
        }

        // Never print the record's secrets: an ASCII-hex registration key's hex is all digits, which the
        // redactor's hex rule doesn't catch.
        Console.WriteLine("registration SUCCEEDED — pairing record (secrets not printed):");
        Console.WriteLine($"  registkey        : {rec!.RegistrationKey.Length} bytes");
        Console.WriteLine($"  companion (RP-Key): {rec.Companion.Length} bytes");
        Console.WriteLine($"  keytype          : {rec.KeyType}");
        Console.WriteLine($"  family           : {rec.Platform}");
        Console.WriteLine(asV2
            ? $"  RP-SupportGcm    : {(rec.SupportsGcm ? "answered: a v2 pairing" : "NOT answered: the console paired us as v1")}"
            : "  RP-SupportGcm    : not asked for (a v1 pairing)");
        return 0;
    }

    /// <summary>
    /// accountpair &lt;consoleIp&gt; &lt;duid&gt; [ps4|ps5]
    /// Drives a live account ("web"/no-PIN) pairing: the console is asked over the cloud to confirm this PC,
    /// delivers the registration seed encrypted as <c>customData1</c> on the push channel, and the same
    /// <c>/sess/rgst</c> POST the PIN route makes then completes with that seed instead of a passcode.
    /// Runs through <see cref="HalyardAccountConsolePairing"/>, the object the app composes, so the app's own
    /// wiring is what meets the console.
    /// </summary>
    public static async Task<int> AccountPairAsync(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: accountpair <consoleIp> <duid> [ps4|ps5] [--frames]");
            Console.Error.WriteLine("       (run `cloud` to list duids)");
            return 1;
        }

        // Off by default: a frame can carry the encrypted seed and always carries account and device ids.
        bool dumpFrames = args.Any(a => a.Equals("--frames", StringComparison.OrdinalIgnoreCase));

        string consoleIp = args[1];
        string duid = args[2];
        ConsoleFamily family = args.Any(a => a.Equals("ps4", StringComparison.OrdinalIgnoreCase))
            ? ConsoleFamily.Ps4
            : ConsoleFamily.Ps5;

        var gateway = BuildGateway();
        if (await gateway.RestoreAsync(CancellationToken.None) is not { } account)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        var pairing = new HalyardAccountConsolePairing(
            gateway,
            // The engine's association and registration, as the app's.
            (platform, stun) => NativeAccountRegistration.Open(platform, stun, line => Console.WriteLine($"  · {line}")),
            options: new HalyardAccountPairingOptions { Log = line => Console.WriteLine($"  · {line}") },

            // Every raw push frame, summarised, so a failure shows how far the pairing got.
            observeChannel: channel => channel.FrameReceived += frame =>
            {
                Console.WriteLine($"  « {Summarise(frame)}");
                if (dumpFrames)
                {
                    Console.WriteLine($"    {frame}");
                }
            });

        AccountPairingAvailability availability = pairing.CheckAvailability(family);
        Console.WriteLine($"account pairing: available={availability.Available}  family={family.Key}  ({availability.Detail})");
        if (!availability.Available)
        {
            return 1;
        }

        WarnSecretsFollow();
        Console.WriteLine($"pairing {consoleIp} (duid {duid}) as account {account.AccountId}...");
        Console.WriteLine($"this client's device id: {HalyardClientDeviceId.For(new DefaultDeviceIdentity())}");
        Console.WriteLine("the console must be reachable on this network: the seed comes over the cloud, the");
        Console.WriteLine("registration POST does not.");

        ConsoleRegistrationResult result = await pairing.PairAsync(
            new AccountPairingRequest(consoleIp, account.AccountId, duid, family), CancellationToken.None);

        if (!result.Succeeded || result.CredentialRecord is null)
        {
            Console.Error.WriteLine($"account pairing FAILED: {result.FailureReason}");
            return 1;
        }

        Console.WriteLine($"account pairing SUCCEEDED — pairing record is {result.CredentialRecord.Length} bytes.");

        // Persist through the same store the app uses, so `connect` can use what was just paired.
        await HalyardPairingCredentialStore.ForCurrentUser()
            .SaveAsync(consoleIp, result.CredentialRecord, CancellationToken.None);
        Console.WriteLine($"stored against console id '{consoleIp}' in the app's own credential store.");
        Console.WriteLine("(the app stores this as the console's credential blob; it is deliberately not printed");
        Console.WriteLine(" here, being per-console secret material.)");
        return 0;
    }


    /// <summary>
    /// Hold a connected session open and report what arrives: counts frames and bytes off the session's
    /// observables and prints a line a second.
    /// </summary>
    private static async Task WatchStreamAsync(IStreamingSession session, int seconds)
    {
        long videoFrames = 0, videoBytes = 0, keyFrames = 0, audioFrames = 0, audioBytes = 0;

        using IDisposable v = session.VideoFrames.Subscribe(new Sink<EncodedVideoFrame>(f =>
        {
            Interlocked.Increment(ref videoFrames);
            Interlocked.Add(ref videoBytes, f.Payload.Length);
            if (f.IsKeyFrame)
            {
                Interlocked.Increment(ref keyFrames);
            }
        }));
        using IDisposable a = session.AudioFrames.Subscribe(new Sink<EncodedAudioFrame>(f =>
        {
            Interlocked.Increment(ref audioFrames);
            Interlocked.Add(ref audioBytes, f.Payload.Length);
        }));

        Console.WriteLine($"watching the stream for {seconds}s...");
        long lastVideo = 0, lastAudio = 0, lastKey = 0, lastBytes = 0;
        for (int elapsed = 1; elapsed <= seconds; elapsed++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            long nowVideo = Interlocked.Read(ref videoFrames);
            long nowAudio = Interlocked.Read(ref audioFrames);
            long nowKey = Interlocked.Read(ref keyFrames);
            long nowBytes = Interlocked.Read(ref videoBytes);
            Console.WriteLine(
                $"  t+{elapsed,3}s  video {nowVideo - lastVideo,4} fps  {(nowBytes - lastBytes) * 8 / 1000,6} kbps"
                + $"  key +{nowKey - lastKey} ({nowKey} total)   audio {nowAudio - lastAudio,4}");
            lastVideo = nowVideo;
            lastAudio = nowAudio;
            lastKey = nowKey;
            lastBytes = nowBytes;
        }

        Console.WriteLine(videoFrames > 0
            ? $"VIDEO CONFIRMED: {videoFrames} frames ({keyFrames} key), {videoBytes / 1024} KiB; "
              + $"audio {audioFrames} frames, {audioBytes / 1024} KiB"
            : "no video frames arrived — the handshake completed but nothing decoded");
    }

    /// <summary>Minimal <see cref="IObserver{T}"/>, so the harness needs no reactive dependency.</summary>
    private sealed class Sink<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnNext(T value) => onNext(value);

        public void OnCompleted()
        {
        }

        public void OnError(Exception error) => Console.Error.WriteLine($"  stream error: {error.Message}");
    }

    /// <summary>Seconds to hold a session open, from <c>--watch=&lt;n&gt;</c>. Zero means don't.</summary>
    private static int WatchSeconds(string[] args)
        => int.TryParse(
            args.FirstOrDefault(x => x.StartsWith("--watch=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2)[1],
            out int n) ? n : 0;

    /// <summary>
    /// Open a session over the account route: the cloud rendezvous establishes the 9303 association, and the
    /// whole control plane then rides it. The console must already be paired (`accountpair` first), because
    /// /sess/init needs its RP-Registkey from the credential store.
    /// </summary>
    public static async Task<int> AccountConnectAsync(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine(
                "usage: accountconnect <consoleIp> <duid> [ps4|ps5] [--frames] [--passcode=<digits>] [--watch=<seconds>] [--rest]");
            Console.Error.WriteLine("       (pair first with `accountpair`; run `cloud` to list duids)");
            return 1;
        }

        bool dumpFrames = args.Any(a => a.Equals("--frames", StringComparison.OrdinalIgnoreCase));
        string consoleIp = args[1];
        string duid = args[2];
        HalyardConsolePlatform platform = args.Any(a => a.Equals("ps4", StringComparison.OrdinalIgnoreCase))
            ? HalyardConsolePlatform.Ps4
            : HalyardConsolePlatform.Ps5;

        string? passcode = args.FirstOrDefault(a =>
                a.StartsWith("--passcode=", StringComparison.OrdinalIgnoreCase))?.Split((char)61, 2)[1]
            ?? Environment.GetEnvironmentVariable("RIPCORD_CONSOLE_PASSCODE");

        var gateway = BuildGateway();
        if (await gateway.RestoreAsync(CancellationToken.None) is null)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        bool paired = await HalyardPairingCredentialStore.ForCurrentUser()
            .LoadAsync(consoleIp, CancellationToken.None) is not null;

        Console.WriteLine(paired
            ? $"using the stored pairing for {consoleIp}"
            : $"no stored pairing for {consoleIp} - /sess/init will be refused; run `accountpair` first");

        Func<bool, CancellationToken, Task<string?>>? login = null;
        if (!string.IsNullOrWhiteSpace(passcode))
        {
            login = (retry, _) =>
            {
                Console.WriteLine(retry
                    ? "the console rejected that passcode"
                    : "submitting the console login passcode");
                return Task.FromResult(retry ? null : passcode);
            };
        }

        var connector = new HalyardAccountConsoleSession(
            gateway,
            // The engine's account session, as the app's.
            (id, address, drive, stun, pin, family) => NativeStreamingSession.ForAccount(
                id, address, HalyardPairingCredentialStore.ForCurrentUser(), drive, stun, pin, Console.WriteLine, family),
            options: new HalyardAccountPairingOptions { Log = line => Console.WriteLine($"  . {line}") },
            observeChannel: channel => channel.FrameReceived += frame =>
            {
                Console.WriteLine($"  << {Summarise(frame)}");
                if (dumpFrames)
                {
                    Console.WriteLine($"    {frame}");
                }
            });

        WarnSecretsFollow();
        Console.WriteLine($"connecting to {consoleIp} (duid {duid}) over the account route...");

        HalyardAccountSessionResult result = await connector.ConnectAsync(
            consoleIp, duid, platform, login, CancellationToken.None);

        if (!result.Succeeded || result.Session is null)
        {
            Console.Error.WriteLine($"account connect FAILED: {result.FailureReason}");
            return 1;
        }

        // The association owns the socket, so it is disposed after the session.
        try
        {
            await using IStreamingSession session = result.Session;
            // --rest puts the console into standby as the session ends. A console woken from standby comes
            // back with its user locked, which reaches the sign-in path.
            var config = new SessionConfig(
                1280, 720, 60, 10_000, VideoCodec.H264, LatencyMode.Balanced,
                RestConsoleOnDisconnect: args.Any(a => a.Equals("--rest", StringComparison.OrdinalIgnoreCase)));
            SessionHandshakeResult handshake = await session.ConnectAsync(config, CancellationToken.None);

            Console.WriteLine(handshake.Succeeded
                ? "handshake accepted over 9303 (stream loop running)"
                : $"handshake result: {handshake.FailureReason}");

            if (handshake.Succeeded && WatchSeconds(args) is int watch and > 0)
            {
                await WatchStreamAsync(session, watch);
            }

            return handshake.Succeeded ? 0 : 1;
        }
        finally
        {
            if (result.Association is not null)
            {
                await result.Association.DisposeAsync();
            }
        }
    }

    // ---- LAN discovery ----

    /// <summary>
    /// Probes every console family: the two listen on different ports with different protocol versions
    /// (PS5 9302/00030010, PS4 987/00020020), so one service runs per <see cref="HalyardDiscoveryProfile.All"/>
    /// entry.
    /// </summary>
    public static async Task<int> DiscoverAsync()
    {
        string ports = string.Join(" + ", HalyardDiscoveryProfile.All.Select(p => $"{p.HostType} {p.DiscoveryPort}"));
        Console.WriteLine($"Broadcasting SRCH probes ({ports})...");

        var found = new List<(HalyardDiscoveryProfile Profile, DiscoveredConsole Console)>();
        var subscriptions = new List<IDisposable>();
        var completions = new List<Task>();

        foreach (HalyardDiscoveryProfile profile in HalyardDiscoveryProfile.All)
        {
            // The engine builds each probe and reads each reply; the sockets are .NET's.
            var discovery = new HalyardLanDiscoveryService(profile: profile, codec: NativeDiscoveryCodec.Instance);
            var done = new TaskCompletionSource();
            HalyardDiscoveryProfile captured = profile;
            subscriptions.Add(discovery.Discover(CancellationToken.None).Subscribe(
                new Observer<DiscoveredConsole>(
                    c => { lock (found) found.Add((captured, c)); },
                    done.SetResult)));
            completions.Add(done.Task);
        }

        try
        {
            await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (TimeoutException)
        {
            Console.WriteLine("(one or more probes did not complete in time; reporting what answered)");
        }
        finally
        {
            foreach (IDisposable s in subscriptions)
                s.Dispose();
        }

        if (found.Count == 0)
        {
            Console.WriteLine("No consoles responded on any family.");
            return 0;
        }

        foreach ((HalyardDiscoveryProfile profile, DiscoveredConsole console) in found)
        {
            LabOutput.Redactor.LearnName(console.DisplayName);
            LabOutput.Redactor.LearnConsoleAddress(console.IpAddress.ToString());
            Console.WriteLine($"  [{profile.HostType}] {console.DisplayName}  {console.IpAddress}  awake={console.IsAwake}  id={console.Id}");
        }

        return 0;
    }

    // ---- demux verification ----

    public static Task<int> ReplayAsync(string[] args)
    {
        if (args.Length >= 2 && args[1].Equals("synth", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ReplaySynthetic());
        }

        if (args.Length >= 2 && File.Exists(args[1]))
        {
            return Task.FromResult(ReplayFile(args[1]));
        }

        Console.Error.WriteLine("usage: replay synth | replay <file>");
        return Task.FromResult(1);
    }

    private static int ReplaySynthetic()
    {
        uint seq = 0;
        byte[][] packets =
        [
            // Frame 0: a keyframe (its first slice is an H.264 IDR) across 3 units.
            SynthVideo(seq++, frameIndex: 0, unitIndex: 0, unitsTotal: 3, slice: Slice(0x65, 0x11, 1198)),
            SynthVideo(seq++, frameIndex: 0, unitIndex: 1, unitsTotal: 3, slice: Bytes(0x22, 1198)),
            SynthVideo(seq++, frameIndex: 0, unitIndex: 2, unitsTotal: 3, slice: Bytes(0x33, 298)),
            // Audio interleaved.
            SynthAudio(seq++, Bytes(0x44, 280)),
            // Frame 1: an inter frame (flushes frame 0).
            SynthVideo(seq++, frameIndex: 1, unitIndex: 0, unitsTotal: 1, slice: Slice(0x41, 0x55, 398)),
            // Frame 2 (flushes frame 1).
            SynthVideo(seq++, frameIndex: 2, unitIndex: 0, unitsTotal: 1, slice: Slice(0x41, 0x66, 398)),
        ];

        ReplayCounts counts = Demux(packets, printFrames: true);
        Console.WriteLine($"reassembled {counts.Video} video frame(s), {counts.Audio} audio frame(s)");
        return counts.Video == 2 && counts.Audio == 1 ? 0 : 2;
    }

    private static int ReplayFile(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        var packets = new List<byte[]>();
        int offset = 0;
        while (offset + 2 <= data.Length)
        {
            int len = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            offset += 2;
            if (len <= 0 || offset + len > data.Length)
            {
                break;
            }

            packets.Add(data.AsSpan(offset, len).ToArray());
            offset += len;
        }

        ReplayCounts counts = Demux(packets, printFrames: false);
        Console.WriteLine($"replayed {packets.Count} packet(s): {counts.Video} video frame(s), {counts.Audio} audio frame(s), {counts.Control} control packet(s)");
        return 0;
    }

    /// <summary>The packets through the engine's passthrough demuxer.</summary>
    private static ReplayCounts Demux(IReadOnlyList<byte[]> packets, bool printFrames)
        => LabNativeReplay.Demux(packets, printFrames);

    // ---- cloud ----

    public static int PrintAuthUrl()
    {
        HalyardAuthClient auth = BuildAuth(out _);
        // Raw: this URL is for opening, and it carries the device id the redactor would otherwise take out.
        LabOutput.Raw.WriteLine(auth.BuildAuthorizeUrl(HalyardClientDeviceId.For(new DefaultDeviceIdentity())));
        return 0;
    }

    /// <summary>
    /// The full first-run sign-in, without a browser: print the URL, take the redirect back on stdin.
    /// </summary>
    public static async Task<int> SignInAsync()
    {
        var gateway = BuildGateway();
        if (!gateway.CanSignIn)
        {
            Console.Error.WriteLine("no OAuth client credential: this build bundles none, so set RIPCORD_CLIENT_ID and RIPCORD_CLIENT_SECRET.");
            return 1;
        }

        Console.WriteLine("Open this in a browser and sign in:");
        Console.WriteLine();
        Console.Out.Flush();
        LabOutput.Raw.WriteLine(gateway.BeginSignIn());   // raw: a URL to open, not a record
        Console.WriteLine();
        Console.WriteLine("When the browser lands on a blank remoteplay/redirect page, paste the full URL here:");
        Console.Write("> ");

        string? line = Console.ReadLine();
        if (!Uri.TryCreate((line ?? string.Empty).Trim(), UriKind.Absolute, out Uri? redirected))
        {
            Console.Error.WriteLine("that is not a URL.");
            return 1;
        }

        HalyardAccount account = await gateway.CompleteSignInAsync(redirected, CancellationToken.None);
        WarnSecretsFollow();
        Console.WriteLine($"signed in as {account.OnlineId} (region {account.Region}); refresh token stored.");
        Console.WriteLine($"account id: {account.AccountId}   <- this is what pairing needs");
        return 0;
    }

    /// <summary>
    /// Asks the profile service for the stored account's avatar and prints shapes only: key names and types,
    /// the avatar URL's host, and the image's status, type and size. No value from the account is printed.
    /// </summary>
    public static async Task<int> ProfileAsync()
    {
        var gateway = BuildGateway();
        HalyardAccount? account = await gateway.RestoreAsync(CancellationToken.None);
        if (account is null)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        string json;
        try
        {
            json = await gateway.Cloud.GetUserProfileJsonAsync(account.OnlineId, CancellationToken.None);
        }
        catch (HalyardCloudException ex)
        {
            Console.Error.WriteLine($"profile FAILED: {ex.Message.Replace(account.OnlineId, "<online-id>")}");
            return 1;
        }

        Console.WriteLine($"profile answered, {json.Length} chars");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        string? avatar = null;
        void Walk(System.Text.Json.JsonElement e, string path)
        {
            switch (e.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject()) Walk(p.Value, $"{path}.{p.Name}");
                    break;
                case System.Text.Json.JsonValueKind.Array:
                    Console.WriteLine($"  {path}: array[{e.GetArrayLength()}]");
                    if (e.GetArrayLength() > 0) Walk(e[0], path + "[0]");
                    break;
                default:
                    Console.WriteLine($"  {path}: {e.ValueKind}");
                    if (e.ValueKind == System.Text.Json.JsonValueKind.String
                        && path.Contains("avatar", StringComparison.OrdinalIgnoreCase)
                        && Uri.TryCreate(e.GetString(), UriKind.Absolute, out Uri? u))
                    {
                        avatar ??= u.ToString();
                        Console.WriteLine($"    -> {u.Scheme}://{u.Host}/<{u.AbsolutePath.Length} chars>");
                    }

                    break;
            }
        }

        Walk(doc.RootElement, "$");
        if (avatar is null)
        {
            Console.WriteLine("no avatar URL in the answer");
            return 0;
        }

        // No Authorization header: the image host is not the account service.
        using var http = new HttpClient();
        using HttpResponseMessage image = await http.GetAsync(avatar);
        byte[] bytes = await image.Content.ReadAsByteArrayAsync();
        Console.WriteLine($"image: {(int)image.StatusCode} {image.Content.Headers.ContentType} {bytes.Length} bytes");
        return 0;
    }

    public static async Task<int> CloudAsync()
    {
        var gateway = BuildGateway();

        // Two ways in: a token stored by `signin`, or one supplied in RIPCORD_REFRESH_TOKEN.
        HalyardAccount? account = await gateway.RestoreAsync(CancellationToken.None);
        if (account is null)
        {
            string? refreshToken = Environment.GetEnvironmentVariable("RIPCORD_REFRESH_TOKEN");
            if (string.IsNullOrEmpty(refreshToken))
            {
                Console.Error.WriteLine(
                    "not signed in. Run `signin` first, or set RIPCORD_REFRESH_TOKEN (plus the client env vars).");
                return 1;
            }

            HalyardAuthClient auth = BuildAuth(out HttpClient http);
            var tokens = new HalyardTokenProvider(auth);
            await tokens.SeedFromRefreshTokenAsync(refreshToken, CancellationToken.None);
            return await ListConsolesAsync(new HalyardCloudClient(http, tokens));
        }

        WarnSecretsFollow();
        Console.WriteLine($"signed in as {account.OnlineId} (region {account.Region})");
        Console.WriteLine($"account id: {account.AccountId}");
        return await ListConsolesAsync(gateway.Cloud);
    }

    private static async Task<int> ListConsolesAsync(HalyardCloudClient cloud)
    {
        IReadOnlyList<HalyardConsoleClient> consoles = await cloud.ListConsolesAsync(CancellationToken.None);
        foreach (HalyardConsoleClient console in consoles)
        {
            LabOutput.Redactor.LearnName(console.Device.Name);
            Console.WriteLine(
                $"  {console.Device.Name}  remotePlay={console.RemotePlayEnabled}  canWake={console.CanWake}  duid={console.Duid}");
        }

        return 0;
    }

    /// <summary>Wake a console through the account service, by the duid the `cloud` command prints.</summary>
    public static async Task<int> CloudWakeAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: cloudwake <duid>   (run `cloud` to list them)");
            return 1;
        }

        var gateway = BuildGateway();
        if (await gateway.RestoreAsync(CancellationToken.None) is null)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        await new HalyardSessionCoordinator(gateway.Cloud).WakeAsync(args[1], CancellationToken.None);

        // Not "woken": acceptance says nothing about whether the console came up.
        Console.WriteLine("wake command accepted by PSN (whether the console came up is unverified).");
        return 0;
    }

    // ---- direct handshake ----

    public static async Task<int> ConnectAsync(string[] args)
    {
        if (args.Length < 2 || !IPAddress.TryParse(args[1], out IPAddress? ip))
        {
            Console.Error.WriteLine("usage: connect <ip> [--passcode=<digits>] [--watch=<seconds>]");
            Console.Error.WriteLine("       (the passcode is the console's login passcode, for a locked user;");
            Console.Error.WriteLine("        RIPCORD_CONSOLE_PASSCODE works too)");
            return 1;
        }

        bool paired = await HalyardPairingCredentialStore.ForCurrentUser()
            .LoadAsync(ip.ToString(), CancellationToken.None) is not null;

        Console.WriteLine(paired
            ? $"using the stored pairing for {ip}"
            : $"no stored pairing for {ip} - /sess/init will be refused; pair first with `accountpair` or `register`");

        // The console login passcode, for a locked user: from --passcode= or RIPCORD_CONSOLE_PASSCODE, never
        // prompted, so a scripted run cannot hang.
        string? passcode = args.FirstOrDefault(a =>
                a.StartsWith("--passcode=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2)[1]
            ?? Environment.GetEnvironmentVariable("RIPCORD_CONSOLE_PASSCODE");

        Func<bool, CancellationToken, Task<string?>>? login = null;
        if (!string.IsNullOrWhiteSpace(passcode))
        {
            login = (retry, _) =>
            {
                // retry is true when a previous attempt was rejected: do not offer the same passcode again.
                Console.WriteLine(retry
                    ? "the console rejected that passcode"
                    : "submitting the console login passcode");
                return Task.FromResult(retry ? null : passcode);
            };
        }

        // The app's session on the Rust engine, over the same pairing store.
        await using IStreamingSession session = new NativeStreamingSession(
            ip.ToString(), ip, HalyardPairingCredentialStore.ForCurrentUser(), login, Console.WriteLine);

        Console.WriteLine($"connecting to {ip}...");
        var config = new SessionConfig(1280, 720, 60, 10_000, VideoCodec.H264, LatencyMode.Balanced);
        SessionHandshakeResult result = await session.ConnectAsync(config, CancellationToken.None);

        Console.WriteLine(result.Succeeded
            ? "handshake accepted (stream loop running)"
            : $"handshake result: {result.FailureReason}");

        if (result.Succeeded && WatchSeconds(args) is int watch and > 0)
        {
            await WatchStreamAsync(session, watch);
        }

        return result.Succeeded ? 0 : 1;
    }

    // ---- helpers ----

    /// <summary>
    /// Drive the cloud rendezvous up to the OFFER and stop: create the session, trigger the console, send
    /// the OFFER with our candidates, and leave the session. It opens no push channel, so the console's answer
    /// is never read and no WAN session is established. <see cref="WanConnectAsync"/> runs the whole rendezvous.
    /// </summary>
    public static async Task<int> SignalingAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: signaling <duid> [localIp] [port]   (run `cloud` to list duids)");
            return 1;
        }

        var gateway = BuildGateway();
        if (await gateway.RestoreAsync(CancellationToken.None) is not { } account)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        string localIp = args.Length >= 3 ? args[2] : LocalAddress();
        int port = args.Length >= 4 ? int.Parse(args[3]) : 9296;

        // LOCAL only. The vendor also advertises a STATIC (reflexive) candidate, which takes a STUN query this
        // command does not make, so a console off this network has no route back.
        var candidates = new List<HalyardCandidate> { new("LOCAL", localIp, port) };

        var coordinator = new HalyardSessionCoordinator(gateway.Cloud);
        var console = new HalyardConsoleClient(new HalyardDevice(string.Empty, null, null), args[1], "PS5");

        WarnSecretsFollow();
        Console.WriteLine($"account {account.AccountId}, console {args[1]}");
        Console.WriteLine($"offering LOCAL candidate {localIp}:{port}");

        HalyardConnectHandle handle = await coordinator.BeginAsync(console, candidates, CancellationToken.None);

        Console.WriteLine($"session {handle.SessionId} created; command sent; OFFER accepted.");
        Console.WriteLine();
        Console.WriteLine("This is as far as the implemented path goes. The console's ANSWER (its own");
        Console.WriteLine("candidates) is delivered over the push WebSocket, which is unimplemented and");
        Console.WriteLine("uncaptured -- see docs/protocol/ps5-cloud-session-api.md. Leaving the session.");

        await coordinator.EndAsync(handle, CancellationToken.None);
        return 0;
    }

    /// <summary>
    /// The full WAN rendezvous, end to end: create session → wake console → gather STUN → OFFER (with retry) →
    /// receive the console's OFFER over the push channel → print its candidates. Unlike
    /// <see cref="SignalingAsync"/> it opens the real push WebSocket and waits for the console to answer. Two
    /// things are <c>[X]</c>: whether the push upgrade accepts a bearer token, and whether the console answers
    /// an OFFER whose <c>skey</c> is zeroed.
    /// </summary>
    public static async Task<int> WanConnectAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: wanconnect <duid> [timeoutSeconds]   (run `cloud` to list duids)");
            return 1;
        }

        int timeoutSeconds = args.Length >= 3 && int.TryParse(args[2], out int t) ? t : 30;

        var gateway = BuildGateway();
        if (await gateway.RestoreAsync(CancellationToken.None) is not { } account)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        string token = await gateway.AccessTokenAsync(CancellationToken.None);
        HalyardPushServerInfo pushServer = await gateway.Cloud.GetPushServerAsync(CancellationToken.None);
        WarnSecretsFollow();
        Console.WriteLine($"account {account.AccountId}, console {args[1]}");
        Console.WriteLine($"push host {pushServer.Fqdn}, keepalive {pushServer.ClientKeepAlive.TotalSeconds:0}s");
        Console.WriteLine($"rendezvous timeout: {timeoutSeconds}s");

        // The socket the media would stream from. STUN gathers its reflexive mapping on this exact socket.
        using var media = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Any, 0));
        await using var pushChannel = new HalyardPushChannel(new ClientWebSocketChannel());
        pushChannel.SignalingReceived += m =>
            Console.WriteLine($"  push: {m.Action} reqId={m.ReqId} from={m.FromPlatform} candidates={m.Candidates.Count}");

        var rendezvous = new HalyardWanRendezvous(
            new HalyardCloudSignalingClient(gateway.Cloud), new StunReflexiveGatherer(),
            new HalyardWanRendezvousOptions
            {
                RendezvousTimeout = TimeSpan.FromSeconds(timeoutSeconds),
                Log = line => Console.WriteLine($"  · {line}"),
            });

        Console.WriteLine("starting rendezvous (this opens the push channel and waits for the console to answer)...");
        try
        {
            await using HalyardWanConnection conn = await rendezvous.ConnectAsync(
                new HalyardWanRequest(args[1], account.AccountId), media, pushChannel, pushServer, token,
                CancellationToken.None);

            Console.WriteLine($"CONNECTED. session {conn.SessionId}. console candidates:");
            foreach (HalyardSignalingCandidate c in conn.ConsoleCandidates)
            {
                Console.WriteLine($"    {c.Type}  {c.Address}:{c.Port}");
            }

            Console.WriteLine();
            Console.WriteLine("These are the console's reachable endpoints — the direct transport would connect");
            Console.WriteLine("to one of them next. Leaving the session.");
            return 0;
        }
        catch (HalyardCloudException ex)
        {
            Console.Error.WriteLine($"rendezvous failed: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// sessions &lt;sessionId&gt; [&lt;sessionId&gt;...] | sessions leave &lt;sessionId&gt; [...]
    /// Read back sessions by id and show who is in them; with <c>leave</c>, leave them instead. A bare
    /// <c>GET /remotePlaySessions</c> is a 400: the readback requires <c>X-PSN-SESSION-MANAGER-SESSION-IDS</c>,
    /// so there is no enumeration and a session whose id is lost can only expire.
    /// </summary>
    public static async Task<int> SessionsAsync(string[] args)
    {
        bool leave = args.Length > 1 && args[1].Equals("leave", StringComparison.OrdinalIgnoreCase);
        string[] ids = [.. args.Skip(leave ? 2 : 1)];

        if (ids.Length == 0)
        {
            Console.Error.WriteLine("usage: sessions <sessionId> [...]   |   sessions leave <sessionId> [...]");
            Console.Error.WriteLine();
            Console.Error.WriteLine("PSN has no session-list endpoint: a readback needs the ids up front");
            Console.Error.WriteLine("(X-PSN-SESSION-MANAGER-SESSION-IDS), so there is nothing to enumerate.");
            return 1;
        }

        var gateway = BuildGateway();
        if (await gateway.RestoreAsync(CancellationToken.None) is null)
        {
            Console.Error.WriteLine("not signed in. Run `signin` first.");
            return 1;
        }

        int failures = 0;
        foreach (string id in ids)
        {
            try
            {
                if (leave)
                {
                    await gateway.Cloud.LeaveSessionAsync(id, CancellationToken.None);
                    Console.WriteLine($"left {id}");
                    continue;
                }

                IReadOnlyList<HalyardCloudSession> found =
                    await gateway.Cloud.GetSessionAsync(id, CancellationToken.None);

                if (found.Count == 0)
                {
                    Console.WriteLine($"{id}  (gone)");
                    continue;
                }

                foreach (HalyardCloudSession session in found)
                {
                    string members = session.Members is { Length: > 0 } m
                        ? string.Join(", ", m.Select(x => x.Platform))
                        : "(none)";
                    Console.WriteLine($"{session.SessionId}  members: {members}");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{id}: {ex.Message}");
                failures++;
            }
        }

        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// One push frame, reduced to its <c>dataType</c> and, for a membership change, the platform that joined or
    /// left (<c>PROSPERO</c> is the console; <c>REMOTE_PLAY</c> is us). Never prints the frame itself, which
    /// carries account ids, device ids and the encrypted seed.
    /// </summary>
    private static string Summarise(string frame)
    {
        string dataType = Match(frame, "\"dataType\":\"", "\"") ?? "?";
        string shortType = dataType.Contains(':') ? dataType[(dataType.LastIndexOf("sys:", StringComparison.Ordinal) + 4)..] : dataType;

        var platforms = new List<string>();
        foreach (string candidate in new[] { "PROSPERO", "REMOTE_PLAY" })
        {
            if (frame.Contains($"\"platform\":\"{candidate}\"", StringComparison.Ordinal))
            {
                platforms.Add(candidate);
            }
        }

        string who = platforms.Count > 0 ? $"  [{string.Join(",", platforms)}]" : string.Empty;
        string action = Match(frame, "\\\"action\\\":\\\"", "\\") is { } a ? $"  action={a}" : string.Empty;

        // The console's own reason, when it sends one: a TERMINATE with an error code is the console declining.
        string error = Match(frame, "\\\"error\\\":", ",") is { } e ? $"  error={e}" : string.Empty;
        string reqId = Match(frame, "\\\"reqId\\\":", ",") is { } r ? $"  reqId={r}" : string.Empty;

        return $"{shortType}{who}{action}{reqId}{error}  ({frame.Length} bytes)";
    }

    private static string? Match(string text, string prefix, string terminator)
    {
        int start = text.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += prefix.Length;
        int end = text.IndexOf(terminator, start, StringComparison.Ordinal);
        return end < 0 ? null : text[start..end];
    }

    /// <summary>This machine's LAN address, as a default for the candidate we advertise.</summary>
    private static string LocalAddress()
    {
        // Connecting a UDP socket sends nothing, but makes the OS pick the interface it would route from.
        using var probe = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Dgram,
            System.Net.Sockets.ProtocolType.Udp);
        probe.Connect("192.0.2.1", 65530);   // RFC 5737 TEST-NET-1: any off-link address; nothing is sent
        return ((IPEndPoint)probe.LocalEndPoint!).Address.ToString();
    }

    private static HalyardAuthClient BuildAuth(out HttpClient http)
    {
        http = new HttpClient();
        return new HalyardAuthClient(http, HalyardClientConfigFile.Load());
    }

    /// <summary>
    /// The account gateway over the real on-disk token store: a `signin` here leaves the app signed in too,
    /// since they share <c>account.json</c>. <c>RIPCORD_DEVICE_ID</c> (32 hex chars, the 16-byte device-id
    /// tail) overrides the MachineGuid-derived device identity, as a diagnostic. It only takes effect on a
    /// fresh <c>signin</c>, since the duid is bound into the token at the code exchange.
    /// </summary>
    private static HalyardAccountGateway BuildGateway()
    {
        IDeviceIdentity identity = new DefaultDeviceIdentity();
        string? overrideHex = Environment.GetEnvironmentVariable("RIPCORD_DEVICE_ID");
        if (!string.IsNullOrWhiteSpace(overrideHex)
            && overrideHex.Length == 32
            && DefaultDeviceIdentity.TryParseMachineGuid(overrideHex, out byte[] bytes))
        {
            identity = new StaticDeviceIdentity(bytes);
            Console.Error.WriteLine($"[device id overridden via RIPCORD_DEVICE_ID: …{overrideHex[^8..]}]");
        }

        return new HalyardAccountGateway(
            new HttpClient(), HalyardClientConfigFile.Load(), new AccountTokenStore(), identity);
    }

    // Synthesize v1 A/V packets (spec §6.1). Video payload starts at offset 21 (base 18 + 3-byte video
    // prefix), audio at 18. unitsTotal/unitsFec pack into the off5..8 dword; keystreamOffset rides at off14.
    /// <summary>
    /// A video packet with no parity units. After the header's 3-byte prefix, each source unit opens with its
    /// 2-byte size extension (zero: no padding), then the slice.
    /// </summary>
    private const int StreamHeaderLength = 18;
    private const int KeystreamOffsetAt = 14;
    private const byte TypeVideo = 0x02;
    private const byte TypeAudio = 0x03;

    private static byte[] SynthVideo(uint seq, ushort frameIndex, byte unitIndex, int unitsTotal, byte[] slice)
    {
        const int payloadOffset = StreamHeaderLength + 3;
        byte[] payload = [0x00, 0x00, .. slice];
        byte[] packet = new byte[payloadOffset + payload.Length];
        packet[0] = TypeVideo;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), (ushort)seq);   // packet_index
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(3), frameIndex);    // frame_index
        uint packed = ((uint)unitIndex << 21) | ((uint)(unitsTotal - 1) << 10); // parity_units = 0
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(5), packed);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(KeystreamOffsetAt), seq * 0x400u);
        payload.CopyTo(packet.AsSpan(payloadOffset));
        return packet;
    }

    /// <summary>
    /// A one-unit Opus packet (codec 5): the header, its 2-byte prefix (an unknown byte and the haptics
    /// indicator, both zero), then the frame.
    /// </summary>
    private static byte[] SynthAudio(uint seq, byte[] payload)
    {
        const int payloadOffset = StreamHeaderLength + 2;
        const byte opus = 5;
        byte[] packet = new byte[payloadOffset + payload.Length];
        packet[0] = TypeAudio;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(1), (ushort)seq);
        packet[9] = opus;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(KeystreamOffsetAt), seq * 0x100u);
        payload.CopyTo(packet.AsSpan(payloadOffset));
        return packet;
    }

    /// <summary>An Annex-B slice: a start code, the NAL header byte, then filler to <paramref name="length"/>.</summary>
    private static byte[] Slice(byte nalHeader, byte fill, int length)
    {
        byte[] slice = Bytes(fill, length);
        ((ReadOnlySpan<byte>)[0x00, 0x00, 0x00, 0x01, nalHeader]).CopyTo(slice);
        return slice;
    }

    private static byte[] Bytes(byte value, int count)
    {
        byte[] b = new byte[count];
        Array.Fill(b, value);
        return b;
    }
}
