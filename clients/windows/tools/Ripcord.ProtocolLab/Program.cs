using Ripcord.ProtocolLab;

// Ripcord ProtocolLab - a console harness for driving and verifying the connect pipeline against
// real hardware and captures, without the full UI.
//
// Cloud commands read the OAuth client credential from the environment (RIPCORD_CLIENT_ID,
// RIPCORD_CLIENT_SECRET, RIPCORD_REDIRECT_URI), from client.json in the config directory, or from the
// credential this build bundles (NOTICE), in that order. `signin` stores a refresh token in the same
// account.json the app reads, so signing in here signs the app in too; RIPCORD_REFRESH_TOKEN works for a
// token obtained out of band.

// Console names, addresses, account ids, MACs and keys print as placeholders unless --show-identifiers is given
// (LabOutput).
args = LabOutput.Install(args);

// --engine native is accepted and changes nothing: the Rust engine is the only one (LabEngine).
if (LabEngine.Install(args) is not { } rest)
{
    return 1;
}

args = rest;
if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

if (!LabEngine.Check(args[0]))
{
    return 1;
}

try
{
    return args[0].ToLowerInvariant() switch
    {
        "discover" => await LabCommands.DiscoverAsync(),
        "register" => await LabCommands.RegisterAsync(args),
        "accountpair" => await LabCommands.AccountPairAsync(args),
        "accountconnect" => await LabCommands.AccountConnectAsync(args),
        "sessions" => await LabCommands.SessionsAsync(args),
        "replay" => await LabCommands.ReplayAsync(args),
        "authurl" => LabCommands.PrintAuthUrl(),
        "signin" => await LabCommands.SignInAsync(),
        "cloud" => await LabCommands.CloudAsync(),
        "profile" => await LabCommands.ProfileAsync(),
        "cloudwake" => await LabCommands.CloudWakeAsync(args),
        "signaling" => await LabCommands.SignalingAsync(args),
        "wanconnect" => await LabCommands.WanConnectAsync(args),
        "connect" => await LabCommands.ConnectAsync(args),
        _ => Unknown(args[0]),
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

static int Unknown(string verb)
{
    Console.Error.WriteLine($"unknown command: {verb}");
    PrintUsage();
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        Ripcord ProtocolLab

        Commands:
          discover                       LAN SRCH discovery; lists reachable consoles
          register <ip> <passcode> <accountId> [ps4|ps5] [v1|v2]   live PIN pairing -> pairing record
          accountpair <ip> <duid> [ps4|ps5]   live account (no-PIN) pairing: the console delivers the seed over the cloud
          accountconnect <ip> <duid> [ps4|ps5]   open a session over the account route (pair first)
          sessions <id>... | sessions leave <id>...   read back or leave cloud sessions (PSN has no list endpoint)
          replay synth                   run synthetic stream packets through the demuxer (Stage 0)
          replay <file>                  replay length-prefixed packets from a file through the demuxer
          authurl                        print the OAuth authorize URL (needs client env vars)
          signin                         full first-run sign-in: prints the URL, takes the redirect on stdin
          cloud                          list the account's consoles (uses the stored session, or RIPCORD_REFRESH_TOKEN)
          profile                        ask the account's profile for its avatar; prints the answer's shape only
          cloudwake <duid>               ask PSN to wake a console, by the duid `cloud` prints
          signaling <duid> [ip] [port]   drive session-create -> command -> OFFER (stops before the push channel)
          wanconnect <duid>              full rendezvous: session -> wake -> STUN -> OFFER -> read console candidates
          connect <ip>                   open a LAN session with the stored pairing

        Options:
        """);
    Console.WriteLine("  --show-identifiers              print names, addresses and ids raw (your terminal only)");
}
