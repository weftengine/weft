using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.Sdl;
using Weft.Platform;

namespace Weft.Input;

/// <summary>
/// Feeds an <see cref="InputActionRouter"/> from SDL's keyboard, mouse, gamepad and joystick events (through <see cref="PlatformHost.RawEvent"/>, so create it after
/// <see cref="PlatformHost.Initialize"/>). Controllers are opened when they are plugged in, or at once when they already are, and closed when they are removed;
/// unmapped devices as well as wheels, flight sticks and throttles are opened as joysticks, and every other mapped device as a gamepad (never both).
/// Their inputs are let go and their rumble is stopped when the window loses focus or when this object is disposed.
/// While a text field, a panel or a modal menu has the keyboard, the mouse or the gamepads (<see cref="KeyboardCaptured"/>, <see cref="MouseCaptured"/>, <see cref="GamepadCaptured"/>),
/// new presses and mouse motion are not routed and axes may only return toward rest (crossing rest routes 0); releases always are, so nothing stays down or pushed.
/// While <see cref="InputActionRouter.IsListening"/> is true (starting with the event after <see cref="InputActionRouter.Listen"/>), captured inputs still reach the router so rebinding works inside menus.
/// </summary>
public sealed unsafe class InputDevices : IDisposable
{
    private const string LogCategory = "Input";
    private const float AxisMax = 32767f;
    private const int EndRestThreshold = 32767 * 3 / 4;

    private enum AxisMode : byte
    {
        Unknown,
        Centered,
        RestLow,
        RestHigh,
    }

    private sealed class GamepadBackend(Gamepad* handle, bool canRumble) : IControllerBackend
    {
        public bool CanRumble { get; } = canRumble;

        public bool Rumble(ushort low, ushort high, uint durationMs) => SDL.RumbleGamepad(handle, low, high, durationMs);

        public bool RumbleTriggers(ushort left, ushort right, uint durationMs) => SDL.RumbleGamepadTriggers(handle, left, right, durationMs);
    }

    private sealed class JoystickBackend(Joystick* handle, bool canRumble) : IControllerBackend
    {
        public bool CanRumble { get; } = canRumble;

        public bool Rumble(ushort low, ushort high, uint durationMs) => SDL.RumbleJoystick(handle, low, high, durationMs);

        public bool RumbleTriggers(ushort left, ushort right, uint durationMs) => SDL.RumbleJoystickTriggers(handle, left, right, durationMs);
    }

    private sealed class OpenDeviceEntry(nint handle, bool isGamepad, InputController controller, InputActionRouter.DeviceState state, AxisMode[] axisModes, byte[] hatState, float[] lastAxes)
    {
        public nint Handle { get; } = handle;

        public bool IsGamepad { get; } = isGamepad;

        public InputController Controller { get; } = controller;

        public InputActionRouter.DeviceState State { get; } = state;

        public AxisMode[] AxisModes { get; } = axisModes;

        public byte[] HatState { get; } = hatState;

        public float[] LastAxes { get; } = lastAxes;

        public void StopRumble()
        {
            if (IsGamepad)
            {
                _ = SDL.RumbleGamepad((Gamepad*)Handle, 0, 0, 0);
                _ = SDL.RumbleGamepadTriggers((Gamepad*)Handle, 0, 0, 0);
            }
            else
            {
                _ = SDL.RumbleJoystick((Joystick*)Handle, 0, 0, 0);
                _ = SDL.RumbleJoystickTriggers((Joystick*)Handle, 0, 0, 0);
            }
        }

        public void Close()
        {
            if (IsGamepad)
            {
                SDL.CloseGamepad((Gamepad*)Handle);
            }
            else
            {
                SDL.CloseJoystick((Joystick*)Handle);
            }
        }
    }

    private static class StickNames
    {
        public static readonly string[] Buttons = BuildButtons();
        public static readonly string[] Axes = BuildAxes("");
        public static readonly string[] AxesPos = BuildAxes("+");
        public static readonly string[] AxesNeg = BuildAxes("-");
        public static readonly string[] Hats = BuildHats();

