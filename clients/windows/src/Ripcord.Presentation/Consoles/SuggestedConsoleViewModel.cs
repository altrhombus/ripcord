using Ripcord.Core.Consoles;
using Ripcord.Core.Discovery;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Threading;

namespace Ripcord.Presentation.Consoles;

/// <summary>What a suggested console shows: one console on the account, or on this network, that isn't added yet.</summary>
/// <param name="Where">Where Ripcord knows it from, said plainly: "On your account" or "On this network".</param>
/// <param name="ActionLabel">"Add", "Adding…" while it pairs, or "Open Settings" once Add found nobody signed in.</param>
/// <param name="Note">Why the last Add didn't work, in one sentence, or empty.</param>
/// <param name="AddNamed">"Add {name}", for a surface with room for only the button.</param>
public sealed record SuggestedConsoleState(
    string DisplayName,
    string FamilyShortName,
    AccentRole Accent,
    string Where,
    string ActionLabel,
    string AddNamed,
    bool IsAdding,
    bool CanAdd,
    string Note,
    bool HasNote,
    string NotNowLabel,
    string AutomationName);

/// <summary>
/// One console the account lists that isn't added yet, offered on the console list with one-press Add
/// (docs/console-flow.md, "Your consoles appear without asking").
///
/// <para>
/// Add pairs through the account on the suggestion itself; when it lands, <see cref="Added"/> hands the new
/// record to the page. "Not now" remembers the console in settings and raises <see cref="Dismissed"/>. Both
/// are raised on the UI thread, inside a <c>Mutate</c>.
/// </para>
///
/// <para>
/// A console on this network that the account doesn't list (<see cref="ForNetwork"/>) may need a code, so its
/// Add raises <see cref="PairOnAddPage"/> and the add page takes it from its link step
/// (docs/console-flow.md, step 1).
/// </para>
/// </summary>
public sealed class SuggestedConsoleViewModel : ObservableState<SuggestedConsoleState>
{
    private readonly AccountConsoleAdder? _adder;
    private readonly ISettingsStore _settings;
    private readonly string _where;
    private readonly Action? _openAccountSettings;
    private bool _adding;
    private bool _needsSignIn;
    private string _note = string.Empty;

