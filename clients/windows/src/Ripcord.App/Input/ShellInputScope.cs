using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Ripcord.Core.Input;

namespace Ripcord_App.Input;

/// <summary>
/// A WinUI surface's claim on the controller, with callbacks for the activation and deactivation edges.
///
/// <para>
/// When <paramref name="focusRoot"/> is given, the focused control is remembered on deactivation and restored
/// on activation, since WinUI restores nothing after a covering dialog closes. Restoring takes precedence:
/// <paramref name="onActivated"/> runs only when there is nothing to restore.
/// </para>
/// </summary>
public sealed class ShellInputScope(
    InputScopeKind kind,
    Action? onActivated = null,
    Action? onDeactivated = null,
    Func<XamlRoot?>? focusRoot = null,
    IReadOnlyList<InputPrompt>? prompts = null,
    bool readsPad = false) : IInputScope
{
    /// <summary>Weak, because a scope can outlive its page and must not keep the page's visual tree alive.</summary>
    private WeakReference<Control>? _remembered;

    public InputScopeKind Kind { get; } = kind;

    /// <summary>What the hint bar shows while this scope is on top. Defaults to the kind's prompts.</summary>
    public IReadOnlyList<InputPrompt> Prompts { get; } = prompts ?? ButtonLabels.DefaultFor(kind);

    /// <inheritdoc />
    public bool ReadsPad { get; } = readsPad;

    public void OnActivated()
    {
        if (TryRestoreFocus())
        {
            return;
        }

        onActivated?.Invoke();
    }

    public void OnDeactivated()
    {
        Remember();
        onDeactivated?.Invoke();
    }

    private void Remember()
    {
        _remembered = null;

        if (focusRoot?.Invoke() is not { } root)
        {
            return;
        }

        if (FocusManager.GetFocusedElement(root) is Control focused)
        {
            _remembered = new WeakReference<Control>(focused);
        }
    }

    private bool TryRestoreFocus()
    {
        if (_remembered is null || !_remembered.TryGetTarget(out Control? target))
        {
            return false;
        }

        _remembered = null;

        // A control collapsed, disabled or detached while covered cannot take focus: fall through to seeding.
        if (target.XamlRoot is null
            || !target.IsLoaded
            || !target.IsEnabled
            || target.Visibility != Visibility.Visible)
        {
            return false;
        }

        // FocusState.Keyboard, never Programmatic: Programmatic draws no focus visual.
        return target.Focus(FocusState.Keyboard);
    }
}
