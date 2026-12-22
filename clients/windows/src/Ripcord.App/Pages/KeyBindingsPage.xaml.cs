using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Ripcord.Core.Input;
using Ripcord.Presentation.Resources;
using Ripcord.Presentation.Settings;
using Windows.System;

namespace Ripcord_App.Pages;

/// <summary>
/// One row of the rebinding list. It notifies, because rebuilding the collection on a rebind would destroy the
/// item containers and with them focus.
/// </summary>
public sealed class KeyBindingRow(InputAction action, string actionName, string keyNames) : INotifyPropertyChanged
{
    private string _keyNames = keyNames;

    public event PropertyChangedEventHandler? PropertyChanged;

    public InputAction Action { get; } = action;

    public string ActionName { get; } = actionName;

    public string KeyNames
    {
        get => _keyNames;
        set
        {
            if (_keyNames == value)
            {
                return;
            }

            _keyNames = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(KeyNames)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChangeButtonName)));
        }
    }

    /// <summary>The automation name of the row's Change button: the action and its keys.</summary>
    public string ChangeButtonName => string.Format(CultureInfo.CurrentCulture, Strings.KeyBindings_ChangeButtonName, ActionName, KeyNames);
}

/// <summary>
/// Rebinds keys by capturing a keypress. A page, not a dialog: a <c>ContentDialog</c> reserves Escape and Enter,
/// and capture wants every key (Enter is a default binding here, Start). Changes save as they are made.
/// </summary>
public sealed partial class KeyBindingsPage : Page
{
    /// <summary>Actions offered for rebinding, grouped, in display order. Stick directions are included.</summary>
    private static readonly (string Heading, InputAction[] Actions)[] Rebindable =
    [
        (Strings.KeyBindings_GroupSticks,
        [
            InputAction.LeftStickUp, InputAction.LeftStickDown, InputAction.LeftStickLeft, InputAction.LeftStickRight,
            InputAction.RightStickUp, InputAction.RightStickDown, InputAction.RightStickLeft, InputAction.RightStickRight,
            InputAction.LeftStickClick, InputAction.RightStickClick,
        ]),
        (Strings.KeyBindings_GroupButtons, [InputAction.South, InputAction.East, InputAction.West, InputAction.North]),
        (Strings.KeyBindings_GroupDpad, [InputAction.DPadUp, InputAction.DPadDown, InputAction.DPadLeft, InputAction.DPadRight]),
        (Strings.KeyBindings_GroupShoulders,
            [InputAction.LeftShoulder, InputAction.RightShoulder, InputAction.LeftTrigger, InputAction.RightTrigger]),
        (Strings.KeyBindings_GroupSystem, [InputAction.Start, InputAction.Select, InputAction.Guide, InputAction.TouchpadClick]),
    ];

    private readonly ObservableCollection<KeyBindingRow> _rows = [];
    private readonly SettingsViewModel _viewModel;

    private InputBindings _bindings;
    private InputAction _capturing = InputAction.None;

