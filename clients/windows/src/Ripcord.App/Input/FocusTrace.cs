using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Ripcord.Core.Platform;

namespace Ripcord_App.Input;

/// <summary>
/// Logs every focus move, with the Ripcord stack frames behind it, to <c>focus-trace.log</c> in the state
/// directory. Off unless <c>RIPCORD_TRACE_FOCUS=1</c>: it takes a stack trace per focus event.
///
/// <para>
/// It logs element type and <c>x:Name</c> only. Never log <c>Text</c> or a <c>WebView2</c> source: it runs
/// over the sign-in surface.
/// </para>
/// </summary>
public sealed class FocusTrace : IDisposable
{
    private readonly string _path;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _running;

    private FocusTrace(string label, string path)
    {
        _path = path;

        Write($"==== focus trace: {label} — {DateTimeOffset.Now:O} ====");

        FocusManager.GettingFocus += OnGettingFocus;
        FocusManager.LosingFocus += OnLosingFocus;
        FocusManager.GotFocus += OnGotFocus;
        FocusManager.LostFocus += OnLostFocus;

        _running = true;
    }

    /// <summary>True when <c>RIPCORD_TRACE_FOCUS</c> asks for tracing.</summary>
    public static bool Enabled
        => Environment.GetEnvironmentVariable("RIPCORD_TRACE_FOCUS") is "1" or "true" or "TRUE";

    /// <summary>Starts tracing. Returns null when tracing is off or the log cannot be opened.</summary>
    public static FocusTrace? StartIfEnabled(string label)
    {
        if (!Enabled)
        {
            return null;
        }

        try
        {
            string path = Path.Combine(new DefaultPlatformPaths().StateDirectory, "focus-trace.log");
            return new FocusTrace(label, path);
        }
        catch (Exception ex)
        {
            // The trace must never break the surface it diagnoses.
            Debug.WriteLine($"[Ripcord] focus trace could not start: {ex}");
            return null;
        }
    }

    public void Dispose()
    {
        if (!_running)
        {
            return;
        }

        _running = false;

        FocusManager.GettingFocus -= OnGettingFocus;
        FocusManager.LosingFocus -= OnLosingFocus;
        FocusManager.GotFocus -= OnGotFocus;
        FocusManager.LostFocus -= OnLostFocus;

        Write("==== focus trace ends ====");
    }

    /// <summary>
    /// <c>type#name</c>, never the element's content. A null element is <c>none</c>, which is what a click
    /// into a <c>WebView2</c> reports: focus is in a native child window.
    /// </summary>
    private static string Describe(object? element)
    {
        if (element is null)
        {
            return "none";
        }

        string type = element.GetType().Name;

        return element is FrameworkElement { Name.Length: > 0 } named
            ? $"{type}#{named.Name}"
            : type;
    }

    /// <summary>
    /// The Ripcord frames on the stack, listed, and a count of the rest. The entry point is excluded, so a
    /// move the platform made reads as <c>PLATFORM ONLY</c>.
    /// </summary>
    private static string Blame()
    {
        var trace = new StackTrace(skipFrames: 2, fNeedFileInfo: false);
        List<string> ours = [];
        int others = 0;

        foreach (StackFrame frame in trace.GetFrames())
        {
            var method = frame.GetMethod();
            string? owner = method?.DeclaringType?.FullName;

            if (owner is null)
            {
                continue;
            }

            if (!owner.StartsWith("Ripcord", StringComparison.Ordinal))
            {
                others++;
                continue;
            }

            // The entry point and the application bootstrap are under every stack.
            if (method!.Name is "Main" or "InvokeMain" or "OnLaunched")
            {
                continue;
            }

            ours.Add($"{owner.Split('.')[^1]}.{method.Name}");
        }

        return ours.Count == 0
            ? $"PLATFORM ONLY ({others} non-Ripcord frames)"
            : string.Join(" <- ", ours) + $" (+{others})";
    }

    private void OnGettingFocus(object? sender, GettingFocusEventArgs e)
        => Write($"GettingFocus  {Describe(e.OldFocusedElement)} -> {Describe(e.NewFocusedElement)}  "
                 + $"device={e.InputDevice} dir={e.Direction} state={e.FocusState} cancel={e.Cancel}  {Blame()}");

    private void OnLosingFocus(object? sender, LosingFocusEventArgs e)
        => Write($"LosingFocus   {Describe(e.OldFocusedElement)} -> {Describe(e.NewFocusedElement)}  "
                 + $"device={e.InputDevice} dir={e.Direction} state={e.FocusState} cancel={e.Cancel}  {Blame()}");

    private void OnGotFocus(object? sender, FocusManagerGotFocusEventArgs e)
        => Write($"GotFocus      {Describe(e.NewFocusedElement)}");

    private void OnLostFocus(object? sender, FocusManagerLostFocusEventArgs e)
        => Write($"LostFocus     {Describe(e.OldFocusedElement)}");

    private void Write(string line)
    {
        try
        {
            File.AppendAllText(_path, $"[{_clock.ElapsedMilliseconds,7} ms] {line}{Environment.NewLine}", Encoding.UTF8);
        }
        catch (Exception)
        {
            // Diagnostics never take the app down.
        }
    }
}