        private static string[] BuildButtons()
        {
            var names = new string[Binding.MaxStickButtons];
            for (int i = 0; i < names.Length; i++)
            {
                names[i] = string.Create(CultureInfo.InvariantCulture, $"Stick Button {i + 1}");
            }

            return names;
        }

        private static string[] BuildAxes(string suffix)
        {
            var names = new string[Binding.MaxStickAxes];
            for (int i = 0; i < names.Length; i++)
            {
                names[i] = string.Create(CultureInfo.InvariantCulture, $"Stick Axis {i + 1}{suffix}");
            }

            return names;
        }

        private static string[] BuildHats()
        {
            ReadOnlySpan<string> dirs = ["Up", "Down", "Left", "Right"];
            var names = new string[Binding.MaxStickHats * 4];
            for (int hat = 0; hat < Binding.MaxStickHats; hat++)
            {
                for (int dir = 0; dir < 4; dir++)
                {
                    names[(hat * 4) + dir] = string.Create(CultureInfo.InvariantCulture, $"Stick Hat {hat + 1} {dirs[dir]}");
                }
            }

            return names;
        }
    }

    private readonly InputActionRouter _router;
    private readonly HashSet<Scancode> _keys = [];
    private readonly HashSet<byte> _buttons = [];
    private readonly Dictionary<uint, OpenDeviceEntry> _entries = [];
    private readonly float[] _fallbackGamepadAxes = new float[(int)GamepadAxis.Count];

    public InputDevices(InputActionRouter router)
    {
        _router = router;
        PlatformHost.RawEvent += OnEvent;

        // SDL announces a device once, which may be long ago: the editor makes these at each Play.
        int count;
        uint* joysticks = SDL.GetJoysticks(&count);
        for (int i = 0; joysticks is not null && i < count; i++)
        {
            OpenDevice(joysticks[i]);
        }

        SDL.Free(joysticks);
    }

    /// <summary>The seconds since the program started, which is the clock of the router's times.</summary>
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>Asked when a key goes down: true while something else (a text box) is typing.</summary>
    public Func<bool>? KeyboardCaptured { get; set; }

    /// <summary>Asked when a mouse button goes down or the mouse moves: true while the pointer is over something else (a panel).</summary>
    public Func<bool>? MouseCaptured { get; set; }

    /// <summary>
    /// Asked when a mouse button goes down or the wheel turns, besides <see cref="MouseCaptured"/>: true while the pointer is on something that takes clicks and leaves the mouse's movement to the game
    /// (a panel in the world).
    /// </summary>
    public Func<bool>? MouseButtonsCaptured { get; set; }

    /// <summary>Asked when a gamepad or joystick button, hat or axis moves: true while something else (a modal menu) handles controllers.</summary>
    public Func<bool>? GamepadCaptured { get; set; }

    private bool ListeningActive => _router.IsListening && _router.ListenEvent != PlatformHost.EventSequence;

    private bool IsKeyboardCaptured => !ListeningActive && (KeyboardCaptured?.Invoke() ?? false);

    private bool IsMouseCaptured => !ListeningActive && (MouseCaptured?.Invoke() ?? false);

    private bool AreMouseButtonsCaptured => !ListeningActive && ((MouseCaptured?.Invoke() ?? false) || (MouseButtonsCaptured?.Invoke() ?? false));

    private bool IsGamepadCaptured => !ListeningActive && (GamepadCaptured?.Invoke() ?? false);

    private bool TryFilterAxis(ref float lastRouted, float value, out float routed)
    {
        if (!IsGamepadCaptured)
        {
            lastRouted = value;
            routed = value;
            return true;
        }

        if (lastRouted == 0f)
        {
            routed = 0f;
            return false;
        }

        if ((lastRouted > 0f && value <= 0f) || (lastRouted < 0f && value >= 0f))
        {
            lastRouted = 0f;
            routed = 0f;
            return true;
        }

        if (MathF.Abs(value) < MathF.Abs(lastRouted))
        {
            lastRouted = value;
            routed = value;
            return true;
        }

        routed = lastRouted;
        return false;
    }

    /// <summary>How many gamepads are open.</summary>
    public int GamepadCount => CountEntries(isGamepad: true);

