using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Ripcord_App.Input;
using Ripcord.Presentation.Accounts;

namespace Ripcord_App.Dialogs;

/// <summary>
/// Hosts the account web sign-in and catches the authorization code out of the redirect. An embedded web view,
/// because the OAuth redirect goes to a URL on Sony's own domain, not a loopback address, so something has to
/// watch the navigation. Which URL to open and what the code means belong to <see cref="IAccountSession"/>.
/// The dialog closes itself when the redirect appears.
/// </summary>
public sealed partial class AccountSignInDialog : ContentDialog
{
    private readonly AccountViewModel _account;

    /// <summary>Null unless <c>RIPCORD_TRACE_FOCUS=1</c>.</summary>
    private FocusTrace? _focusTrace;

    private bool _completed;

    public AccountSignInDialog(AccountViewModel account)
    {
        _account = account ?? throw new ArgumentNullException(nameof(account));

        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            _focusTrace?.Dispose();
            _focusTrace = null;
        };
    }

    /// <summary>
    /// The redirect the flow completed on, or null if the user cancelled. The caller hands it to the view-model;
    /// this dialog does not complete the sign-in itself.
    /// </summary>
    public Uri? CompletedRedirect { get; private set; }

    /// <summary>Set when the web view could not start, so the caller can say why.</summary>
    public string? Failure { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Before the web view exists, so the trace covers the dialog opening.
        _focusTrace = FocusTrace.StartIfEnabled("account sign-in");

        try
        {
            // Explicit, so a missing or broken WebView2 runtime surfaces here as a message, not an empty dialog.
            await Browser.EnsureCoreWebView2Async();

            string? url = _account.BeginSignIn();
            if (url is null)
            {
                Fail("Sign-in isn't available in this build.");
                return;
            }

            // The WebView2 profile is per-environment, not per-control, so the sign-in request itself carries
            // prompt=always, which makes the page re-authenticate regardless of what is cached.
            Browser.Source = new Uri(url);

            // Hand XAML focus to the web view and leave it there. A WebView2 is a native child HWND, so with focus
            // in its content FocusManager.GetFocusedElement returns null, and anything that re-seeds focus on that
            // deselects the field being typed in. The shell's own seeding is barred while a modal is up.
            _ = Browser.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            // Most often a missing WebView2 runtime.
            Debug.WriteLine($"[Ripcord] sign-in web view failed: {ex}");
            Fail("Couldn't open the sign-in page. Ripcord needs the Microsoft Edge WebView2 runtime, which is "
                 + "normally part of Windows.");
        }
    }

    /// <summary>
    /// Watches every navigation for the redirect carrying the code. <c>NavigationStarting</c>, cancelled once
    /// matched, so the redirect target on Sony's site never loads.
    /// </summary>
    private void OnNavigationStarting(WebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        LoadingPanel.Visibility = Visibility.Collapsed;

        if (_completed || !Uri.TryCreate(args.Uri, UriKind.Absolute, out Uri? uri))
        {
            return;
        }

        if (!_account.IsCompletionRedirect(uri))
        {
            return;
        }

        _completed = true;
        args.Cancel = true;
        CompletedRedirect = uri;

        Hide();
    }

    private void Fail(string message)
    {
        Failure = message;
        LoadingPanel.Visibility = Visibility.Visible;
        LoadingText.Text = message;
    }
}
