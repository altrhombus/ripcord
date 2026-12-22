using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Ripcord.Core.Input;

namespace Ripcord_App.Input;

/// <summary>
/// The one way a dialog is shown. Wraps <see cref="ContentDialog.ShowAsync()"/> and pushes a Modal input
/// scope, so the dialog owns the pad while it is up, the surface underneath gets its deactivation edge (a
/// session releases held buttons) and focus returns to where it was on dismissal. Tab cycles inside the
/// dialog and the arrow keys use XY focus.
/// </summary>
public static class ModalHost
{
    /// <summary>
    /// Shows <paramref name="dialog"/> as a modal. The caller sets <c>XamlRoot</c>; without one this returns
    /// <see cref="ContentDialogResult.None"/>. <paramref name="readsPad"/> is for a dialog that reads the pad's
    /// buttons itself (<see cref="IInputScope.ReadsPad"/>), and <paramref name="prompts"/> for what the hint
    /// bar says they do.
    /// </summary>
    /// <remarks>
    /// Does not catch: a torn-down XamlRoot or WinUI's one-dialog-at-a-time rule throws to the caller. The
    /// scope is popped on every path.
    /// </remarks>
    public static async Task<ContentDialogResult> ShowAsync(
        ContentDialog dialog, bool readsPad = false, IReadOnlyList<InputPrompt>? prompts = null)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        if (dialog.XamlRoot is null)
        {
            // Showing without one throws, and during teardown that is a routine race. None: nothing was chosen.
            return ContentDialogResult.None;
        }

        dialog.TabFocusNavigation = KeyboardNavigationMode.Cycle;

        // The presses that open and close it already sound, so the dialog's own show and hide sounds are off.
        // B, which closes it without a press, plays Hide itself (FocusPilot).
        dialog.ElementSoundMode = ElementSoundMode.Off;
        dialog.XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled;

        // focusRoot so a modal remembers its own focus when a soft keyboard opens over it.
        var scope = new ShellInputScope(
            InputScopeKind.Modal, focusRoot: () => dialog.XamlRoot, prompts: prompts, readsPad: readsPad);
        App.Input.Scopes.Push(scope);

        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            App.Input.Scopes.Pop(scope);
        }
    }
}