    /// <summary>How many joysticks (wheels, flight sticks, throttles, pedals, unmapped controllers) are open.</summary>
    public int JoystickCount => CountEntries(isGamepad: false);

    /// <summary>How many controllers of any kind are open.</summary>
    public int ControllerCount => _entries.Count;

    private int CountEntries(bool isGamepad)
    {
        int total = 0;
        foreach (OpenDeviceEntry entry in _entries.Values)
        {
            if (entry.IsGamepad == isGamepad)
            {
                total++;
            }
        }

        return total;
    }

    private Modifiers Held()
    {
        Modifiers held = Modifiers.None;
        foreach (Scancode key in _keys)
        {
            held |= key switch
            {
                Scancode.Lctrl or Scancode.Rctrl => Modifiers.Ctrl,
                Scancode.Lshift or Scancode.Rshift => Modifiers.Shift,
                Scancode.Lalt or Scancode.Ralt => Modifiers.Alt,
                _ => Modifiers.None,
            };
        }

        return held;
    }

    private void OnEvent(in Event e)
    {
        double now = Now;
        switch ((EventType)e.Type)
        {
            case EventType.KeyDown when !e.Key.Repeat:
                OnKeyDown(e.Key.Scancode, now);
                break;
            case EventType.KeyUp:
                OnKeyUp(e.Key.Scancode, now);
                break;
            case EventType.MouseButtonDown when !AreMouseButtonsCaptured:
                if (MouseName(e.Button.Button) is { } down)
                {
                    _buttons.Add(e.Button.Button);
                    _router.Press(down, Held(), now);
                }

                break;
            case EventType.MouseButtonUp:
                if (_buttons.Remove(e.Button.Button) && MouseName(e.Button.Button) is { } up)
                {
                    _router.Release(up, now);
                }

                break;
            case EventType.MouseMotion when !IsMouseCaptured:
                _router.Axis("Mouse X", e.Motion.Xrel, now);
                _router.Axis("Mouse Y", e.Motion.Yrel, now);
                break;
            case EventType.MouseWheel when !AreMouseButtonsCaptured:
                string wheel = e.Wheel.IntegerY > 0 ? "Mouse Wheel Up" : "Mouse Wheel Down";
                for (int step = Math.Abs(e.Wheel.IntegerY); step > 0; step--) // whole steps: a touchpad or a fine wheel sends many events for one, and a fast turn has several in one event
                {
                    _router.Press(wheel, Held(), now); // a step of the wheel is a press and a release at once
                    _router.Release(wheel, now);
                }

                break;
            case EventType.JoystickAdded:
                OpenDevice(e.Jdevice.Which);
                break;
            case EventType.GamepadAdded:
                OpenDevice(e.Gdevice.Which);
                break;
            case EventType.JoystickRemoved:
                CloseDevice(e.Jdevice.Which, now);
                break;
            case EventType.GamepadRemoved:
                CloseDevice(e.Gdevice.Which, now);
                break;
            case EventType.GamepadButtonDown when !IsGamepadCaptured:
                if (PadButtonName((GamepadButton)e.Gbutton.Button) is { } pad)
                {
                    if (_entries.TryGetValue(e.Gbutton.Which, out OpenDeviceEntry? gpDown))
                    {
                        if (gpDown.IsGamepad)
                        {
                            _router.PressFrom(gpDown.State, pad, Modifiers.None, now);
                        }
                    }
                    else
                    {
                        _router.Press(pad, Modifiers.None, now);
                    }
                }

                break;
            case EventType.GamepadButtonUp:
                if (PadButtonName((GamepadButton)e.Gbutton.Button) is { } released)
                {
                    if (_entries.TryGetValue(e.Gbutton.Which, out OpenDeviceEntry? gpUp))
                    {
                        if (gpUp.IsGamepad)
                        {
                            _router.ReleaseFrom(gpUp.State, released, now);
                        }
                    }
                    else
                    {
                        _router.Release(released, now);
                    }
                }

                break;
            case EventType.GamepadAxisMotion:
                if (PadAxisName((GamepadAxis)e.Gaxis.Axis) is { } axis)
                {
                    int axisIndex = e.Gaxis.Axis;
                    float value = Math.Clamp(e.Gaxis.Value / AxisMax, -1f, 1f);
                    if (_entries.TryGetValue(e.Gaxis.Which, out OpenDeviceEntry? gpAxis))
                    {
                        if (gpAxis.IsGamepad && TryFilterAxis(ref gpAxis.LastAxes[axisIndex], value, out float routed))
                        {
                            _router.AxisFrom(gpAxis.State, axis, routed, now);
                        }
                    }
                    else if (axisIndex >= 0 && axisIndex < _fallbackGamepadAxes.Length && TryFilterAxis(ref _fallbackGamepadAxes[axisIndex], value, out float fallbackRouted))
                    {
                        _router.Axis(axis, fallbackRouted, now);
                    }
                }

                break;
            case EventType.JoystickButtonDown when !IsGamepadCaptured:
                if (_entries.TryGetValue(e.Jbutton.Which, out OpenDeviceEntry? jbDown) && !jbDown.IsGamepad && e.Jbutton.Button < Binding.MaxStickButtons)
                {
                    _router.PressFrom(jbDown.State, StickNames.Buttons[e.Jbutton.Button], Modifiers.None, now);
                }

                break;
            case EventType.JoystickButtonUp:
                if (_entries.TryGetValue(e.Jbutton.Which, out OpenDeviceEntry? jbUp) && !jbUp.IsGamepad && e.Jbutton.Button < Binding.MaxStickButtons)
                {
                    _router.ReleaseFrom(jbUp.State, StickNames.Buttons[e.Jbutton.Button], now);
                }

                break;
            case EventType.JoystickHatMotion:
                if (_entries.TryGetValue(e.Jhat.Which, out OpenDeviceEntry? jhat) && !jhat.IsGamepad && e.Jhat.Hat < Binding.MaxStickHats)
                {
                    OnJoystickHat(jhat, e.Jhat.Hat, e.Jhat.Value, now);
                }

                break;
            case EventType.JoystickAxisMotion:
                if (_entries.TryGetValue(e.Jaxis.Which, out OpenDeviceEntry? jaxis) && !jaxis.IsGamepad && e.Jaxis.Axis < Binding.MaxStickAxes)
                {
                    OnJoystickAxis(jaxis, e.Jaxis.Axis, e.Jaxis.Value, now);
                }

                break;
            case EventType.WindowFocusLost:
                _keys.Clear();
                _buttons.Clear();
                Array.Clear(_fallbackGamepadAxes);
                foreach (OpenDeviceEntry entry in _entries.Values)
                {
                    entry.StopRumble();
                    Array.Clear(entry.HatState);
                    Array.Clear(entry.LastAxes);
                }

                _router.ReleaseAll();
                break;
            case EventType.WindowFocusGained:
                // A lever stays where it was left, and SDL only tells of what moves.
                foreach (OpenDeviceEntry entry in _entries.Values)
                {
                    for (int i = 0; i < entry.AxisModes.Length; i++)
                    {
                        if (entry.AxisModes[i] != AxisMode.Unknown)
                        {
                            OnJoystickAxis(entry, i, SDL.GetJoystickAxis((Joystick*)entry.Handle, i), now);
                        }
                    }
                }

                break;
        }
    }