    public KeyBindingsPage()
    {
        InitializeComponent();

        _viewModel = App.Services.CreateSettingsViewModel();
        _bindings = App.Services.Settings.Current.InputBindings;

        Refresh();
        BuildGroups();

        // The preview stage, so capture sees the key before the list's own arrow-key navigation.
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void Rebind_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: InputAction action })
        {
            return;
        }

        _capturing = action;
        CaptureBar.Title = string.Format(CultureInfo.CurrentCulture, Strings.KeyBindings_PressKeyFor, action.DisplayName());
        CaptureBar.Message = Strings.KeyBindings_CaptureHint;
        CaptureBar.Severity = InfoBarSeverity.Informational;
        CaptureBar.IsOpen = true;
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _bindings = _bindings with { Keyboard = InputBindings.DefaultKeyboard };
        Commit();
        Refresh();
        Announce(Strings.KeyBindings_ResetDone);
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_capturing == InputAction.None)
        {
            return;
        }

        e.Handled = true;
        int key = (int)e.Key;

        // Backspace unbinds, so it cannot itself be bound here. Core still permits it, so a config file may bind it.
        if (e.Key == VirtualKey.Back)
        {
            _bindings = _bindings.WithoutAction(_capturing);
            Done(Strings.KeyBindings_Cleared);
            return;
        }

        if (!InputBindings.IsBindable(key))
        {
            // Reserved or unrecognised: say so and stay armed.
            CaptureBar.Message = string.Format(CultureInfo.CurrentCulture, Strings.KeyBindings_Reserved, KeyName(key));
            CaptureBar.Severity = InfoBarSeverity.Warning;
            return;
        }

        // One key drives one action, so binding a key already in use moves it. Warn about the action that lost it.
        string? stolenFrom = _bindings.Keyboard.TryGetValue(key, out InputAction previous) && previous != _capturing
            ? previous.DisplayName()
            : null;

        _bindings = _bindings.WithoutAction(_capturing).WithKey(key, _capturing);
        Done(stolenFrom is null ? null : string.Format(CultureInfo.CurrentCulture, Strings.KeyBindings_Moved, KeyName(key), stolenFrom, _capturing.DisplayName()));
    }

    private void Done(string? message)
    {
        _capturing = InputAction.None;
        Commit();
        Refresh();

        if (message is null)
        {
            CaptureBar.IsOpen = false;
            CaptureBar.Severity = InfoBarSeverity.Informational;
            return;
        }

        Announce(message);
    }

    private void Announce(string message)
    {
        CaptureBar.Title = message;
        CaptureBar.Message = string.Empty;
        CaptureBar.Severity = InfoBarSeverity.Informational;
        CaptureBar.IsOpen = true;
    }

    /// <summary>Persists the bindings. Called on every edit: the page has no OK button.</summary>
    private void Commit() => _viewModel.SetInputBindings(_bindings);

    /// <summary>
    /// Brings the displayed keys in line with <see cref="_bindings"/>. Rows are built once and then updated, never
    /// rebuilt, so focus survives.
    /// </summary>
    private void Refresh()
    {
        if (_rows.Count == 0)
        {
            foreach (InputAction action in Rebindable.SelectMany(group => group.Actions))
            {
                _rows.Add(new KeyBindingRow(action, action.DisplayName(), NamesFor(action)));
            }

            return;
        }

        foreach (KeyBindingRow row in _rows)
        {
            row.KeyNames = NamesFor(row.Action);
        }
    }

    /// <summary>
    /// A section heading and its cards per group, as Settings lays out its own. Built once, from the rows
    /// <see cref="Refresh"/> made, so a rebind updates a card in place.
    /// </summary>
    private void BuildGroups()
    {
        var template = (DataTemplate)Resources["BindingRowTemplate"];

        foreach ((string heading, InputAction[] actions) in Rebindable)
        {
            var section = new StackPanel { Spacing = 4 };
            section.Children.Add(new TextBlock
            {
                Text = heading,
                Style = (Style)Application.Current.Resources["RipcordSectionHeaderStyle"],
            });

            // Not a tab stop itself, so focus moves between the Change buttons and never onto the list.
            section.Children.Add(new ItemsControl
            {
                IsTabStop = false,
                ItemTemplate = template,
                ItemsSource = _rows.Where(row => actions.Contains(row.Action)).ToList(),
            });

            BindingGroups.Children.Add(section);
        }
    }

    private string NamesFor(InputAction action)
    {
        IReadOnlyList<int> keys = _bindings.KeysFor(action);
        return keys.Count == 0 ? "—" : string.Join(", ", keys.Select(KeyName));
    }

    /// <summary>
    /// A readable name for a virtual-key code, spelling out the ones whose enum names read badly ("Number1").
    /// </summary>
    private static string KeyName(int key) => (VirtualKey)key switch
    {
        VirtualKey.Space => Strings.KeyBindings_KeySpace,
        VirtualKey.Enter => Strings.KeyBindings_KeyEnter,
        VirtualKey.Tab => Strings.KeyBindings_KeyTab,
        VirtualKey.Back => Strings.KeyBindings_KeyBackspace,
        VirtualKey.Escape => Strings.KeyBindings_KeyEscape,
        VirtualKey.Left => Strings.KeyBindings_KeyLeft,
        VirtualKey.Right => Strings.KeyBindings_KeyRight,
        VirtualKey.Up => Strings.KeyBindings_KeyUp,
        VirtualKey.Down => Strings.KeyBindings_KeyDown,
        >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((char)('0' + (key - (int)VirtualKey.Number0))).ToString(),
        >= VirtualKey.A and <= VirtualKey.Z => ((char)key).ToString(),
        var other => other.ToString(),
    };
}
