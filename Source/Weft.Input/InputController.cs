using System;
using Weft.Reflection;

namespace Weft.Input;

/// <summary>What kind of game controller a plugged-in <see cref="InputController"/> is.</summary>
public enum ControllerKind
{
    /// <summary>A device SDL maps as a standard gamepad.</summary>
    Gamepad,

    /// <summary>A steering wheel.</summary>
    Wheel,

    /// <summary>A flight stick or HOTAS stick.</summary>
    FlightStick,

    /// <summary>A throttle quadrant or lever.</summary>
    Throttle,

    /// <summary>Any other joystick, pedal set, button box, or unmapped controller.</summary>
    Joystick,
}

/// <summary>Internal seam that lets an <see cref="InputController"/> ask <see cref="InputDevices"/> for rumble without exposing SDL handles to the router.</summary>
internal interface IControllerBackend
{
    bool CanRumble { get; }

    bool Rumble(ushort low, ushort high, uint durationMs);

    bool RumbleTriggers(ushort left, ushort right, uint durationMs);
}

/// <summary>
/// One plugged-in controller (gamepad, wheel, flight stick, throttle or joystick). Created by <see cref="InputDevices"/> and owned by an <see cref="InputActionRouter"/>.
/// After the device is unplugged the object remains valid: <see cref="IsConnected"/> is false, input reads return 0/false, and rumble calls return false. Plugging the device back in creates a new object.
/// </summary>
[WeftClass]
public sealed partial class InputController : EngineObject
{
    private const float MaxRumbleSeconds = 60f;

    private IControllerBackend? _backend;

    internal InputController(string name, ControllerKind kind, uint instanceId, IControllerBackend? backend)
    {
        Name = name;
        Kind = kind;
        InstanceId = instanceId;
        _backend = backend;
        IsConnected = true;
    }

    internal uint InstanceId { get; }

    internal InputActionRouter? Router { get; set; }

    internal InputActionRouter.DeviceState? State { get; set; }

    /// <summary>The cleaned device name, matching the text used in bracketed bindings such as <c>Stick Axis 1 (Logitech G29)</c>.</summary>
    [Property]
    public string Name { get; }

    /// <summary>The kind of controller.</summary>
    [Property]
    public ControllerKind Kind { get; }

    /// <summary>True while this controller is still plugged in.</summary>
    [Property]
    public bool IsConnected { get; private set; }

    /// <summary>True when this connected controller reports rumble support.</summary>
    [Property]
    public bool CanRumble => IsConnected && (_backend?.CanRumble ?? false);

    /// <summary>
    /// Vibrates the controller's low-frequency and high-frequency motors. Strengths are clamped to 0..1 (NaN becomes 0) and <paramref name="seconds"/> is clamped to 0..60.
    /// Replaces any rumble that is already running. Returns false when the controller is disconnected or cannot rumble.
    /// </summary>
    [Method]
    public bool Rumble(float low, float high, float seconds)
    {
        if (!IsConnected || _backend is null)
        {
            return false;
        }

        // SDL takes a length of 0 for "until told otherwise".
        uint duration = ToMilliseconds(seconds);
        return duration == 0 ? _backend.Rumble(0, 0, 0) : _backend.Rumble(ToMotor(low), ToMotor(high), duration);
    }

    /// <summary>
    /// Vibrates the controller's triggers, where supported. Strengths are clamped to 0..1 (NaN becomes 0) and <paramref name="seconds"/> is clamped to 0..60.
    /// Replaces any trigger rumble that is already running. Returns false when the controller is disconnected or cannot rumble its triggers.
    /// </summary>
    [Method]
    public bool RumbleTriggers(float left, float right, float seconds)
    {
        if (!IsConnected || _backend is null)
        {
            return false;
        }

        uint duration = ToMilliseconds(seconds);
        return duration == 0 ? _backend.RumbleTriggers(0, 0, 0) : _backend.RumbleTriggers(ToMotor(left), ToMotor(right), duration);
    }

    /// <summary>Stops any rumble (and trigger rumble) running on this controller.</summary>
    [Method]
    public void StopRumble()
    {
        if (!IsConnected || _backend is null)
        {
            return;
        }

        _ = _backend.Rumble(0, 0, 0);
        _ = _backend.RumbleTriggers(0, 0, 0);
    }

    /// <summary>
    /// How far <paramref name="input"/> is pushed on this controller alone (0..1, with the dead zone applied for axes). Uses the same input names as bindings
    /// (<c>Joy A</c>, <c>Joy LX-</c>, <c>Stick Button 3</c>). Throws <see cref="ValueException"/> for an unknown input name.
    /// </summary>
    [Method]
    public float GetStrength(string input)
    {
        string canonical = ParseInputName(input);
        if (!IsConnected || State is null)
        {
            return 0f;
        }

        if (!MatchesDevice(canonical))
        {
            return 0f;
        }

        string baseInput = Binding.BaseInput(canonical);
        return InputActionRouter.StrengthFrom(State, baseInput, Binding.IsAxis(baseInput));
    }

    /// <summary>
    /// True while <paramref name="input"/> is held down on this controller alone (axes count as down past half way). Uses the same input names as bindings
    /// (<c>Joy A</c>, <c>Joy LX-</c>, <c>Stick Button 3</c>). Throws <see cref="ValueException"/> for an unknown input name.
    /// </summary>
    [Method]
    public bool IsDown(string input)
    {
        string canonical = ParseInputName(input);
        if (!IsConnected || State is null)
        {
            return false;
        }

        if (!MatchesDevice(canonical))
        {
            return false;
        }

        return State.Down.Contains(Binding.BaseInput(canonical));
    }

    internal void Disconnect()
    {
        IsConnected = false;
        _backend = null;
        State?.Down.Clear();
        State?.Axes.Clear();
    }

    private bool MatchesDevice(string canonical)
    {
        string? filter = Binding.DeviceNameOf(canonical);
        return filter is null || string.Equals(filter, Name, StringComparison.OrdinalIgnoreCase);
    }

    private static string ParseInputName(string input)
    {
        if (!Binding.TryParse(input, out Binding binding, out string error))
        {
            throw new ValueException(error);
        }

        if (binding.Modifiers != Modifiers.None || binding.Trigger != Trigger.Press)
        {
            throw new ValueException($"'{input}' is a binding with modifiers or a trigger, not an input name");
        }

        return binding.Input;
    }

    private static ushort ToMotor(float strength) =>
        (ushort)MathF.Round((float.IsNaN(strength) ? 0f : Math.Clamp(strength, 0f, 1f)) * ushort.MaxValue);

    private static uint ToMilliseconds(float seconds) =>
        (uint)MathF.Round((float.IsNaN(seconds) ? 0f : Math.Clamp(seconds, 0f, MaxRumbleSeconds)) * 1000f);
}
