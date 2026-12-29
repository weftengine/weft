using System;
using System.Collections.Generic;
using System.Diagnostics;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Platform;
using Sdl = Weft.Native.Sdl;

namespace Weft.UI;

/// <summary>
/// Feeds the UI from SDL: the pointer, buttons, wheel, keys, typed text and gamepad menu navigation of one window, as <see cref="PlatformHost"/> pumps them. Every event goes to the UI, which uses what
/// lands on its elements; <see cref="UiSystem.WantsMouse"/>, <see cref="UiSystem.WantsKeyboard"/> and <see cref="UiSystem.WantsNavigation"/> tell the game whether it should leave an event alone.
/// Call <see cref="Update"/> once a frame (it also runs gamepad direction repeats and right-stick scrolling). Gamepads are opened by the host's input devices, not here.
/// </summary>
public sealed unsafe class UiInput : IDisposable
{
    private const float AxisMax = 32767f;
    private const float StickPressAt = 0.5f;
    private const float StickReleaseAt = 0.4f;
    private const float ScrollDeadZone = 0.2f;
    private const float ScrollPixelsPerSecond = 1200f;
    private const double RepeatDelaySeconds = 0.4;
    private const double RepeatIntervalSeconds = 0.1;

    private sealed class PadState
    {
        public readonly HashSet<Sdl.GamepadButton> Buttons = [];
        public float LeftX;
        public float LeftY;
        public float RightX;
        public float RightY;
        public UiNavigation? StickDirection;
        public bool RightStickSuppressed;
    }

    private readonly UiSystem _ui;
    private readonly uint _windowId;
    private readonly Sdl.Cursor*[] _cursors = new Sdl.Cursor*[(int)Sdl.SystemCursor.Count];
    private readonly Dictionary<uint, PadState> _pads = [];
    private readonly HashSet<Sdl.Scancode> _suspendedKeys = [];
    private readonly HashSet<byte> _suspendedButtons = [];
    private float _pixelScale = 1f;
    private bool _textInput;
    private bool _swallowedEscape;
    private UiNavigation? _heldDirection;
    private uint _heldPadId;
    private bool _heldFromStick;
    private double _nextRepeatTime;
    private double _lastUpdateTime;
    private bool _hasUpdateTime;

    internal Func<double> Clock { get; set; } = static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <param name="windowId">The window whose events count; 0 takes them from any window (headless use, tests).</param>
    public UiInput(UiSystem ui, uint windowId)
    {
        _ui = ui;
        _windowId = windowId;
        PlatformHost.RawEvent += OnEvent;
    }

    /// <summary>False leaves the pointer to the host (an editor that shows the game in a panel feeds the pointer itself, in the panel's coordinates): mouse events are ignored.</summary>
    public bool PointerEnabled { get; set; } = true;

    /// <summary>Asked when a key or typed text arrives: false ignores it (the editor's viewport does not have the keyboard). Null always takes it.</summary>
    public Func<bool>? KeyboardEnabled { get; set; }

    /// <summary>Asked when a press, a turn of the wheel or typed text arrives: true ignores it while the host waits for a raw input (rebinding a control). The release of what was pressed meanwhile is ignored too.</summary>
    public Func<bool>? Suspended { get; set; }

    private bool IsSuspended => Suspended?.Invoke() ?? false;

    private bool Mine(uint windowId) => _windowId == 0 || windowId == _windowId;

    private PadState PadOf(uint which)
    {
        if (!_pads.TryGetValue(which, out PadState? pad))
        {
            pad = new PadState();
            _pads[which] = pad;
        }

        return pad;
    }

    private void ClearHeldDirection()
    {
        _heldDirection = null;
        _heldPadId = 0;
        _heldFromStick = false;
    }

    private void StartDirection(uint which, UiNavigation direction, bool fromStick)
    {
        _ui.Navigate(direction);
        if (_ui.WantsNavigation)
        {
            _heldDirection = direction;
            _heldPadId = which;
            _heldFromStick = fromStick;
            _nextRepeatTime = Clock() + RepeatDelaySeconds;
        }
        else
        {
            ClearHeldDirection();
        }
    }

    private void StopDirection(uint which, UiNavigation direction, bool fromStick)
    {
        if (_heldDirection == direction && _heldPadId == which && _heldFromStick == fromStick)
        {
            ClearHeldDirection();
        }
    }

