using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Ripcord.Core.Platform;

namespace Ripcord.Presentation.Halyard;

/// <summary>
/// Writes the account-pairing rendezvous down, stage by stage, so a failure says where it stopped. It is the
/// app's sink for the pairing layer's <c>Log</c>: push connected, session created, connect command sent, console
/// joined, seed recovered, OFFER received.
///
/// <para>
/// Off unless asked for: <c>RIPCORD_TRACE_PAIRING=1</c>.
/// </para>
///
/// <para>
/// Identifiers are replaced by their shape. Session ids, device ids and hashed ids go through as
/// <c>&lt;id:32&gt;</c>: the length and nothing else, because nothing tied to a specific console or account
/// leaves the captures folder. Addresses go through as <c>&lt;addr&gt;</c> with their port kept, and hardware
/// addresses as <c>&lt;mac&gt;</c>. A name has no shape to match: a caller writes its length, never the name.
/// </para>
/// </summary>
public sealed class HalyardPairingTrace
{
    /// <summary>
    /// A GUID, a long hex run, or a long base64 run: anything id-shaped. The base64 branch requires a digit or a
    /// <c>+</c>/<c>/</c>, so a long camelCase field name is not redacted as an id.
    /// </summary>
    private static readonly Regex Identifier = new(
        @"\b([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"
        + @"|[0-9a-fA-F]{16,}"
        + @"|(?=[A-Za-z0-9+/]*[0-9+/])[A-Za-z0-9+/]{20,}={0,2})\b",
        RegexOptions.Compiled);

    /// <summary>A dotted IPv4 address, or an IPv6 one in the brackets an endpoint prints it in.</summary>
    private static readonly Regex Address = new(
        @"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])|\[[0-9a-fA-F:.]*:[0-9a-fA-F:.]*(?:%\w+)?\]",
        RegexOptions.Compiled);

    /// <summary>Six hex pairs, separated by colons or dashes.</summary>
    private static readonly Regex HardwareAddress = new(
        @"(?<![0-9a-fA-F:-])[0-9a-fA-F]{2}(?:[:-][0-9a-fA-F]{2}){5}(?![0-9a-fA-F:-])",
        RegexOptions.Compiled);

    private readonly string _path;
    private readonly object _gate = new();

    private DateTimeOffset _previous;

    private HalyardPairingTrace(string path)
    {
        _path = path;
        _previous = DateTimeOffset.Now;

        Write($"==== pairing trace opened {DateTimeOffset.Now:O} (at app start, not at a pairing) ====");
    }

    /// <summary>True when <c>RIPCORD_TRACE_PAIRING</c> asks for tracing.</summary>
    public static bool Enabled
        => Environment.GetEnvironmentVariable("RIPCORD_TRACE_PAIRING") is "1" or "true" or "TRUE";

    /// <summary>A sink to hand the pairing options, or null when tracing is off.</summary>
    public static Action<string>? SinkIfEnabled(IPlatformPaths paths)
    {
        if (!Enabled)
        {
            return null;
        }

        try
        {
            var trace = new HalyardPairingTrace(Path.Combine(paths.StateDirectory, "pairing-trace.log"));
            return trace.Write;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Ripcord] pairing trace could not start: {ex}");
            return null;
        }
    }

    /// <summary>What a line becomes before it is written: every identifier and address replaced by its shape.</summary>
    public static string Redact(string line)
    {
        // Hardware addresses first: the address rule would otherwise read a bracketed one as IPv6.
        string safe = HardwareAddress.Replace(line, "<mac>");
        safe = Address.Replace(safe, "<addr>");
        return Identifier.Replace(safe, m => $"<id:{m.Length}>");
    }

    /// <summary>
    /// Writes one line with the wall clock and the gap since the previous line. Not elapsed-since-start: the
    /// sink is built at app start, long before a pairing begins.
    /// </summary>
    private void Write(string line)
    {
        try
        {
            string safe = Redact(line);

            // The sink is called from the push receive loop as well as the pairing task. The lock keeps the file
            // and the previous timestamp moving together.
            lock (_gate)
            {
                DateTimeOffset now = DateTimeOffset.Now;
                TimeSpan gap = now - _previous;
                _previous = now;

                File.AppendAllText(
                    _path,
                    $"{now:HH:mm:ss.fff}  +{gap.TotalSeconds,6:0.000}s  {safe}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch (Exception)
        {
            // A diagnostic never takes the app down.
        }
    }
}
