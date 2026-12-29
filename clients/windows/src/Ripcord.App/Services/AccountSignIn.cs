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
            // The view-model holds the reason. Returned too, because only the settings page draws that state:
            // any other caller would show nothing.
            return account.State.Error is { Length: > 0 } reason
                ? AccountSignInResult.Failed(reason)
                : AccountSignInResult.Cancelled;
        }

        await account.LoadConsolesAsync();
        await account.LoadAvatarAsync();

        return AccountSignInResult.Succeeded;
    }
}

/// <summary>
/// What came of a sign-in attempt. <c>Failure</c> is a sentence to show the user: the sign-in surface could
/// not run, or the sign-in did not complete. A cancelled sign-in is neither signed in nor a failure.
/// </summary>
public readonly record struct AccountSignInResult(bool SignedIn, string? Failure)
{
    /// <summary>The user closed the sign-in page.</summary>
    public static AccountSignInResult Cancelled => new(false, null);

    /// <summary>Signed in, and the account's console list has been loaded.</summary>
    public static AccountSignInResult Succeeded => new(true, null);

    /// <summary>The sign-in did not happen, with a sentence saying why.</summary>
    public static AccountSignInResult Failed(string message) => new(false, message);
}