    private static UiNavigation? MapPadButton(Sdl.GamepadButton button) => button switch
    {
        Sdl.GamepadButton.DpadUp => UiNavigation.Up,
        Sdl.GamepadButton.DpadDown => UiNavigation.Down,
        Sdl.GamepadButton.DpadLeft => UiNavigation.Left,
        Sdl.GamepadButton.DpadRight => UiNavigation.Right,
        Sdl.GamepadButton.South => UiNavigation.Accept,
        Sdl.GamepadButton.East => UiNavigation.Cancel,
        Sdl.GamepadButton.LeftShoulder => UiNavigation.PreviousPage,
        Sdl.GamepadButton.RightShoulder => UiNavigation.NextPage,
        _ => null,
    };

    private static bool IsDirection(UiNavigation action) => action is UiNavigation.Up or UiNavigation.Down or UiNavigation.Left or UiNavigation.Right;

    private static UiNavigation? StickDirectionOf(float x, float y, UiNavigation? current)
    {
        float ax = MathF.Abs(x);
        float ay = MathF.Abs(y);
        float largest = MathF.Max(ax, ay);
        float currentValue = current switch
        {
            UiNavigation.Left => -x,
            UiNavigation.Right => x,
            UiNavigation.Up => -y,
            UiNavigation.Down => y,
            _ => 0f,
        };

        if (largest > StickPressAt)
        {
            if (ax > ay)
            {
                return x > 0f ? UiNavigation.Right : UiNavigation.Left;
            }

            if (ay > ax)
            {
                return y > 0f ? UiNavigation.Down : UiNavigation.Up;
            }

            if (currentValue > StickPressAt)
            {
                return current;
            }

            return y > 0f ? UiNavigation.Down : UiNavigation.Up;
        }

        if (current is not null && currentValue >= StickReleaseAt)
        {
            return current;
        }

        return null;
    }

    private static float RescaleScrollAxis(float value)
    {
        float abs = MathF.Abs(value);
        if (abs <= ScrollDeadZone)
        {
            return 0f;
        }

        float scaled = Math.Min(1f, (abs - ScrollDeadZone) / (1f - ScrollDeadZone));
        return MathF.CopySign(scaled, value);
    }