    private void OnJoystickAxis(OpenDeviceEntry entry, int axis, short raw, double now)
    {
        AxisMode mode = entry.AxisModes[axis];
        if (mode == AxisMode.Unknown)
        {
            short initial;
            if (SDL.GetJoystickAxisInitialState((Joystick*)entry.Handle, axis, &initial))
            {
                int init = initial;
                mode = init < -EndRestThreshold ? AxisMode.RestLow
                    : init > EndRestThreshold ? AxisMode.RestHigh
                    : AxisMode.Centered;
                entry.AxisModes[axis] = mode;
            }
            else
            {
                mode = AxisMode.Centered;
            }
        }

        switch (mode)
        {
            case AxisMode.RestLow:
            {
                float value = Math.Clamp((raw + 32768f) / 65535f, 0f, 1f);
                if (TryFilterAxis(ref entry.LastAxes[axis], value, out float routed))
                {
                    _router.SetAxisFrom(entry.State, StickNames.Axes[axis], routed, now);
                }

                break;
            }
            case AxisMode.RestHigh:
            {
                float value = Math.Clamp((32767f - raw) / 65535f, 0f, 1f);
                if (TryFilterAxis(ref entry.LastAxes[axis], value, out float routed))
                {
                    _router.SetAxisFrom(entry.State, StickNames.Axes[axis], routed, now);
                }

                break;
            }
            default:
            {
                float value = Math.Clamp(raw / AxisMax, -1f, 1f);
                if (TryFilterAxis(ref entry.LastAxes[axis], value, out float routed))
                {
                    _router.AxisFrom(entry.State, StickNames.AxesPos[axis], StickNames.AxesNeg[axis], routed, now);
                }

                break;
            }
        }
    }

