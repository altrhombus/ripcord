using Ripcord.Core.Input;
using Ripcord.Core.Reactive;
using Ripcord.Core.Threading;

namespace Ripcord.Input;

/// <summary>
/// One frame stream out of a gamepad and a keyboard, with the gamepad remap applied. Each frame is absolute
/// state, so the latest of each source is kept and merged on every change.
///
/// <para>
/// Keyboard events arrive from the UI thread and pad frames from a device thread; the held state and the last
/// pad frame are guarded by the gate. Frames are published outside it, so a blocking subscriber cannot stall
/// the key handler.
/// </para>
/// </summary>
public sealed class MergedInputSource : IObservable<ControllerStateFrame>, IDisposable
{
    private readonly SimpleObservable<ControllerStateFrame> _frames = new();
    private readonly KeyboardInputTranslator _keyboard;
    private readonly IDisposable? _padSubscription;
    // A SpinGate, not a lock: the UI thread enters it, and a contended lock there makes XAML fail fast.
    private readonly SpinGate _gate = new();

    private ControllerStateFrame _lastPad;
    private bool _havePad;

    // Buttons asserted by on-screen controls. A mask held across frames, not a pulse: a tap and a hold mean
    // different things to the console (holding PS opens the power menu).
    private ControllerButtons _virtualButtons;
    private InputBindings _bindings;

    /// <param name="pad">The gamepad frame stream, or null when only a keyboard is available.</param>
    /// <param name="bindings">Key map and gamepad remap; may be replaced later via <see cref="Bindings"/>.</param>
    public MergedInputSource(IObservable<ControllerStateFrame>? pad, InputBindings bindings)
    {
        _bindings = bindings;
        _keyboard = new KeyboardInputTranslator(bindings);
        _padSubscription = pad?.Subscribe(new AnonymousObserver<ControllerStateFrame>(OnPadFrame));
    }

    public InputBindings Bindings
    {
        get { using (_gate.Enter()) return _bindings; }
        set
        {
            using (_gate.Enter())
            {
                _bindings = value;
                _keyboard.Bindings = value;
            }
        }
    }

    public IDisposable Subscribe(IObserver<ControllerStateFrame> observer) => _frames.Subscribe(observer);

    /// <summary>
    /// Assert or release a button from an on-screen control, for buttons a pad cannot send (an Xbox pad has no
    /// PS button). The button stays held until released.
    /// </summary>
    public void SetVirtualButton(ControllerButtons button, bool pressed)
    {
        ControllerStateFrame frame;
        using (_gate.Enter())
        {
            ControllerButtons updated = pressed ? _virtualButtons | button : _virtualButtons & ~button;
            if (updated == _virtualButtons)
            {
                return;
            }

            _virtualButtons = updated;
            frame = Compose();
        }

        _frames.Publish(frame);
    }

    /// <summary>Release every on-screen button. Used when the controls are dismissed mid-press.</summary>
    public void ReleaseVirtualButtons()
    {
        ControllerStateFrame frame;
        using (_gate.Enter())
        {
            if (_virtualButtons == ControllerButtons.None)
            {
                return;
            }

            _virtualButtons = ControllerButtons.None;
            frame = Compose();
        }

        _frames.Publish(frame);
    }

    /// <summary>Feed a key press. Returns true if it was bound and consumed, so the caller can mark the event handled.</summary>
    public bool KeyDown(int virtualKey)
    {
        bool changed;
        bool bound;
        ControllerStateFrame frame;
        using (_gate.Enter())
        {
            if (!_bindings.KeyboardEnabled)
            {
                return false;
            }

            // Read under the lock: Bindings can be replaced from the settings page while keys are being pressed.
            bound = _bindings.Keyboard.ContainsKey(virtualKey);
            changed = _keyboard.KeyDown(virtualKey);
            frame = Compose();
        }

        if (changed)
        {
            _frames.Publish(frame);
        }

        // Report consumption even for a repeat, so auto-repeat of a bound key is not also handled as a shortcut.
        return bound;
    }

    /// <summary>Feed a key release.</summary>
    public bool KeyUp(int virtualKey)
    {
        bool changed;
        ControllerStateFrame frame;
        using (_gate.Enter())
        {
            changed = _keyboard.KeyUp(virtualKey);
            frame = Compose();
        }

        if (changed)
        {
            _frames.Publish(frame);
        }

        return changed;
    }

    /// <summary>
    /// Release every key. Must be called on focus loss: the OS stops delivering key-up to a deactivated window,
    /// so a held key would otherwise stay held.
    /// </summary>
    public void ReleaseAllKeys()
    {
        ControllerStateFrame frame;
        using (_gate.Enter())
        {
            _keyboard.Clear();
            frame = Compose();
        }

        _frames.Publish(frame);
    }

    private void OnPadFrame(ControllerStateFrame frame)
    {
        ControllerStateFrame composed;
        using (_gate.Enter())
        {
            _lastPad = ControllerInputMerger.ApplyRemap(frame, _bindings.GamepadRemap);
            _havePad = true;
            composed = Compose();
        }

        _frames.Publish(composed);
    }

    /// <summary>Caller must hold the lock.</summary>
    private ControllerStateFrame Compose()
    {
        ControllerStateFrame keys = _keyboard.ToFrame(DateTime.UtcNow.Ticks);
        ControllerStateFrame merged = _havePad ? ControllerInputMerger.Merge(_lastPad, keys) : keys;

        // On-screen buttons are added to whatever the pad and keyboard are doing.
        return ControllerInputMerger.WithVirtualButtons(merged, _virtualButtons);
    }

    public void Dispose() => _padSubscription?.Dispose();
}