    private void OnEvent(in Sdl.Event e)
    {
        var type = (Sdl.EventType)e.Type;
        switch (type)
        {
            case Sdl.EventType.MouseMotion when PointerEnabled && Mine(e.Motion.WindowID):
                _ui.MouseMove(Pixels(e.Motion.X), Pixels(e.Motion.Y), Modifiers());
                break;
            case Sdl.EventType.MouseButtonDown or Sdl.EventType.MouseButtonUp when PointerEnabled && Mine(e.Button.WindowID):
                int button = MapButton(e.Button.Button);
                if (type == Sdl.EventType.MouseButtonDown ? IsSuspended && _suspendedButtons.Add(e.Button.Button) : _suspendedButtons.Remove(e.Button.Button))
                {
                    break;
                }

                if (button >= 0)
                {
                    _ui.MouseMove(Pixels(e.Button.X), Pixels(e.Button.Y), Modifiers());
                    _ui.MouseButton(button, type == Sdl.EventType.MouseButtonDown, Modifiers());
                }

                break;
            case Sdl.EventType.MouseWheel when PointerEnabled && !IsSuspended && Mine(e.Wheel.WindowID):
                _ui.MouseWheel(e.Wheel.X, -e.Wheel.Y, Modifiers()); // SDL's y is up, RmlUi's is down
                break;
            case Sdl.EventType.KeyDown when Mine(e.Key.WindowID):
                if (IsSuspended)
                {
                    if (!e.Key.Repeat)
                    {
                        _suspendedKeys.Add(e.Key.Scancode);
                    }

                    break;
                }

                if (!KeyboardTaken())
                {
                    break;
                }

                if (e.Key.Scancode == Sdl.Scancode.Escape)
                {
                    if (!e.Key.Repeat && _ui.HasModalDocument)
                    {
                        _swallowedEscape = true;
                        _ui.Navigate(UiNavigation.Cancel);
                        break;
                    }

                    if (_swallowedEscape)
                    {
                        break;
                    }
                }

                ArKey downKey = MapKey(e.Key.Scancode);
                if (downKey != ArKey.Unknown)
                {
                    _ui.Key(downKey, down: true, Modifiers());
                }

                break;
            case Sdl.EventType.KeyUp when Mine(e.Key.WindowID):
                if (_suspendedKeys.Remove(e.Key.Scancode))
                {
                    break;
                }

                if (e.Key.Scancode == Sdl.Scancode.Escape && _swallowedEscape)
                {
                    _swallowedEscape = false;
                    break;
                }

                if (IsSuspended || !KeyboardTaken())
                {
                    break;
                }

                ArKey upKey = MapKey(e.Key.Scancode);
                if (upKey != ArKey.Unknown)
                {
                    _ui.Key(upKey, down: false, Modifiers());
                }

                break;
            case Sdl.EventType.TextInput when !IsSuspended && KeyboardTaken() && Mine(e.Text.WindowID):
                if (Utf8.FromPointer(e.Text.Text) is { Length: > 0 } text)
                {
                    _ui.Text(text);
                }

                break;
            case Sdl.EventType.GamepadButtonDown:
            {
                var padButton = (Sdl.GamepadButton)e.Gbutton.Button;
                PadState pad = PadOf(e.Gbutton.Which);
                if (!pad.Buttons.Add(padButton))
                {
                    break;
                }

                _ui.UsesButtons(); // a menu that this press opens shows where the focus is

                if (IsSuspended || !_ui.WantsNavigation)
                {
                    break;
                }

                if (MapPadButton(padButton) is { } action)
                {
                    if (IsDirection(action))
                    {
                        StartDirection(e.Gbutton.Which, action, fromStick: false);
                    }
                    else
                    {
                        _ui.Navigate(action);
                    }
                }

                break;
            }
            case Sdl.EventType.GamepadButtonUp:
            {
                var padButton = (Sdl.GamepadButton)e.Gbutton.Button;
                if (_pads.TryGetValue(e.Gbutton.Which, out PadState? pad))
                {
                    pad.Buttons.Remove(padButton);
                }

                if (MapPadButton(padButton) is { } action && IsDirection(action))
                {
                    StopDirection(e.Gbutton.Which, action, fromStick: false);
                }

                break;
            }
            case Sdl.EventType.GamepadAxisMotion:
            {
                PadState pad = PadOf(e.Gaxis.Which);
                float value = Math.Clamp(e.Gaxis.Value / AxisMax, -1f, 1f);
                var axis = (Sdl.GamepadAxis)e.Gaxis.Axis;
                switch (axis)
                {
                    case Sdl.GamepadAxis.Leftx:
                    case Sdl.GamepadAxis.Lefty:
                    {
                        if (axis == Sdl.GamepadAxis.Leftx)
                        {
                            pad.LeftX = value;
                        }
                        else
                        {
                            pad.LeftY = value;
                        }

                        UiNavigation? previous = pad.StickDirection;
                        UiNavigation? next = StickDirectionOf(pad.LeftX, pad.LeftY, previous);
                        pad.StickDirection = next;
                        if (next == previous)
                        {
                            break;
                        }

                        if (previous is { } oldDir)
                        {
                            StopDirection(e.Gaxis.Which, oldDir, fromStick: true);
                        }

                        if (next is { } newDir && !IsSuspended && _ui.WantsNavigation)
                        {
                            StartDirection(e.Gaxis.Which, newDir, fromStick: true);
                        }

                        break;
                    }
                    case Sdl.GamepadAxis.Rightx:
                    case Sdl.GamepadAxis.Righty:
                    {
                        if (axis == Sdl.GamepadAxis.Rightx)
                        {
                            pad.RightX = value;
                        }
                        else
                        {
                            pad.RightY = value;
                        }

                        bool inDeadZone = RescaleScrollAxis(pad.RightX) == 0f && RescaleScrollAxis(pad.RightY) == 0f;
                        if (inDeadZone)
                        {
                            pad.RightStickSuppressed = false;
                        }
                        else if (IsSuspended || !_ui.WantsNavigation)
                        {
                            pad.RightStickSuppressed = true;
                        }

                        break;
                    }
                }

                break;
            }
            case Sdl.EventType.GamepadRemoved:
                _pads.Remove(e.Gdevice.Which);
                if (_heldDirection is not null && _heldPadId == e.Gdevice.Which)
                {
                    ClearHeldDirection();
                }

                break;
            case Sdl.EventType.WindowFocusLost:
                _pads.Clear();
                ClearHeldDirection();
                _swallowedEscape = false;
                _suspendedKeys.Clear();
                _suspendedButtons.Clear();
                break;
            case Sdl.EventType.WindowMouseLeave when Mine(e.Window.WindowID):
                _ui.MouseLeave();
                break;
        }
    }

    private bool KeyboardTaken() => KeyboardEnabled?.Invoke() ?? true;

    private int Pixels(float point) => (int)MathF.Round(point * _pixelScale);

    /// <summary>SDL's buttons are left 1, middle 2, right 3; RmlUi's are left 0, right 1, middle 2.</summary>
    internal static int MapButton(byte sdlButton) => sdlButton switch { 1 => 0, 3 => 1, 2 => 2, _ => -1 };

