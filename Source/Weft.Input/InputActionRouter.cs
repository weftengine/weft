using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Native.Sdl;
using Weft.Platform;
using Weft.Reflection;

namespace Weft.Input;

/// <summary>
/// Turns the player's input into the actions of an <see cref="InputActionMap"/> that fire in the active contexts, and says how far analog actions are pushed.
/// Of the bindings on an input whose modifiers are all held, the one with the most modifiers wins, so Shift+Tab isn't also Tab, and a key still fires while running
/// with Shift. A key with a hold binding fires its press on a quick release instead; a key with a double tap waits a moment for the second tap before firing its press.
/// <see cref="InputDevices"/> feeds it from SDL; <see cref="Press"/>, <see cref="Release"/>, <see cref="Axis"/> and <see cref="Poll"/> feed it by hand, with explicit times
/// (seconds, any origin), for tests and replays. Call <see cref="Update"/> once a frame to raise <see cref="ActionFired"/>, <see cref="Captured"/>,
/// <see cref="ControllerConnected"/> and <see cref="ControllerDisconnected"/>, and <see cref="EndFrame"/> after the frame's logic ran.
/// </summary>
[WeftClass(Creatable = true)]
public sealed partial class InputActionRouter : EngineObject
{
    /// <summary>How long a key is held before its hold binding fires.</summary>
    public const double HoldSeconds = 0.4;

    /// <summary>How long a second tap may take.</summary>
    public const double DoubleTapSeconds = 0.3;

    /// <summary>Gamepad stick and trigger travel that is ignored at rest; the rest scales to 0..1.</summary>
    public const float DeadZone = 0.2f;

    /// <summary>Centred joystick axis travel that is ignored at rest; the rest scales to 0..1.</summary>
    public const float StickDeadZone = 0.05f;

    /// <summary>End-resting joystick axis (pedal, throttle) travel that is ignored at rest; the rest scales to 0..1.</summary>
    public const float StickEndDeadZone = 0.02f;

    /// <summary>An axis past this acts as a pressed button, and is released below <see cref="ReleaseAt"/>.</summary>
    public const float PressAt = 0.5f;

    public const float ReleaseAt = 0.4f;

    private readonly record struct Candidate(string Action, Trigger Trigger);

    private readonly record struct ControllerEvent(InputController Controller, bool Connected);

    /// <summary>Per-source input state: one per plugged-in controller, plus <c>_direct</c> for keyboard, mouse, and direct calls without a controller.</summary>
    internal sealed class DeviceState(InputController? controller)
    {
        public InputController? Controller { get; } = controller;

        public readonly HashSet<string> Down = new(StringComparer.Ordinal);
        public readonly Dictionary<string, float> Axes = new(StringComparer.Ordinal);
        private Dictionary<string, string>? _withDevice;

        public string FormatWithDevice(string baseInput)
        {
            if (Controller is null)
            {
                return baseInput;
            }

            _withDevice ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (!_withDevice.TryGetValue(baseInput, out string? formatted))
            {
                formatted = $"{baseInput} ({Controller.Name})";
                _withDevice[baseInput] = formatted;
            }

            return formatted;
        }
    }

    // The bindings of one input with the same modifiers (and device scope): what a press of it may fire.
    private sealed class Pending(string input, string? deviceFilter, Candidate[] group, double time)
    {
        public string Input { get; } = input;

        public string? DeviceFilter { get; } = deviceFilter;

        public Candidate[] Group { get; } = group;

        public double Time { get; set; } = time;

        public bool Done { get; set; } // its hold fired, or it was the second tap: its release fires nothing

        public bool Has(Trigger trigger) => Array.Exists(Group, c => c.Trigger == trigger);

        public void Fire(Trigger trigger, List<string> fired)
        {
            foreach (Candidate c in Group)
            {
                if (c.Trigger == trigger)
                {
                    fired.Add(c.Action);
                }
            }
        }
    }

