using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Ripcord.Core.Input;
using Ripcord_App.Input;

namespace Ripcord_App.Controls;

/// <summary>
/// An on-screen keyboard for text entry with a controller or touch.
///
/// <para>
/// It is a Popup, so it renders above a <c>ContentDialog</c>, and <see cref="FocusPilot.DirectionalRoot"/>
/// already navigates inside the popup holding focus. Writes prefer <see cref="IValueProvider"/> over
/// <c>TextBox.Text</c>; both raise <c>TextChanged</c>, which the pairing flow validates on.
/// </para>
/// </summary>
public sealed class SoftKeyboardOverlay
{
    private const double KeySize = 56;
    private const double KeyGap = 8;

    private Popup? _popup;
    private ShellInputScope? _scope;
    private readonly List<Button> _letterKeys = [];
    private bool _shifted;

    public bool IsOpen => _popup is { IsOpen: true };

    /// <summary>
    /// Opens the keyboard for <paramref name="target"/>, synchronously. Returns false when there is no
    /// XamlRoot, the target exposes no writable value, or a keyboard is already up; the caller then treats
    /// the press as unhandled.
    /// </summary>
    public bool TryOpen(Control target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (IsOpen || target.XamlRoot is not { } root)
        {
            return false;
        }

        if (TargetFor(target) is not { } value)
        {
            return false;
        }

        _shifted = false;
        _letterKeys.Clear();

        FrameworkElement surface = BuildSurface(root, target, value);

        _popup = new Popup
        {
            XamlRoot = root,

            // No light dismiss: a press that misses a key would close it. Back closes it, through FocusPilot.
            IsLightDismissEnabled = false,
            Child = surface,
        };

        _popup.Closed += OnPopupClosed;
        root.Changed += OnXamlRootChanged;

        // The keyboard owns the pad while it is up. The scope underneath remembers the text box, so
        // dismissing returns focus to the field being edited.
        _scope = new ShellInputScope(InputScopeKind.Modal, focusRoot: () => target.XamlRoot);
        App.Input.Scopes.Push(_scope);

        _popup.IsOpen = true;

        // After a layout pass: the keys are not focusable until the popup has been measured.
        surface.DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                if (IsOpen && FocusManager.FindFirstFocusableElement(surface) is Control first)
                {
                    first.Focus(FocusState.Keyboard);
                }
            });

        return true;
    }

    /// <summary>Closes it if it is up.</summary>
    public void Hide()
    {
        if (_popup is { IsOpen: true } popup)
        {
            popup.IsOpen = false;
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // Layout
    // ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a field wants the keypad, read from the numeric <c>InputScope</c> it declares (as
    /// <c>LoginPinDialog</c> does with <c>NumericPin</c>).
    /// </summary>
    private static bool WantsKeypad(Control target)
    {
        InputScope? scope = target switch
        {
            TextBox box => box.InputScope,
            PasswordBox box => box.InputScope,
            _ => null,
        };

        if (scope?.Names is not { Count: > 0 } names)
        {
            return false;
        }

        foreach (InputScopeName name in names)
        {
            if (name.NameValue is InputScopeNameValue.NumericPin
                or InputScopeNameValue.Number
                or InputScopeNameValue.TelephoneNumber
                or InputScopeNameValue.Digits)
            {
                return true;
            }
        }

        return false;
    }

    private FrameworkElement BuildSurface(XamlRoot root, Control target, TextTarget value)
    {
        var keys = new StackPanel { Spacing = KeyGap, HorizontalAlignment = HorizontalAlignment.Center };

        foreach (string[] row in WantsKeypad(target) ? KeypadRows : QwertyRows)
        {
            keys.Children.Add(BuildRow(row, value));
        }

        var card = new Border
        {
            Background = Brush("AcrylicInAppFillColorDefaultBrush", "SolidBackgroundFillColorBaseBrush"),
            BorderBrush = Brush("SurfaceStrokeColorDefaultBrush", "ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16, 16, 16, 32),
            Child = keys,
        };

        // A full-window host: the keyboard centres by ordinary layout, over a scrim.
        var host = new Grid
        {
            Width = root.Size.Width,
            Height = root.Size.Height,
            Background = Brush("SmokeFillColorDefaultBrush", "ControlFillColorDefaultBrush"),
        };

        host.Children.Add(card);
        return host;
    }

    private StackPanel BuildRow(string[] row, TextTarget value)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = KeyGap,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        foreach (string key in row)
        {
            panel.Children.Add(BuildKey(key, value));
        }

        return panel;
    }

    private Button BuildKey(string key, TextTarget value)
    {
        var button = new Button
        {
            MinWidth = KeySize,
            MinHeight = KeySize,
            Content = KeyFace(key),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        // Space is five keys wide; every other key is square.
        if (key == KeySpace)
        {
            button.MinWidth = KeySize * 5;
        }

        AutomationProperties.SetName(button, KeyName(key));

        if (key.Length == 1 && char.IsLetter(key[0]))
        {
            _letterKeys.Add(button);
        }

        button.Click += (_, _) => OnKey(key, value);
        return button;
    }

    // ----------------------------------------------------------------------------------------------------
    // Keys
    // ----------------------------------------------------------------------------------------------------

    private const string KeyBackspace = "";
    private const string KeyShift = "↑";
    private const string KeySpace = " ";
    private const string KeyDone = "✓";

    private static readonly string[][] KeypadRows =
    [
        ["1", "2", "3"],
        ["4", "5", "6"],
        ["7", "8", "9"],
        [KeyBackspace, "0", KeyDone],
    ];

    /// <summary>A compact layout: enough for an IP address, a link code and an account id.</summary>
    private static readonly string[][] QwertyRows =
    [
        ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
        ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"],
        ["a", "s", "d", "f", "g", "h", "j", "k", "l", "-"],
        ["z", "x", "c", "v", "b", "n", "m", ".", "_", "@"],
        [KeyShift, KeySpace, KeyBackspace, KeyDone],
    ];

    private void OnKey(string key, TextTarget value)
    {
        switch (key)
        {
            case KeyDone:
                Hide();
                return;

            case KeyShift:
                _shifted = !_shifted;
                foreach (Button letter in _letterKeys)
                {
                    if (letter.Content is string face && face.Length == 1)
                    {
                        letter.Content = _shifted ? face.ToUpperInvariant() : face.ToLowerInvariant();
                    }
                }

                return;

            case KeyBackspace:
            {
                string current = value.Read();
                if (current.Length > 0)
                {
                    Write(value, current[..^1]);
                }

                return;
            }

            default:
            {
                string typed = _shifted && key.Length == 1 ? key.ToUpperInvariant() : key;
                Write(value, value.Read() + typed);

                // Shift is one-shot.
                if (_shifted)
                {
                    OnKey(KeyShift, value);
                }

                return;
            }
        }
    }

    private static void Write(TextTarget value, string text)
    {
        try
        {
            value.Write(text);
        }
        catch (Exception ex)
        {
            // A target can reject a value (MaxLength, a validating setter). The keystroke is dropped.
            System.Diagnostics.Debug.WriteLine($"Soft keyboard rejected input: {ex.Message}");
        }
    }

    private static string KeyFace(string key) => key switch
    {
        KeyBackspace => "⌫",
        KeyShift => "⇧",
        KeySpace => "space",
        KeyDone => "Done",
        _ => key,
    };

    /// <summary>The key's automation name, since a screen reader cannot read a glyph.</summary>
    private static string KeyName(string key) => key switch
    {
        KeyBackspace => "Backspace",
        KeyShift => "Shift",
        KeySpace => "Space",
        KeyDone => "Done",
        _ => key,
    };

    // ----------------------------------------------------------------------------------------------------
    // Lifetime
    // ----------------------------------------------------------------------------------------------------

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_popup?.Child is Grid host)
        {
            host.Width = sender.Size.Width;
            host.Height = sender.Size.Height;
        }
    }

    private void OnPopupClosed(object? sender, object e)
    {
        // Teardown hangs off Closed, so Back, which closes the topmost popup directly, tears down as Done does.
        if (_popup is { } popup)
        {
            popup.Closed -= OnPopupClosed;

            if (popup.XamlRoot is { } root)
            {
                root.Changed -= OnXamlRootChanged;
            }
        }

        if (_scope is { } scope)
        {
            App.Input.Scopes.Pop(scope);
            _scope = null;
        }

        _popup = null;
        _letterKeys.Clear();
    }

    /// <summary>Where the keys write, and what they read back.</summary>
    private sealed record TextTarget(Func<string> Read, Action<string> Write);

    /// <summary>
    /// How to edit a control's text: the <see cref="IValueProvider"/> pattern, falling back to the property.
    /// Keep the fallback: where the pattern is missing, the keyboard would otherwise not appear. Null when the
    /// control has no writable text.
    /// </summary>
    private static TextTarget? TargetFor(Control control)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(control)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(control);

        if (peer?.GetPattern(PatternInterface.Value) is IValueProvider { IsReadOnly: false } value)
        {
            return new TextTarget(() => value.Value ?? string.Empty, value.SetValue);
        }

        return control switch
        {
            TextBox { IsReadOnly: false } box => new TextTarget(
                () => box.Text ?? string.Empty,
                text => box.Text = text),

            PasswordBox box => new TextTarget(
                () => box.Password ?? string.Empty,
                text => box.Password = text),

            _ => null,
        };
    }

    /// <summary>
    /// A theme brush by key, with a fallback: an acrylic resource is absent when transparency is off.
    /// </summary>
    private static Brush? Brush(string key, string fallbackKey)
    {
        ResourceDictionary resources = Application.Current.Resources;

        if (resources.TryGetValue(key, out object? found) && found is Brush brush)
        {
            return brush;
        }

        return resources.TryGetValue(fallbackKey, out object? fallback) ? fallback as Brush : null;
    }
}