    /// <param name="console">The account's entry for the console.</param>
    /// <param name="adder">Pairs it through the account.</param>
    /// <param name="settings">Where "Not now" is remembered.</param>
    /// <param name="dispatcher">The UI dispatcher.</param>
    /// <param name="where">
    /// Where to say it is: "On your account" on the console list (the default), "On your account, away from
    /// here" on the add page.
    /// </param>
    /// <param name="openAccountSettings">
    /// Opens the account section of Settings. With it, an Add that found nobody signed in turns the button
    /// into the way there, for one press.
    /// </param>
    public SuggestedConsoleViewModel(
        CloudConsole console, AccountConsoleAdder adder, ISettingsStore settings, IUiDispatcher dispatcher,
        string? where = null, Action? openAccountSettings = null)
        : base(dispatcher)
    {
        _where = where ?? Strings.Suggestion_OnYourAccount;
        _openAccountSettings = openAccountSettings;
        Console = console ?? throw new ArgumentNullException(nameof(console));
        Id = console.Id;
        _adder = adder ?? throw new ArgumentNullException(nameof(adder));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    private SuggestedConsoleViewModel(DiscoveredConsole found, ISettingsStore settings, IUiDispatcher dispatcher)
        : base(dispatcher)
    {
        _where = Strings.Discovered_OnThisNetwork;
        Found = found;
        Id = found.Id ?? found.IpAddress.ToString();
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>A console that answered on this network and isn't on the account: Add opens the add page at it.</summary>
    public static SuggestedConsoleViewModel ForNetwork(
        DiscoveredConsole found, ISettingsStore settings, IUiDispatcher dispatcher)
        => new(found ?? throw new ArgumentNullException(nameof(found)), settings, dispatcher);

    /// <summary>The account's entry for the console; null for one suggested from this network.</summary>
    public CloudConsole? Console { get; }

    /// <summary>The console as it answered on this network; null for one suggested from the account.</summary>
    public DiscoveredConsole? Found { get; }

    /// <summary>What "Not now" remembers it by: the account's id, or the id it reports on the network.</summary>
    public string Id { get; }

    /// <summary>Add was pressed on a console from this network: pair it on the add page, from its link step.</summary>
    public event Action<DiscoveredConsole>? PairOnAddPage;

    /// <summary>The console was paired and stored: here is its record.</summary>
    public event Action<PairedConsole>? Added;

    /// <summary>The player said "Not now".</summary>
    public event Action? Dismissed;

    /// <summary>Pairs it through the account, on this suggestion. A second press while it pairs does nothing.</summary>
    public async Task AddAsync(CancellationToken cancellationToken = default)
    {
        // Decided here, synchronously, not inside a posted closure.
        if (_adding)
        {
            return;
        }

        if (Found is { } found)
        {
            Mutate(() => PairOnAddPage?.Invoke(found));
            return;
        }

        if (_needsSignIn && _openAccountSettings is { } open)
        {
            _needsSignIn = false;
            Mutate(() =>
            {
                _note = string.Empty;
                open();
            });
            return;
        }

        _adding = true;
        Mutate(() => _note = string.Empty);

        AccountAddOutcome outcome;
        try
        {
            outcome = await _adder!.AddAsync(Console!, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _adding = false;
            Mutate(() => { });
            return;
        }
        catch (Exception ex)
        {
            outcome = new AccountAddOutcome(
                AccountAddResult.Failed, null, Strings.Pairing_Failed, ex.Message);
        }

        _adding = false;
        _needsSignIn = outcome.Result == AccountAddResult.NotSignedIn && _openAccountSettings is not null;
        Mutate(() =>
        {
            _note = outcome.Message;
            if (outcome is { Result: AccountAddResult.Added, Console: { } paired })
            {
                Added?.Invoke(paired);
            }
        });
    }

    /// <summary>For a binding: <see cref="AddAsync"/>, started and not awaited; it reports through the state.</summary>
    public void Add() => _ = AddAsync();

    /// <summary>Stops suggesting this console. Kept in settings, so it stays gone after a restart.</summary>
    public void NotNow()
    {
        RipcordSettings current = _settings.Current;
        RipcordSettings next = current.WithDismissedSuggestion(Id);
        if (!ReferenceEquals(next, current))
        {
            _settings.Save(next);
        }

        Mutate(() => Dismissed?.Invoke());
    }

    protected override SuggestedConsoleState Compose()
    {
        ConsoleFamily family = Found is { } found
            ? ConsoleFamily.ForPlatform(found.Platform)
            : ConsoleFamily.ForHostType(Console!.Platform) ?? ConsoleFamily.Ps5;
        string name = Found is { } here
            ? (string.IsNullOrWhiteSpace(here.DisplayName) ? here.IpAddress.ToString() : here.DisplayName)
            : Console!.Name;
        string action = _adding ? Strings.Suggestion_Adding
            : _needsSignIn ? Strings.Session_OpenSettings
            : Strings.Suggestion_Add;
        return new SuggestedConsoleState(
            DisplayName: name,
            FamilyShortName: family.ShortName,
            Accent: family.Accent,
            Where: _where,
            ActionLabel: action,
            AddNamed: _needsSignIn ? Strings.Session_OpenSettings : string.Format(Strings.Suggestion_AddNamed, name),
            IsAdding: _adding,
            CanAdd: !_adding,
            Note: _note,
            HasNote: _note.Length > 0,
            NotNowLabel: Strings.Suggestion_NotNow,
            AutomationName: $"{name}, {family.ShortName}, {_where}. {action}");
    }
}