    private void OnJoystickHat(OpenDeviceEntry entry, int hat, byte value, double now)
    {
        byte previous = entry.HatState[hat];
        entry.HatState[hat] = value;
        byte changed = (byte)(previous ^ value);
        if (changed == 0)
        {
            return;
        }

        int baseIndex = hat * 4;
        UpdateHatDirection(entry.State, changed, value, SDL.HatUp, StickNames.Hats[baseIndex], now);
        UpdateHatDirection(entry.State, changed, value, SDL.HatDown, StickNames.Hats[baseIndex + 1], now);
        UpdateHatDirection(entry.State, changed, value, SDL.HatLeft, StickNames.Hats[baseIndex + 2], now);
        UpdateHatDirection(entry.State, changed, value, SDL.HatRight, StickNames.Hats[baseIndex + 3], now);
    }

    private void UpdateHatDirection(InputActionRouter.DeviceState state, byte changed, byte current, int mask, string name, double now)
    {
        if ((changed & mask) == 0)
        {
            return;
        }

        if ((current & mask) != 0)
        {
            if (!IsGamepadCaptured)
            {
                _router.PressFrom(state, name, Modifiers.None, now);
            }
        }
        else
        {
            _router.ReleaseFrom(state, name, now);
        }
    }

    private void OnKeyDown(Scancode key, double now)
    {
        if (IsKeyboardCaptured)
        {
            return;
        }

        if (KeyNames.NameOf(key) is not { } name)
        {
            return;
        }

        Modifiers held = Held();
        _keys.Add(key);
        // A modifier is not held with itself: Shift alone is "Shift", not "Shift+Shift".
        Modifiers withKey = name switch { "Ctrl" => held & ~Modifiers.Ctrl, "Shift" => held & ~Modifiers.Shift, "Alt" => held & ~Modifiers.Alt, _ => held };
        _router.Press(name, withKey, now);
    }

    private void OnKeyUp(Scancode key, double now)
    {
        if (!_keys.Remove(key) || KeyNames.NameOf(key) is not { } name)
        {
            return;
        }

        // Left and right Shift are one input: it is up when both are.
        foreach (Scancode other in _keys)
        {
            if (KeyNames.NameOf(other) == name)
            {
                return;
            }
        }

        _router.Release(name, now);
    }

    private static bool OpenAsJoystick(uint id, out JoystickType joystickType)
    {
        joystickType = SDL.GetJoystickTypeForID(id);
        if (joystickType is JoystickType.Wheel or JoystickType.FlightStick or JoystickType.Throttle)
        {
            return true;
        }

        return !SDL.IsGamepad(id);
    }

    private static ControllerKind JoystickKind(JoystickType type) => type switch
    {
        JoystickType.Wheel => ControllerKind.Wheel,
        JoystickType.FlightStick => ControllerKind.FlightStick,
        JoystickType.Throttle => ControllerKind.Throttle,
        _ => ControllerKind.Joystick,
    };

    private static bool HasRumble(Joystick* joy)
    {
        if (joy is null)
        {
            return false;
        }

        uint props = SDL.GetJoystickProperties(joy);
        if (props == 0)
        {
            return false;
        }

        fixed (byte* name = Utf8.ToZeroTerminated(SDL.PropJoystickCapRumbleBoolean))
        {
            return SDL.GetBooleanProperty(props, name, false);
        }
    }

