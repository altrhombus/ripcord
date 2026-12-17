using Ripcord.Core.Consoles;
using Ripcord.Core.Settings;
using Ripcord.Presentation.Accounts;
using Ripcord.Presentation.Pairing;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Threading;

namespace Ripcord.Presentation.Consoles;

/// <summary>What a suggested console shows: one console on the account that isn't added yet.</summary>
/// <param name="Where">Where Ripcord knows it from, said plainly: "On your account".</param>
/// <param name="ActionLabel">"Add", or "Adding…" while it pairs.</param>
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
/// Add pairs through the account on the suggestion itself, no wizard; when it lands, <see cref="Added"/> hands
/// the new record to the page, which turns the suggestion into the console's own card. "Not now" remembers the
/// console in settings and raises <see cref="Dismissed"/>. Both are raised on the UI thread, inside a
/// <c>Mutate</c>.
/// </para>
/// </summary>
public sealed class SuggestedConsoleViewModel : ObservableState<SuggestedConsoleState>
{
    private readonly AccountConsoleAdder _adder;
    private readonly ISettingsStore _settings;
    private readonly string _where;
    private bool _adding;
    private string _note = string.Empty;

    /// <param name="where">
    /// Where to say it is: "On your account" on the console list (the default), "On your account, away from
    /// here" on the add page, beside consoles that answered on this network.
    /// </param>
    public SuggestedConsoleViewModel(
        CloudConsole console, AccountConsoleAdder adder, ISettingsStore settings, IUiDispatcher dispatcher,
        string? where = null)
        : base(dispatcher)
    {
        _where = where ?? Strings.Suggestion_OnYourAccount;
        Console = console ?? throw new ArgumentNullException(nameof(console));
        _adder = adder ?? throw new ArgumentNullException(nameof(adder));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>The account's entry for the console.</summary>
    public CloudConsole Console { get; }

    /// <summary>The console was paired and stored: here is its record.</summary>
    public event Action<PairedConsole>? Added;

    /// <summary>The player said "Not now".</summary>
    public event Action? Dismissed;

    /// <summary>Pair it through the account, on this suggestion. A second press while it pairs does nothing.</summary>
    public async Task AddAsync(CancellationToken cancellationToken = default)
    {
        // Decided here, synchronously, and not inside a posted closure (the layer's second rule).
        if (_adding)
        {
            return;
        }

        _adding = true;
        Mutate(() => _note = string.Empty);

        AccountAddOutcome outcome;
        try
        {
            // A console that isn't here pairs through the account, which takes longer: the suggestion says so
            // while it waits.
            outcome = await _adder
                .AddAsync(Console, cancellationToken, note => Mutate(() => _note = note))
                .ConfigureAwait(false);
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

    /// <summary>Stop suggesting this console. Kept in settings, so it stays gone after a restart.</summary>
    public void NotNow()
    {
        RipcordSettings current = _settings.Current;
        RipcordSettings next = current.WithDismissedSuggestion(Console.Id);
        if (!ReferenceEquals(next, current))
        {
            _settings.Save(next);
        }

        Mutate(() => Dismissed?.Invoke());
    }

    protected override SuggestedConsoleState Compose()
    {
        ConsoleFamily family = ConsoleFamily.ForHostType(Console.Platform) ?? ConsoleFamily.Ps5;
        string action = _adding ? Strings.Suggestion_Adding : Strings.Suggestion_Add;
        return new SuggestedConsoleState(
            DisplayName: Console.Name,
            FamilyShortName: family.ShortName,
            Accent: family.Accent,
            Where: _where,
            ActionLabel: action,
            AddNamed: string.Format(Strings.Suggestion_AddNamed, Console.Name),
            IsAdding: _adding,
            CanAdd: !_adding,
            Note: _note,
            HasNote: _note.Length > 0,
            NotNowLabel: Strings.Suggestion_NotNow,
            AutomationName: $"{Console.Name}, {family.ShortName}, {_where}. {action}");
    }
}
