namespace Ripcord.Core.Input;

/// <summary>What kind of surface is claiming the pad.</summary>
public enum InputScopeKind
{
    /// <summary>App furniture: the console list, settings, about. Directional focus and activation.</summary>
    Chrome,

    /// <summary>A running stream. Frames are forwarded to the console rather than steering the interface.</summary>
    Session,

    /// <summary>
    /// Something over the top of whatever is underneath: a dialog, a keyboard overlay. It can cover a Session
    /// as well as a page.
    /// </summary>
    Modal,
}

/// <summary>
/// One claim on the controller. Implementations add whatever their front end needs (a focus root, prompts),
/// but the arbiter only ever sees this.
/// </summary>
public interface IInputScope
{
    InputScopeKind Kind { get; }

    /// <summary>
    /// What this surface offers the user right now, for the hint bar to draw. The contract shared by all three
    /// inputs: the South button, Enter and a primary click activate what has focus; the East button and Escape
    /// undo the last thing that took over the screen (dismiss a popup if one is up, else leave the current page,
    /// else nothing). Neither ever commits a form.
    /// </summary>
    IReadOnlyList<InputPrompt> Prompts => ButtonLabels.DefaultFor(Kind);

    /// <summary>
    /// True when the surface reads the pad's buttons itself, so they must not also move focus. The login
    /// passcode prompt is the case.
    /// </summary>
    bool ReadsPad => false;

    /// <summary>This scope now owns the pad. Raised on push, and again when a scope above it is popped.</summary>
    void OnActivated();

    /// <summary>
    /// This scope no longer owns the pad. Raised when something is pushed over it, and when it is popped. A
    /// Session scope stops forwarding here and releases whatever is held.
    /// </summary>
    void OnDeactivated();
}

/// <summary>
/// Decides who owns the controller, as a stack. Push and pop are edges raised by whoever changed the state,
/// not a condition polled by an observer, so a modal pushed over a session takes the pad from it.
/// </summary>
public sealed class InputScopeStack
{
    private readonly List<IInputScope> _scopes = [];

    /// <summary>Whoever owns the pad right now, or null when nothing has claimed it.</summary>
    public IInputScope? Top => Volatile.Read(ref _top);

    // The top, published whole after every change. Push and Pop run on the UI thread, but Top is read from the
    // pad's input threads too, which must not index the list.
    private IInputScope? _top;

    /// <summary>How many claims are outstanding. Exposed for assertions and diagnostics.</summary>
    public int Count => _scopes.Count;

    /// <summary>Raised after any change, with the new top, so a hint bar can redraw once per edge.</summary>
    public event Action<IInputScope?>? TopChanged;

    /// <summary>
    /// Claim the pad. The previous top is deactivated first, so two scopes never both believe they own it.
    /// </summary>
    public void Push(IInputScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (_scopes.Contains(scope))
        {
            throw new InvalidOperationException(
                "That scope is already on the stack. Pushing twice would make the matching pop ambiguous, and "
                + "a surface that pushes twice has a lifecycle bug worth failing on rather than absorbing.");
        }

        IInputScope? previous = Top;
        _scopes.Add(scope);
        Volatile.Write(ref _top, scope);

        previous?.OnDeactivated();
        scope.OnActivated();
        TopChanged?.Invoke(scope);
    }

    /// <summary>
    /// Release a claim. Takes the scope and tolerates it not being on top: teardown order is not guaranteed (a
    /// dialog can outlive the page that opened it), and a blind pop would remove the wrong claim.
    /// </summary>
    /// <returns>True if the scope was on the stack.</returns>
    public bool Pop(IInputScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        int index = _scopes.LastIndexOf(scope);
        if (index < 0)
        {
            return false;
        }

        bool wasTop = index == _scopes.Count - 1;
        _scopes.RemoveAt(index);
        Volatile.Write(ref _top, _scopes.Count > 0 ? _scopes[^1] : null);

        if (!wasTop)
        {
            // Removed from underneath: the top never stopped owning the pad, so no edges fire.
            return true;
        }

        scope.OnDeactivated();
        Top?.OnActivated();
        TopChanged?.Invoke(Top);
        return true;
    }

    /// <summary>True when the top scope is of this kind.</summary>
    public bool IsActive(InputScopeKind kind) => Top?.Kind == kind;
}
