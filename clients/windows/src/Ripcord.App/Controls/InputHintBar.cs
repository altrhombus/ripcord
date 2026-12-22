using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Ripcord.Core.Input;

namespace Ripcord_App.Controls;

/// <summary>
/// The row of button prompts along the bottom of the window. It draws whatever the top input scope declares
/// and knows nothing about pages. Shown in Controller mode; in Keyboard mode only the prompts carrying a key
/// label, and only with a pad attached; hidden for pointer and touch. Never a focus target.
/// </summary>
public sealed class InputHintBar : ContentControl
{
    private readonly StackPanel _prompts = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 16,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    private IReadOnlyList<InputPrompt> _current = [];
    private InputMode _mode = InputMode.Pointer;
    private PadFamily _family = PadFamily.Generic;
    private bool _padAttached;
    private string? _acceptVerb;

    public InputHintBar()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Padding = new Thickness(16, 8, 16, 8);
        Visibility = Visibility.Collapsed;

        // Raw view, so a screen reader does not walk the bar itself.
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);

        Content = _prompts;
    }

    /// <summary>Sets the prompts to draw, from the top scope. Null clears them.</summary>
    public void Show(IReadOnlyList<InputPrompt>? prompts)
    {
        _current = prompts ?? [];
        Rebuild();
    }

    /// <summary>
    /// What the accept button does on the control that has focus ("Play", "Toggle", "Type"), or null for the
    /// scope's own word. Set by the window as focus moves; see <see cref="ButtonLabels.WithAcceptVerb"/>.
    /// </summary>
    public void SetAcceptVerb(string? verb)
    {
        if (_acceptVerb == verb)
        {
            return;
        }

        _acceptVerb = verb;
        Rebuild();
    }

    /// <summary>Sets the input mode, which decides whether the bar shows.</summary>
    public void SetMode(InputMode mode)
    {
        if (_mode == mode)
        {
            return;
        }

        _mode = mode;
        Rebuild();
    }

    /// <summary>
    /// Sets whether a pad is attached. Keyboard mode shows its prompts only with one attached; otherwise the
    /// bar would flicker as the user alternates between keyboard and mouse.
    /// </summary>
    public void SetPadAttached(bool attached)
    {
        if (_padAttached == attached)
        {
            return;
        }

        _padAttached = attached;
        Rebuild();
    }

    /// <summary>
    /// Sets which pad family the badges are worded for. See <see cref="ButtonLabels"/>.
    /// </summary>
    public void SetPadFamily(PadFamily family)
    {
        if (_family == family)
        {
            return;
        }

        _family = family;
        Rebuild();
    }

    private void Rebuild()
    {
        _prompts.Children.Clear();

        foreach (InputPrompt prompt in Visible())
        {
            _prompts.Children.Add(BuildPrompt(prompt));
        }

        Visibility = _prompts.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private IEnumerable<InputPrompt> Visible()
    {
        switch (_mode)
        {
            case InputMode.Controller:
                return ButtonLabels.WithAcceptVerb(_current, _acceptVerb);

            // Only prompts with a key label (InputPrompt.KeyLabel), and only with a pad attached.
            case InputMode.Keyboard:
                return _padAttached ? Where(_current, p => p.KeyLabel is not null) : [];

            // Touch and pointer: every action has a visible control.
            default:
                return [];
        }
    }

    private static IEnumerable<InputPrompt> Where(IReadOnlyList<InputPrompt> source, Func<InputPrompt, bool> keep)
    {
        foreach (InputPrompt prompt in source)
        {
            if (keep(prompt))
            {
                yield return prompt;
            }
        }
    }

    /// <summary>
    /// One prompt: a text badge, then the verb. A badge is never drawn without its verb.
    /// </summary>
    private FrameworkElement BuildPrompt(InputPrompt prompt)
    {
        string badgeText = _mode == InputMode.Keyboard && prompt.KeyLabel is { } key
            ? key
            : ButtonLabels.BadgeText(prompt.Button, _family);

        // Styles, not brushes looked up in code: a brush found in code never follows a theme switch.
        var badge = new Border
        {
            Style = Resource<Style>("RipcordHintBadgeStyle"),
            Child = new TextBlock
            {
                Text = badgeText,
                Style = Resource<Style>("RipcordHintKeyTextStyle"),
            },
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        row.Children.Add(badge);
        row.Children.Add(new TextBlock
        {
            Text = prompt.Verb,
            Style = Resource<Style>("RipcordHintVerbStyle"),
        });

        AutomationProperties.SetName(row, $"{badgeText}: {prompt.Verb}");
        return row;
    }

    private static T? Resource<T>(string key) where T : class
        => Application.Current.Resources.TryGetValue(key, out object? found) ? found as T : null;
}