    private InputActionMap? _map;
    private readonly HashSet<InputActionMap> _taken = [];
    private string[] _contexts = [];
    private readonly DeviceState _direct = new(null);
    private readonly List<DeviceState> _devices = [];
    private readonly List<InputController> _controllers = [];
    private readonly List<InputController> _ownedControllers = [];
    private readonly List<ControllerEvent> _controllerEvents = [];
    private readonly HashSet<string> _down = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _downCounts = new(StringComparer.Ordinal);
    private readonly List<Pending> _pending = [];
    private readonly List<Pending> _taps = [];
    private readonly List<string> _fired = [];
    private readonly List<string> _captured = [];
    private InputDevice _lastDevice;
    private bool _listening;
    private long _listenEvent = -1;

    /// <summary>The actions to route. The router takes the map over: it lives as long as the router does, also when another one takes its place (it can be put back).</summary>
    [Property]
    public InputActionMap? Map
    {
        get => _map;
        set
        {
            _map = value;
            if (value is not null && _taken.Add(value))
            {
                value.Adopt();
            }
        }
    }

    /// <inheritdoc />
    protected override void OnDestroyed()
    {
        foreach (InputController controller in _ownedControllers)
        {
            controller.Disconnect();
            controller.Router = null;
            controller.State = null;
            controller.Destroy();
        }

        _ownedControllers.Clear();
        _controllers.Clear();
        _devices.Clear();
        _controllerEvents.Clear();
        LastController = null;

        foreach (InputActionMap map in _taken)
        {
            map.Destroy();
        }

        _taken.Clear();
        base.OnDestroyed();
    }

    /// <summary>The active contexts (a situation); none ignores every input. A game sets them every frame from what the player is doing.</summary>
    [Property]
    public string[] Contexts
    {
        get => _contexts;
        set
        {
            if (value.AsSpan().SequenceEqual(_contexts))
            {
                return;
            }

            _contexts = [.. value];
            _pending.Clear();
            _taps.Clear();
        }
    }

    /// <summary>True when the last input pressed was on a gamepad (<c>Joy</c> inputs).</summary>
    [Property]
    public bool IsGamepadLast => _lastDevice == InputDevice.Gamepad;

    /// <summary>The controller whose input was pressed last, or null before any controller input and after it is unplugged.</summary>
    [Property]
    public InputController? LastController { get; private set; }

    [Signal]
    public Signal<string> ActionFired { get; } = new();

    /// <summary>The binding text of what was pressed while <see cref="Listen"/> was on.</summary>
    [Signal]
    public Signal<string> Captured { get; } = new();

    /// <summary>Raised from <see cref="Update"/> when a controller is plugged in (and on the first update for controllers already connected when input started).</summary>
    [Signal]
    public Signal<InputController> ControllerConnected { get; } = new();

    /// <summary>Raised from <see cref="Update"/> when a controller is unplugged.</summary>
    [Signal]
    public Signal<InputController> ControllerDisconnected { get; } = new();

    /// <summary>The currently connected controllers, in the order they were plugged in.</summary>
    [Method]
    public InputController[] GetControllers() => [.. _controllers];

    /// <summary>
    /// Vibrates <see cref="LastController"/>, or the first connected gamepad when none has been pressed yet.
    /// Strengths are clamped to 0..1 (NaN becomes 0) and <paramref name="seconds"/> is clamped to 0..60. Returns false when no target controller can rumble.
    /// </summary>
    [Method]
    public bool Rumble(float low, float high, float seconds)
    {
        InputController? target = LastController;
        if (target is null)
        {
            for (int i = 0; i < _controllers.Count; i++)
            {
                if (_controllers[i].Kind == ControllerKind.Gamepad)
                {
                    target = _controllers[i];
                    break;
                }
            }
        }

        return target?.Rumble(low, high, seconds) ?? false;
    }

    /// <summary>Stops any rumble running on connected controllers.</summary>
    [Method]
    public void StopRumble()
    {
        for (int i = 0; i < _controllers.Count; i++)
        {
            _controllers[i].StopRumble();
        }
    }

    [Method]
    public bool InContext(string action)
    {
        InputAction? found = _map?.Find(action);
        return found is not null && _contexts.AsSpan().IndexOfAny(found.ContextArray) >= 0;
    }

    /// <summary>True while <see cref="Listen"/> is waiting for the next input to capture.</summary>
    public bool IsListening => _listening;