    /// <summary>RmlUi's key modifiers from SDL's current ones.</summary>
    internal static int Modifiers()
    {
        ushort state = Sdl.SDL.GetModState();
        int result = 0;
        result |= (state & 0x00C0) != 0 ? (int)ArKeyModifier.Ctrl : 0;
        result |= (state & 0x0003) != 0 ? (int)ArKeyModifier.Shift : 0;
        result |= (state & 0x0300) != 0 ? (int)ArKeyModifier.Alt : 0;
        result |= (state & 0x0C00) != 0 ? (int)ArKeyModifier.Meta : 0;
        result |= (state & 0x2000) != 0 ? (int)ArKeyModifier.Capslock : 0;
        result |= (state & 0x1000) != 0 ? (int)ArKeyModifier.Numlock : 0;
        return result;
    }

    /// <summary>
    /// Once a frame, after the events were pumped: runs held gamepad direction repeats and right-stick scrolling, then (with a <paramref name="window"/>) sizes the pointer to the window's pixels, starts and stops SDL's text input as a text field takes the focus, and, with
    /// <paramref name="applyCursor"/>, sets the OS cursor to the one the UI wants while the pointer is over it.
    /// </summary>
    public void Update(Window? window, bool applyCursor = true)
    {
        UpdateNavigation();
        if (window is null)
        {
            return;
        }

        _pixelScale = window.PixelDensity;
        bool wantsText = _ui.WantsKeyboard;
        if (wantsText != _textInput)
        {
            _textInput = wantsText;
            if (wantsText)
            {
                Sdl.SDL.StartTextInput(window.NativeHandle);
            }
            else
            {
                Sdl.SDL.StopTextInput(window.NativeHandle);
            }
        }

        if (applyCursor && _ui.WantsMouse)
        {
            Sdl.SystemCursor wanted = CursorFor(_ui.Cursor);
            int index = (int)wanted;
            _cursors[index] = _cursors[index] != null ? _cursors[index] : Sdl.SDL.CreateSystemCursor(wanted);
            Sdl.SDL.SetCursor(_cursors[index]);
        }
    }

    private void UpdateNavigation()
    {
        double now = Clock();
        double dt = _hasUpdateTime ? Math.Clamp(now - _lastUpdateTime, 0.0, 0.25) : 0.0;
        _lastUpdateTime = now;
        _hasUpdateTime = true;

        if (!_ui.WantsNavigation || IsSuspended)
        {
            ClearHeldDirection();
            foreach (PadState pad in _pads.Values)
            {
                if (RescaleScrollAxis(pad.RightX) != 0f || RescaleScrollAxis(pad.RightY) != 0f)
                {
                    pad.RightStickSuppressed = true;
                }
            }

            return;
        }

        if (_heldDirection is { } direction && now >= _nextRepeatTime)
        {
            _nextRepeatTime = now + RepeatIntervalSeconds;
            _ui.Navigate(direction);
            if (!_ui.WantsNavigation)
            {
                ClearHeldDirection();
                return;
            }
        }

        if (dt <= 0.0)
        {
            return;
        }

        float scrollX = 0f;
        float scrollY = 0f;
        foreach (PadState pad in _pads.Values)
        {
            if (pad.RightStickSuppressed)
            {
                continue;
            }

            float rx = RescaleScrollAxis(pad.RightX);
            float ry = RescaleScrollAxis(pad.RightY);
            if (MathF.Abs(rx) > MathF.Abs(scrollX))
            {
                scrollX = rx;
            }

            if (MathF.Abs(ry) > MathF.Abs(scrollY))
            {
                scrollY = ry;
            }
        }

        if (scrollX != 0f || scrollY != 0f)
        {
            float speed = ScrollPixelsPerSecond * _ui.Density * (float)dt;
            _ui.ScrollFocused(scrollX * speed, scrollY * speed);
        }
    }

    /// <summary>The SDL cursor for a CSS cursor name as RmlUi reports it.</summary>
    internal static Sdl.SystemCursor CursorFor(string name) => name switch
    {
        "pointer" => Sdl.SystemCursor.Pointer,
        "text" => Sdl.SystemCursor.Text,
        "move" => Sdl.SystemCursor.Move,
        "wait" => Sdl.SystemCursor.Wait,
        "progress" => Sdl.SystemCursor.Progress,
        "ew-resize" or "col-resize" => Sdl.SystemCursor.EwResize,
        "ns-resize" or "row-resize" => Sdl.SystemCursor.NsResize,
        "nesw-resize" => Sdl.SystemCursor.NeswResize,
        "nwse-resize" => Sdl.SystemCursor.NwseResize,
        "unavailable" or "not-allowed" => Sdl.SystemCursor.NotAllowed,
        "crosshair" => Sdl.SystemCursor.Crosshair,
        _ => Sdl.SystemCursor.Default,
    };

