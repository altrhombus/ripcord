namespace Ripcord.Core.Input;

/// <summary>
/// Turns held keys into a <see cref="ControllerStateFrame"/>. A pure state machine over which keys are down:
/// each frame derives from the held set, not from event deltas, so a missed key-up cannot leave a stick stuck.
/// Call <see cref="Clear"/> on focus loss.
/// </summary>
public sealed class KeyboardInputTranslator
{
    private readonly HashSet<int> _held = [];
    private InputBindings _bindings;

    public KeyboardInputTranslator(InputBindings? bindings = null)
        => _bindings = bindings ?? new InputBindings();

    /// <summary>Whether any bound key is currently held.</summary>
    public bool HasInput { get; private set; }

    public InputBindings Bindings
    {
        get => _bindings;
        set
        {
            _bindings = value;
            // Re-derive: a key held while its binding changed would otherwise keep driving its old action.
            HasInput = _held.Any(k => _bindings.Keyboard.ContainsKey(k));
        }
    }

    /// <summary>Records a key as held. Returns true if this changed anything.</summary>
    public bool KeyDown(int key)
    {
        if (!_bindings.Keyboard.ContainsKey(key))
        {
            return false;
        }

        bool changed = _held.Add(key);
        if (changed)
        {
            HasInput = true;
        }

        return changed;
    }

    /// <summary>Records a key as released. Returns true if this changed anything.</summary>
    public bool KeyUp(int key)
    {
        bool changed = _held.Remove(key);
        if (changed)
        {
            HasInput = _held.Count > 0;
        }

        return changed;
    }

    /// <summary>
    /// Releases everything. Call on focus loss: the OS stops delivering key-up once the window is deactivated, so
    /// a key held at that moment would otherwise stay held.
    /// </summary>
    public void Clear()
    {
        _held.Clear();
        HasInput = false;
    }

    /// <summary>Build the frame for the current held set.</summary>
    public ControllerStateFrame ToFrame(long timestampTicks)
    {
        ControllerButtons buttons = ControllerButtons.None;
        float leftX = 0, leftY = 0, rightX = 0, rightY = 0, leftTrigger = 0, rightTrigger = 0;

        foreach (int key in _held)
        {
            if (!_bindings.Keyboard.TryGetValue(key, out InputAction action))
            {
                continue;
            }

            switch (action)
            {
                // Opposing directions add, so holding left and right cancels to centre.
                case InputAction.LeftStickUp: leftY += 1f; break;
                case InputAction.LeftStickDown: leftY -= 1f; break;
                case InputAction.LeftStickLeft: leftX -= 1f; break;
                case InputAction.LeftStickRight: leftX += 1f; break;
                case InputAction.RightStickUp: rightY += 1f; break;
                case InputAction.RightStickDown: rightY -= 1f; break;
                case InputAction.RightStickLeft: rightX -= 1f; break;
                case InputAction.RightStickRight: rightX += 1f; break;
                case InputAction.LeftTrigger: leftTrigger = 1f; break;
                case InputAction.RightTrigger: rightTrigger = 1f; break;
                default: buttons |= action.ToButton(); break;
            }
        }

        // Normalise diagonals: two keys held give (1,1), magnitude 1.41. Scaling to the unit circle keeps a diagonal
        // no faster than a straight line.
        (leftX, leftY) = ClampToUnitCircle(leftX, leftY);
        (rightX, rightY) = ClampToUnitCircle(rightX, rightY);

        return new ControllerStateFrame(
            timestampTicks,
            buttons,
            leftX,
            leftY,
            rightX,
            rightY,
            leftTrigger,
            rightTrigger,
            Gyro: null,
            Accel: null,
            Touchpad: null);
    }

    private static (float X, float Y) ClampToUnitCircle(float x, float y)
    {
        float magnitude = MathF.Sqrt((x * x) + (y * y));
        return magnitude > 1f ? (x / magnitude, y / magnitude) : (x, y);
    }
}