    internal long ListenEvent => _listenEvent;

    /// <summary>
    /// Rebinding: the next key (with the modifiers held), mouse button, wheel step, gamepad button, joystick button, hat direction or stick/axis pushed past half way is not routed; <see cref="Captured"/>
    /// gets its binding text (<c>Shift+F</c>, <c>Joy LY-</c>, <c>Stick Axis 1 (Logitech G29)</c>) at the next <see cref="Update"/>, and listening ends. A modifier key alone does not count: it waits for the key it goes with.
    /// </summary>
    [Method]
    public void Listen()
    {
        _listening = true;
        _listenEvent = PlatformHost.EventSequence;
    }

    [Method]
    public void StopListening() => _listening = false;

    // ---- Controller lifecycle --------------------------------------------------------------------------------------------------

    internal DeviceState RegisterController(InputController controller)
    {
        var state = new DeviceState(controller);
        controller.Router = this;
        controller.State = state;
        controller.Adopt();
        _ownedControllers.Add(controller);
        _controllers.Add(controller);
        _devices.Add(state);
        _controllerEvents.Add(new ControllerEvent(controller, Connected: true));
        return state;
    }

    internal void UnregisterController(InputController controller, double time)
    {
        int index = -1;
        for (int i = 0; i < _devices.Count; i++)
        {
            if (ReferenceEquals(_devices[i].Controller, controller))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        DeviceState state = _devices[index];
        _devices.RemoveAt(index);
        _controllers.Remove(controller);

        if (state.Down.Count > 0)
        {
            string[] held = [.. state.Down];
            foreach (string input in held)
            {
                ReleaseFrom(state, input, time);
            }
        }

        state.Axes.Clear();
        controller.Disconnect();

        if (ReferenceEquals(LastController, controller))
        {
            LastController = null;
        }

        _controllerEvents.Add(new ControllerEvent(controller, Connected: false));
    }

    // ---- Feeding it -------------------------------------------------------------------------------------------------------------

    private bool IsHeldByOther(DeviceState source, string baseInput, string? deviceFilter)
    {
        if (deviceFilter is null)
        {
            if (source != _direct && _direct.Down.Contains(baseInput))
            {
                return true;
            }

            for (int i = 0; i < _devices.Count; i++)
            {
                DeviceState other = _devices[i];
                if (other != source && other.Down.Contains(baseInput))
                {
                    return true;
                }
            }

            return false;
        }

        for (int i = 0; i < _devices.Count; i++)
        {
            DeviceState other = _devices[i];
            if (other != source
                && string.Equals(other.Controller!.Name, deviceFilter, StringComparison.OrdinalIgnoreCase)
                && other.Down.Contains(baseInput))
            {
                return true;
            }
        }

        return false;
    }

    private Candidate[] Candidates(string baseInput, Modifiers held, string? deviceName, bool deviceBound)
    {
        var group = new List<Candidate>();
        if (_map is null)
        {
            return [];
        }

        int best = -1;
        foreach (InputAction action in _map.Actions)
        {
            if (action.Analog || !InContext(action.Id))
            {
                continue;
            }

            foreach (Binding b in action.Bindings)
            {
                if ((b.Modifiers & ~held) != 0)
                {
                    continue;
                }

                bool isBound = Binding.DeviceNameOf(b.Input) is not null;
                if (isBound != deviceBound)
                {
                    continue;
                }

                if (deviceBound
                    ? !Binding.MatchesInput(b.Input, baseInput, deviceName)
                    : !string.Equals(b.Input, baseInput, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int count = BitOperations.PopCount((uint)b.Modifiers);
                if (count < best)
                {
                    continue;
                }

                if (count > best)
                {
                    group.Clear();
                }

                best = count;
                group.Add(new Candidate(action.Id, b.Trigger));
            }
        }

        return group.Count == 0 ? [] : [.. group];
    }

    private void EnqueuePress(string baseInput, string? deviceFilter, Candidate[] group, double time)
    {
        var pending = new Pending(baseInput, deviceFilter, group, time);
        if (!pending.Has(Trigger.Hold) && !pending.Has(Trigger.DoubleTap))
        {
            pending.Fire(Trigger.Press, _fired);
            return;
        }

        for (int i = 0; i < _taps.Count; i++)
        {
            if (_taps[i].Group.AsSpan().SequenceEqual(pending.Group)
                && string.Equals(_taps[i].DeviceFilter, pending.DeviceFilter, StringComparison.OrdinalIgnoreCase)
                && time - _taps[i].Time <= DoubleTapSeconds)
            {
                _taps.RemoveAt(i);
                pending.Fire(Trigger.DoubleTap, _fired);
                pending.Done = true;
                break;
            }
        }

        _pending.Add(pending);
    }

    /// <summary>An input goes down. <paramref name="modifiers"/> are the Ctrl, Shift and Alt held with it, not counting the input itself.</summary>
    [Method]
    public void Press(string input, Modifiers modifiers, double time) => PressFrom(_direct, input, modifiers, time);

    internal void PressFrom(DeviceState source, string baseInput, Modifiers modifiers, double time)
    {
        if (!source.Down.Add(baseInput))
        {
            return;
        }

        IncrementDown(baseInput);
        InputDevice device = Binding.DeviceOf(baseInput);
        _lastDevice = device;
        if (source.Controller is not null)
        {
            LastController = source.Controller;
        }

        if (_listening && !KeyNames.IsModifier(baseInput))
        {
            _listening = false;
            string captured = device == InputDevice.Joystick && source.Controller is not null
                ? source.FormatWithDevice(baseInput)
                : new Binding(baseInput, device is InputDevice.Gamepad or InputDevice.Joystick ? Modifiers.None : modifiers, Trigger.Press).ToString();
            _captured.Add(captured);
            return;
        }

        if (_map is null)
        {
            return;
        }

        string? deviceName = source.Controller?.Name;
        if (!IsHeldByOther(source, baseInput, null))
        {
            Candidate[] unbound = Candidates(baseInput, modifiers, deviceName, deviceBound: false);
            if (unbound.Length > 0)
            {
                EnqueuePress(baseInput, null, unbound, time);
            }
        }

        if (device == InputDevice.Joystick && deviceName is not null && !IsHeldByOther(source, baseInput, deviceName))
        {
            Candidate[] bound = Candidates(baseInput, Modifiers.None, deviceName, deviceBound: true);
            if (bound.Length > 0)
            {
                EnqueuePress(baseInput, deviceName, bound, time);
            }
        }
    }

    /// <summary>An input goes up.</summary>
    [Method]
    public void Release(string input, double time) => ReleaseFrom(_direct, input, time);

    internal void ReleaseFrom(DeviceState source, string baseInput, double time)
    {
        if (!source.Down.Remove(baseInput))
        {
            return;
        }

        DecrementDown(baseInput);

        for (int i = 0; i < _pending.Count; i++)
        {
            Pending p = _pending[i];
            if (p.Input != baseInput)
            {
                continue;
            }

            if (p.DeviceFilter is not null
                && !string.Equals(source.Controller?.Name, p.DeviceFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsHeldByOther(source, baseInput, p.DeviceFilter))
            {
                continue;
            }

            _pending.RemoveAt(i--);
            if (p.Done)
            {
                continue;
            }

            if (p.Has(Trigger.DoubleTap))
            {
                p.Time = time;
                _taps.Add(p);
            }
            else
            {
                p.Fire(Trigger.Press, _fired);
            }
        }
    }

    private void IncrementDown(string baseInput)
    {
        ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(_downCounts, baseInput, out bool existed);
        count++;
        if (!existed)
        {
            _down.Add(baseInput);
        }
    }

    private void DecrementDown(string baseInput)
    {
        if (!_downCounts.TryGetValue(baseInput, out int count))
        {
            return;
        }

        if (count <= 1)
        {
            _downCounts.Remove(baseInput);
            _down.Remove(baseInput);
        }
        else
        {
            _downCounts[baseInput] = count - 1;
        }
    }

    internal void SetAxisFrom(DeviceState source, string baseInput, float value, double time)
    {
        source.Axes[baseInput] = value;
        if (value >= PressAt)
        {
            PressFrom(source, baseInput, Modifiers.None, time);
        }
        else if (value < ReleaseAt)
        {
            ReleaseFrom(source, baseInput, time);
        }
    }

    internal void AxisFrom(DeviceState source, string up, string down, float value, double time)
    {
        SetAxisFrom(source, up, Math.Max(value, 0f), time);
        SetAxisFrom(source, down, Math.Max(-value, 0f), time);
    }

    internal void AxisFrom(DeviceState source, string axis, float value, double time)
    {
        if (Binding.IsTrigger(axis))
        {
            SetAxisFrom(source, axis, value, time);
        }
        else
        {
            (string up, string down) = Directions(axis);
            AxisFrom(source, up, down, value, time);
        }
    }

    /// <summary>
    /// An axis moves: <c>Joy LX</c>, <c>Joy LY</c>, <c>Joy RX</c>, <c>Joy RY</c> (-1..1), <c>Joy LT</c>, <c>Joy RT</c> (0..1),
    /// <c>Stick Axis 1</c> (0..1) or <c>Stick Axis 1+</c>/<c>Stick Axis 1-</c> (0..1), or the mouse's motion in pixels since the last event
    /// (<c>Mouse X</c>, <c>Mouse Y</c>), which adds up until <see cref="EndFrame"/>.
    /// </summary>
    [Method]
    public void Axis(string axis, float value, double time)
    {
        InputDevice device = Binding.DeviceOf(axis);
        if (device == InputDevice.Mouse)
        {
            (string up, string down) = Directions(axis);
            CollectionsMarshal.GetValueRefOrAddDefault(_direct.Axes, up, out _) += Math.Max(value, 0f);
            CollectionsMarshal.GetValueRefOrAddDefault(_direct.Axes, down, out _) += Math.Max(-value, 0f);
        }
        else if (Binding.IsTrigger(axis))
        {
            SetAxisFrom(_direct, axis, value, time);
        }
        else if (device == InputDevice.Joystick && axis.StartsWith("Stick Axis ", StringComparison.OrdinalIgnoreCase))
        {
            if (axis.EndsWith('+') || axis.EndsWith('-'))
            {
                SetAxisFrom(_direct, axis, Math.Max(value, 0f), time);
            }
            else
            {
                SetAxisFrom(_direct, axis, Math.Clamp(value, 0f, 1f), time);
            }
        }
        else
        {
            (string up, string down) = Directions(axis);
            AxisFrom(_direct, up, down, value, time);
        }
    }

    // The two inputs an axis is: a mouse can move thousands of times a second, so their names are not made each time.
    private static (string Up, string Down) Directions(string axis) => axis switch
    {
        "Mouse X" => ("Mouse X+", "Mouse X-"),
        "Mouse Y" => ("Mouse Y+", "Mouse Y-"),
        "Joy LX" => ("Joy LX+", "Joy LX-"),
        "Joy LY" => ("Joy LY+", "Joy LY-"),
        "Joy RX" => ("Joy RX+", "Joy RX-"),
        "Joy RY" => ("Joy RY+", "Joy RY-"),
        _ => (axis + "+", axis + "-"),
    };

    /// <summary>The frame's logic has read the mouse's motion: it starts again from zero.</summary>
    [Method]
    public void EndFrame()
    {
        foreach (string key in _direct.Axes.Keys)
        {
            if (Binding.DeviceOf(key) == InputDevice.Mouse)
            {
                CollectionsMarshal.GetValueRefOrNullRef(_direct.Axes, key) = 0;
            }
        }
    }

    /// <summary>Everything let go and forgotten: the window lost focus, or the game is changing screens.</summary>
    [Method]
    public void ReleaseAll()
    {
        _direct.Down.Clear();
        _direct.Axes.Clear();
        for (int i = 0; i < _devices.Count; i++)
        {
            _devices[i].Down.Clear();
            _devices[i].Axes.Clear();
        }

        _down.Clear();
        _downCounts.Clear();
        _pending.Clear();
        _taps.Clear();
    }

    /// <summary>
    /// Fires what time has made due (a hold that has been held long enough, a tap that no second tap followed) and returns the actions fired since the last call, in order.
    /// An action bound to several inputs fires once for each.
    /// </summary>
    [Method]
    public string[] Poll(double time)
    {
        foreach (Pending p in _pending)
        {
            if (!p.Done && p.Has(Trigger.Hold) && time - p.Time >= HoldSeconds)
            {
                p.Fire(Trigger.Hold, _fired);
                p.Done = true;
            }
        }

        for (int i = 0; i < _taps.Count; i++)
        {
            if (time - _taps[i].Time > DoubleTapSeconds)
            {
                _taps[i].Fire(Trigger.Press, _fired);
                _taps.RemoveAt(i--);
            }
        }

        string[] result = [.. _fired];
        _fired.Clear();
        return result;
    }

    /// <summary><see cref="Poll"/>, and raises <see cref="ActionFired"/>, <see cref="Captured"/>, <see cref="ControllerConnected"/> and <see cref="ControllerDisconnected"/>. Once a frame, before the logic that reads the actions.</summary>
    [Method]
    public void Update(double time)
    {
        foreach (string action in Poll(time))
        {
            ActionFired.Emit(action);
        }

        if (_captured.Count > 0)
        {
            string[] captured = [.. _captured];
            _captured.Clear();
            foreach (string binding in captured)
            {
                Captured.Emit(binding);
            }
        }

        if (_controllerEvents.Count > 0)
        {
            ControllerEvent[] events = [.. _controllerEvents];
            _controllerEvents.Clear();
            foreach (ControllerEvent e in events)
            {
                if (e.Connected)
                {
                    ControllerConnected.Emit(e.Controller);
                }
                else
                {
                    ControllerDisconnected.Emit(e.Controller);
                }
            }
        }
    }

    /// <summary>The inputs that are down, sorted.</summary>
    [Method]
    public string[] GetDown()
    {
        string[] down = [.. _down];
        Array.Sort(down, StringComparer.Ordinal);
        return down;
    }

    // ---- Reading it -------------------------------------------------------------------------------------------------------------

    internal static float ApplyDeadZone(string baseInput, float raw)
    {
        InputDevice device = Binding.DeviceOf(baseInput);
        if (device == InputDevice.Mouse)
        {
            return raw;
        }

        float dz = device != InputDevice.Joystick
            ? DeadZone
            : Binding.IsUnsignedStickAxis(baseInput) ? StickEndDeadZone : StickDeadZone;
        return raw <= dz ? 0f : Math.Min(1f, (raw - dz) / (1f - dz));
    }

    internal static float StrengthFrom(DeviceState state, string baseInput, bool isAxis) =>
        isAxis ? ApplyDeadZone(baseInput, state.Axes.GetValueOrDefault(baseInput)) : (state.Down.Contains(baseInput) ? 1f : 0f);

    private float StrengthOf(string bindingInput)
    {
        InputDevice device = Binding.DeviceOf(bindingInput);
        bool isAxis = Binding.IsAxis(bindingInput);
        if (device is InputDevice.Keyboard or InputDevice.Mouse)
        {
            return StrengthFrom(_direct, bindingInput, isAxis);
        }

        string baseInput = device == InputDevice.Joystick ? Binding.BaseInput(bindingInput) : bindingInput;
        string? deviceFilter = device == InputDevice.Joystick ? Binding.DeviceNameOf(bindingInput) : null;

        float best = 0f;
        if (deviceFilter is null)
        {
            best = StrengthFrom(_direct, baseInput, isAxis);
        }

        for (int i = 0; i < _devices.Count; i++)
        {
            DeviceState state = _devices[i];
            if (deviceFilter is not null && !string.Equals(state.Controller!.Name, deviceFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            float s = StrengthFrom(state, baseInput, isAxis);
            if (s > best)
            {
                best = s;
            }
        }

        return best;
    }

    /// <summary>How far an action is pushed: 0 to 1 for keys, buttons, sticks, triggers and joystick axes (the largest of its bindings and matching devices), more for the mouse's motion; 0 outside its contexts.</summary>
    [Method]
    public float GetStrength(string action)
    {
        InputAction? found = InContext(action) ? _map!.Find(action) : null;
        float strength = 0;
        if (found is not null)
        {
            foreach (Binding b in found.Bindings)
            {
                strength = Math.Max(strength, StrengthOf(b.Input));
            }
        }

        return strength;
    }

    [Method]
    public bool IsHeld(string action) => GetStrength(action) >= 0.5f;

    // ---- Labels -----------------------------------------------------------------------------------------------------------------

    private static int LabelGroup(InputDevice device) => device switch
    {
        InputDevice.Gamepad => 1,
        InputDevice.Joystick => 2,
        _ => 0, // keyboard and mouse
    };

    /// <summary>
    /// What to press for an action, choosing a binding for the kind of device used last (keyboard/mouse, gamepad, or joystick), or the first binding if none matches;
    /// an en dash when it is unbound.
    /// </summary>
    [Method]
    public string GetLabel(string action)
    {
        InputAction? found = _map?.Find(action);
        if (found is null || found.Bindings.Count == 0)
        {
            return "–";
        }

        int wanted = LabelGroup(_lastDevice);
        foreach (Binding b in found.Bindings)
        {
            if (LabelGroup(Binding.DeviceOf(b.Input)) == wanted)
            {
                return LabelBinding(b.ToString());
            }
        }

        return LabelBinding(found.Bindings[0].ToString());
    }

    /// <summary>A binding as the player reads it: <c>Hold Ctrl+Left mouse</c>, <c>Pad A</c>, <c>Button 3</c>, <c>Axis 1 +</c>, <c>Hat 1 up</c>, and a key by what it types on their keyboard layout.</summary>
    [Method]
    public static string LabelBinding(string text) => Labels.Of(text);
}

internal static unsafe class Labels
{
    public static string Of(string text)
    {
        if (!Binding.TryParse(text, out Binding b, out _))
        {
            return text;
        }

        string name;
        switch (Binding.DeviceOf(b.Input))
        {
            case InputDevice.Mouse:
                string button = b.Input[6..];
                name = button switch
                {
                    "Left" or "Right" or "Middle" => button + " mouse",
                    "Wheel Up" => "Wheel up",
                    "Wheel Down" => "Wheel down",
                    _ => "Mouse " + button.ToLowerInvariant(),
                };
                break;
            case InputDevice.Gamepad:
                name = "Pad " + b.Input[4..];
                break;
            case InputDevice.Joystick:
            {
                string baseInput = Binding.BaseInput(b.Input);
                if (baseInput.StartsWith("Stick Button ", StringComparison.Ordinal))
                {
                    name = "Button " + baseInput[13..];
                }
                else if (baseInput.StartsWith("Stick Axis ", StringComparison.Ordinal))
                {
                    string axis = baseInput[11..];
                    name = axis[^1] is '+' or '-' ? $"Axis {axis[..^1]} {axis[^1]}" : "Axis " + axis;
                }
                else
                {
                    string hat = baseInput[10..];
                    int space = hat.IndexOf(' ', StringComparison.Ordinal);
                    name = space > 0 ? $"Hat {hat[..space]} {hat[(space + 1)..].ToLowerInvariant()}" : hat;
                }

                break;
            }

            default:
                name = KeyLabel(b.Input);
                break;
        }

        return Binding.Prefix(b.Trigger) + Binding.Prefix(b.Modifiers) + name;
    }

    // Without SDL's video system (a headless run) there is no layout to translate to.
    private static string KeyLabel(string input)
    {
        if (KeyNames.IsModifier(input) || !PlatformHost.IsInitialized || !KeyNames.TryParse(input, out Scancode key, out _))
        {
            return input;
        }

        uint code = SDL.GetKeyFromScancode(key, 0, false);
        if (code == 0)
        {
            return input;
        }

        // A key that types a sign goes by it ("&", "-", "ù"), not by its name. Delete "types" a control character.
        if (code > ' ' && code < 0x20000000 && code is not (>= 0x7F and <= 0x9F))
        {
            return char.ConvertFromUtf32((int)code).ToUpperInvariant();
        }

        return Weft.Interop.Utf8.FromPointer(SDL.GetKeyName(code)) is { Length: > 0 } sdlName ? sdlName : input;
    }
}