    /// <summary>The RmlUi key for an SDL scancode (USB HID usage numbers), or <see cref="ArKey.Unknown"/>.</summary>
    internal static ArKey MapKey(Sdl.Scancode scancode)
    {
        int code = (int)scancode;
        switch (code)
        {
            case >= 4 and <= 29:
                return ArKey.A + (uint)(code - 4);          // A..Z
            case >= 30 and <= 38:
                return ArKey._1 + (uint)(code - 30);        // 1..9
            case 39:
                return ArKey._0;
            case >= 58 and <= 69:
                return ArKey.F1 + (uint)(code - 58);        // F1..F12
            case >= 104 and <= 115:
                return ArKey.F13 + (uint)(code - 104);      // F13..F24
            case >= 89 and <= 97:
                return ArKey.Numpad1 + (uint)(code - 89);   // keypad 1..9
        }

        return scancode switch
        {
            Sdl.Scancode.Return => ArKey.Return,
            Sdl.Scancode.Escape => ArKey.Escape,
            Sdl.Scancode.Backspace => ArKey.Back,
            Sdl.Scancode.Tab => ArKey.Tab,
            Sdl.Scancode.Space => ArKey.Space,
            Sdl.Scancode.Minus => ArKey.OemMinus,
            Sdl.Scancode.Equals => ArKey.OemPlus,
            Sdl.Scancode.Leftbracket => ArKey.Oem4,
            Sdl.Scancode.Rightbracket => ArKey.Oem6,
            Sdl.Scancode.Backslash => ArKey.Oem5,
            Sdl.Scancode.Semicolon => ArKey.Oem1,
            Sdl.Scancode.Apostrophe => ArKey.Oem7,
            Sdl.Scancode.Grave => ArKey.Oem3,
            Sdl.Scancode.Comma => ArKey.OemComma,
            Sdl.Scancode.Period => ArKey.OemPeriod,
            Sdl.Scancode.Slash => ArKey.Oem2,
            Sdl.Scancode.Capslock => ArKey.Capital,
            Sdl.Scancode.Scrolllock => ArKey.Scroll,
            Sdl.Scancode.Pause => ArKey.Pause,
            Sdl.Scancode.Insert => ArKey.Insert,
            Sdl.Scancode.Home => ArKey.Home,
            Sdl.Scancode.Pageup => ArKey.Prior,
            Sdl.Scancode.Delete => ArKey.Delete,
            Sdl.Scancode.End => ArKey.End,
            Sdl.Scancode.Pagedown => ArKey.Next,
            Sdl.Scancode.Right => ArKey.Right,
            Sdl.Scancode.Left => ArKey.Left,
            Sdl.Scancode.Down => ArKey.Down,
            Sdl.Scancode.Up => ArKey.Up,
            Sdl.Scancode.Numlockclear => ArKey.Numlock,
            Sdl.Scancode.KpDivide => ArKey.Divide,
            Sdl.Scancode.KpMultiply => ArKey.Multiply,
            Sdl.Scancode.KpMinus => ArKey.Subtract,
            Sdl.Scancode.KpPlus => ArKey.Add,
            Sdl.Scancode.KpEnter => ArKey.Numpadenter,
            Sdl.Scancode.Kp0 => ArKey.Numpad0,
            Sdl.Scancode.KpPeriod => ArKey.Decimal,
            Sdl.Scancode.Lctrl => ArKey.Lcontrol,
            Sdl.Scancode.Lshift => ArKey.Lshift,
            Sdl.Scancode.Lalt => ArKey.Lmenu,
            Sdl.Scancode.Lgui => ArKey.Lmeta,
            Sdl.Scancode.Rctrl => ArKey.Rcontrol,
            Sdl.Scancode.Rshift => ArKey.Rshift,
            Sdl.Scancode.Ralt => ArKey.Rmenu,
            Sdl.Scancode.Rgui => ArKey.Rmeta,
            _ => ArKey.Unknown,
        };
    }

    public void Dispose()
    {
        PlatformHost.RawEvent -= OnEvent;
        foreach (Sdl.Cursor* cursor in _cursors)
        {
            if (cursor != null)
            {
                Sdl.SDL.DestroyCursor(cursor);
            }
        }
    }
}