    private void OpenDevice(uint id)
    {
        if (_entries.ContainsKey(id))
        {
            return;
        }

        if (OpenAsJoystick(id, out JoystickType joystickType))
        {
            Joystick* joy = SDL.OpenJoystick(id);
            if (joy is null)
            {
                Log.Warn(LogCategory, $"Could not open joystick {id}: {Utf8.FromPointer(SDL.GetError())}");
                return;
            }

            string name = Binding.CleanDeviceName(Utf8.FromPointer(SDL.GetJoystickNameForID(id)) ?? Utf8.FromPointer(SDL.GetJoystickName(joy)));
            ControllerKind kind = JoystickKind(joystickType);
            var controller = new InputController(name, kind, id, new JoystickBackend(joy, HasRumble(joy)));
            InputActionRouter.DeviceState state = _router.RegisterController(controller);
            _entries[id] = new OpenDeviceEntry((nint)joy, isGamepad: false, controller, state, new AxisMode[Binding.MaxStickAxes], new byte[Binding.MaxStickHats], new float[Binding.MaxStickAxes]);
            Log.Info(LogCategory, $"Joystick opened: {name} ({kind})");
        }
        else
        {
            Gamepad* pad = SDL.OpenGamepad(id);
            if (pad is null)
            {
                Log.Warn(LogCategory, $"Could not open gamepad {id}: {Utf8.FromPointer(SDL.GetError())}");
                return;
            }

            string name = Binding.CleanDeviceName(Utf8.FromPointer(SDL.GetGamepadName(pad)) ?? Utf8.FromPointer(SDL.GetJoystickNameForID(id)));
            bool canRumble = HasRumble(SDL.GetGamepadJoystick(pad));
            var controller = new InputController(name, ControllerKind.Gamepad, id, new GamepadBackend(pad, canRumble));
            InputActionRouter.DeviceState state = _router.RegisterController(controller);
            _entries[id] = new OpenDeviceEntry((nint)pad, isGamepad: true, controller, state, [], [], new float[(int)GamepadAxis.Count]);
            Log.Info(LogCategory, $"Gamepad opened: {name}");
        }
    }

    private void CloseDevice(uint id, double now)
    {
        if (!_entries.Remove(id, out OpenDeviceEntry? entry))
        {
            return;
        }

        entry.StopRumble();
        _router.UnregisterController(entry.Controller, now);
        entry.Close();
    }

    private static string? MouseName(byte button) => button switch
    {
        1 => "Mouse Left",
        2 => "Mouse Middle",
        3 => "Mouse Right",
        4 => "Mouse Back",
        5 => "Mouse Forward",
        _ => null,
    };

    private static string? PadButtonName(GamepadButton button) => button switch
    {
        GamepadButton.South => "Joy A",
        GamepadButton.East => "Joy B",
        GamepadButton.West => "Joy X",
        GamepadButton.North => "Joy Y",
        GamepadButton.Back => "Joy Back",
        GamepadButton.Guide => "Joy Guide",
        GamepadButton.Start => "Joy Start",
        GamepadButton.LeftStick => "Joy L3",
        GamepadButton.RightStick => "Joy R3",
        GamepadButton.LeftShoulder => "Joy LB",
        GamepadButton.RightShoulder => "Joy RB",
        GamepadButton.DpadUp => "Joy Up",
        GamepadButton.DpadDown => "Joy Down",
        GamepadButton.DpadLeft => "Joy Left",
        GamepadButton.DpadRight => "Joy Right",
        _ => null,
    };

    private static string? PadAxisName(GamepadAxis axis) => axis switch
    {
        GamepadAxis.Leftx => "Joy LX",
        GamepadAxis.Lefty => "Joy LY",
        GamepadAxis.Rightx => "Joy RX",
        GamepadAxis.Righty => "Joy RY",
        GamepadAxis.LeftTrigger => "Joy LT",
        GamepadAxis.RightTrigger => "Joy RT",
        _ => null,
    };

    public void Dispose()
    {
        PlatformHost.RawEvent -= OnEvent;
        double now = Now;
        foreach (OpenDeviceEntry entry in _entries.Values)
        {
            entry.StopRumble();
            _router.UnregisterController(entry.Controller, now);
            entry.Close();
        }

        _entries.Clear();
    }
}
