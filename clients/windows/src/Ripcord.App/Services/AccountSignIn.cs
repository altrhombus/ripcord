using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Ripcord.Presentation.Accounts;
using Ripcord_App.Dialogs;
using Ripcord_App.Input;

namespace Ripcord_App.Services;

/// <summary>Runs the account sign-in as a modal over whatever surface asked for it.</summary>
public static class AccountSignIn
{
    /// <summary>
    /// Shows the sign-in web view, completes the exchange and loads the account's console list. The exchange
    /// runs after the dialog has closed.
    /// </summary>
    /// <param name="account">A view-model over the shared session; every caller may hold its own.</param>
    /// <param name="xamlRoot">The root to host the dialog in: the calling page's.</param>
    public static async Task<AccountSignInResult> RunAsync(AccountViewModel account, XamlRoot? xamlRoot)
    {
        ArgumentNullException.ThrowIfNull(account);

        var dialog = new AccountSignInDialog(account) { XamlRoot = xamlRoot };

        try
        {
            // Through ModalHost, never ContentDialog.ShowAsync directly: the dialog needs a Modal input scope
            // pushed for it, or the surface underneath keeps the pad. ModalHostTests enforces this.
            await ModalHost.ShowAsync(dialog);
        }
        catch (Exception ex)
        {
            // Most likely another dialog is already up. Nothing was started, so there is nothing to undo.
            Debug.WriteLine($"[Ripcord] sign-in dialog failed to show: {ex}");
            return AccountSignInResult.Cancelled;
        }

        if (dialog.Failure is { } failure)
        {
            return AccountSignInResult.Failed(failure);
        }

        if (dialog.CompletedRedirect is not { } redirect)
        {
            // Cancelled.
            return AccountSignInResult.Cancelled;
        }

        await account.CompleteSignInAsync(redirect);

        if (account.State.Step != AccountStep.SignedIn)
        {
            // The view-model has already put the reason in its own state, which the settings page renders.
            return AccountSignInResult.Cancelled;
        }

        await account.LoadConsolesAsync();

        return AccountSignInResult.Succeeded;
    }
}

/// <summary>
/// What came of a sign-in attempt. <c>Failure</c> is a sentence to show the user, set only when the sign-in
/// surface itself could not run. A cancelled sign-in is neither signed in nor a failure.
/// </summary>
public readonly record struct AccountSignInResult(bool SignedIn, string? Failure)
{
    /// <summary>The user closed the sign-in page, or it ended without an identity and said why itself.</summary>
    public static AccountSignInResult Cancelled => new(false, null);

    /// <summary>Signed in, and the account's console list has been loaded.</summary>
    public static AccountSignInResult Succeeded => new(true, null);

    /// <summary>The sign-in surface could not run, with a sentence saying so.</summary>
    public static AccountSignInResult Failed(string message) => new(false, message);
}
