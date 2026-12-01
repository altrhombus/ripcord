// `console`: one session through the Rust engine against a real console on the LAN, for the hardware runs
// the engine's opt-in paths need (the v2 control plane first). Nothing here is a client: it connects, runs
// for a while, disconnects without resting the console, and reports what the engine saw.
//
//   dotnet run -c Release --project engine/hosts/dotnet/Ripcord.Engine.Harness -- console
//       --console <a.b.c.d> --regist-key <hex> --companion <hex> [--device-id <hex>] [--pin <digits>]
//       [--v2] [--supports-gcm] [--rolled-token <hex>] [--token-out <file>] [--seconds <n>]
//
// The pairing's values are secrets and the console's address identifies a home network, so none of them
// is echoed. The engine's log lines are printed as they come; they carry no key material. A v2 session's
// next token is written only to --token-out, never to the terminal.

using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Ripcord.Engine.Native;

static unsafe class ConsoleRun
{
    const uint RouteLocal = 1;
    const uint CmdDisconnect = 1;

    sealed class State
    {
        public int Video, Keyframes, Stats;
        public string? Pin;
        public bool Stop;
        public RipcordClientStats Last;
    }

    static State Of(void* user) => (State)GCHandle.FromIntPtr((nint)user).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnLog(void* user, uint level, byte* line) =>
        Console.WriteLine($"  [{level}] {Marshal.PtrToStringUTF8((nint)line)}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnStage(void* user, RipcordClientStage stage) => Console.WriteLine($"stage: {stage}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnInfo(void* user, RipcordStreamInfo* info) =>
        Console.WriteLine($"stream info: {info->width}x{info->height}, hevc {info->is_hevc}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnVideo(void* user, byte* data, nuint length, bool keyframe)
    {
        var s = Of(user);
        s.Video++;
        if (keyframe) s.Keyframes++;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnStats(void* user, RipcordClientStats* stats)
    {
        var s = Of(user);
        s.Stats++;
        s.Last = *stats;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnPasscode(void* user, uint retry, byte* output, nuint size)
    {
        var pin = Of(user).Pin;
        if (pin is null || retry > 0) return 0; // give up rather than guess
        var bytes = Encoding.ASCII.GetBytes(pin + "\0");
        if ((nuint)bytes.Length > size) return 0;
        bytes.CopyTo(new Span<byte>(output, bytes.Length));
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static uint OnCommands(void* user) => Of(user).Stop ? CmdDisconnect : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static bool Fill(void* user, byte* output, nuint length)
    {
        System.Security.Cryptography.RandomNumberGenerator.Fill(new Span<byte>(output, (int)length));
        return true;
    }

    static byte[] Hex(string? value, string name, int? length = null)
    {
        var bytes = Convert.FromHexString(value ?? throw new ArgumentException($"{name} is required"));
        if (length is int n && bytes.Length != n) throw new ArgumentException($"{name} must be {n} bytes");
        return bytes;
    }

    public static int Run(string[] args)
    {
        var opt = new Dictionary<string, string?>();
        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i];
            var flag = name is "--v2" or "--supports-gcm";
            opt[name] = flag ? "1" : (i + 1 < args.Length ? args[++i] : null);
        }

        byte[] address, key, companion, device, rolled;
        try
        {
            address = IPAddress.Parse(opt.GetValueOrDefault("--console") ?? throw new ArgumentException("--console is required"))
                .GetAddressBytes();
            key = Hex(opt.GetValueOrDefault("--regist-key"), "--regist-key");
            companion = Hex(opt.GetValueOrDefault("--companion"), "--companion", 16);
            device = opt.TryGetValue("--device-id", out var d) ? Hex(d, "--device-id") : new byte[16];
            rolled = opt.TryGetValue("--rolled-token", out var r) ? Hex(r, "--rolled-token", 16) : [];
            if (address.Length != 4) throw new ArgumentException("--console must be IPv4");
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"console: {e.Message}");
            return 2;
        }
        var seconds = int.Parse(opt.GetValueOrDefault("--seconds") ?? "30", System.Globalization.CultureInfo.InvariantCulture);
        var tokenOut = opt.GetValueOrDefault("--token-out");

        var state = new State { Pin = opt.GetValueOrDefault("--pin") };
        var handle = GCHandle.Alloc(state);
        RipcordClient* client = null;
        try
        {
            var config = new RipcordClientConfig
            {
                route = RouteLocal,
                is_ps5 = true,
                registration_key_length = (nuint)key.Length,
                device_id_length = (nuint)device.Length,
                control_v2 = opt.ContainsKey("--v2"),
                console_supports_gcm = opt.ContainsKey("--supports-gcm"),
                has_rolled_token = rolled.Length == 16,
            };
            for (var i = 0; i < 4; i++) config.console[i] = address[i];
            for (var i = 0; i < 16; i++) config.companion[i] = companion[i];
            for (var i = 0; i < rolled.Length; i++) config.rolled_token[i] = rolled[i];
            var callbacks = new RipcordClientCallbacks
            {
                user = (void*)GCHandle.ToIntPtr(handle),
                log = &OnLog,
                stage = &OnStage,
                stream_info = &OnInfo,
                video_frame = &OnVideo,
                poll_passcode = &OnPasscode,
                poll_commands = &OnCommands,
                stats = &OnStats,
            };
            var random = new RipcordRandom { fill = &Fill };
            fixed (byte* k = key, dv = device)
            {
                config.registration_key = k;
                config.device_id = dv;
                client = NativeMethods.ripcord_client_new(&config, &callbacks, null, &random);
            }
            if (client == null)
            {
                Console.Error.WriteLine("console: ripcord_client_new refused the config");
                return 2;
            }

            RipcordClientStage reached;
            NativeMethods.ripcord_client_connect(client, &reached);
            Console.WriteLine($"connect returned at {reached}");
            var alive = true;
            var clock = Stopwatch.StartNew();
            while (alive)
            {
                state.Stop |= clock.Elapsed > TimeSpan.FromSeconds(seconds);
                NativeMethods.ripcord_client_pump(client, 5, &alive);
            }

            RipcordClientResult o;
            NativeMethods.ripcord_client_result(client, &o);
            Console.WriteLine($"result: stage {o.stage}, end {o.end_reason}, control v2 {o.control_v2}, token desync {o.v2_token_desync}");
            Console.WriteLine($"  stream version {o.stream_version}, curve {o.curve}, stream info {o.stream_info_parsed} " +
                $"({o.stream_width}x{o.stream_height}), verify dropped {o.verify_dropped}");
            Console.WriteLine($"  video {state.Video} ({state.Keyframes} keyframes), stats {state.Stats}, " +
                $"loss reports {o.loss_reports_sent}, input {o.input_state_sent}/{o.input_history_sent}");
            Console.WriteLine($"  last stats: {state.Last.packets_received} received, {state.Last.packets_lost} lost, " +
                $"{state.Last.kbps} kbps");
            var reason = Encoding.ASCII.GetString(new ReadOnlySpan<byte>(o.console_disconnect_reason, 64)).TrimEnd('\0');
            if (reason.Length > 0) Console.WriteLine($"  console's reason: {reason}");
            if (o.has_v2_next_token)
            {
                if (tokenOut is null)
                {
                    Console.WriteLine("  a v2 next token was minted; pass --token-out to keep it (it is not printed)");
                }
                else
                {
                    File.WriteAllText(tokenOut, Convert.ToHexString(new ReadOnlySpan<byte>(o.v2_next_token, 16)).ToLowerInvariant());
                    Console.WriteLine($"  the v2 next token is in {tokenOut}: use it as --rolled-token only if this session was accepted");
                }
            }
            return state.Keyframes > 0 ? 0 : 1;
        }
        finally
        {
            if (client != null)
                NativeMethods.ripcord_client_free(client);
            handle.Free();
        }
    }
}
