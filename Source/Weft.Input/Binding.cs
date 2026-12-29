using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Weft.Reflection;

namespace Weft.Input;

/// <summary>Keys held with an input: <c>Ctrl+Shift+L</c>.</summary>
[Flags]
public enum Modifiers
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
}

/// <summary>How an input fires an action: when it is pressed (or quickly released, if the same input also has a hold), when it has been held, or on its second tap.</summary>
public enum Trigger
{
    Press,
    Hold,
    DoubleTap,
}

public enum InputDevice
{
    Keyboard,
    Mouse,
    Gamepad,
    Joystick,
}

/// <summary>
/// What an action is bound to, in the text form players edit: <c>[Hold |Double ][Ctrl+][Shift+][Alt+]input</c>. Keys go by their position on a US
/// QWERTY keyboard (<c>W</c>, <c>Tab</c>, <c>F1</c>, <c>BracketLeft</c>…: <see cref="KeyNames"/>), so AZERTY players get ZQSD for WASD; mouse inputs are
/// <c>Mouse Left</c>, <c>Mouse Right</c>, <c>Mouse Middle</c>, <c>Mouse Wheel Up</c>, <c>Mouse Wheel Down</c>, <c>Mouse Back</c>, <c>Mouse Forward</c> and the motion
/// <c>Mouse X-</c> … <c>Mouse Y+</c>; gamepad inputs are <c>Joy A</c> … <c>Joy Right</c> (Xbox names), the sticks <c>Joy LX-</c> … <c>Joy RY+</c> (Y+ is down) and
/// the triggers <c>Joy LT</c>, <c>Joy RT</c>; joystick inputs are <c>Stick Button 1</c> … <c>Stick Button 128</c>, <c>Stick Hat 1 Up|Down|Left|Right</c> … hat 4,
/// <c>Stick Axis 1-</c>/<c>Stick Axis 1+</c> … 16 for centred axes and <c>Stick Axis 1</c> … 16 for axes that rest at an end, each optionally followed by a device name
/// in brackets such as <c>Stick Axis 1 (Logitech G29)</c>. Names are case-insensitive when read and written the way this lists them.
/// </summary>
public readonly record struct Binding(string Input, Modifiers Modifiers, Trigger Trigger)
{
    /// <summary>Highest button number allowed in a <c>Stick Button</c> binding (numbers start at 1).</summary>
    public const int MaxStickButtons = 128;

    /// <summary>Highest hat number allowed in a <c>Stick Hat</c> binding (numbers start at 1).</summary>
    public const int MaxStickHats = 4;

    /// <summary>Highest axis number allowed in a <c>Stick Axis</c> binding (numbers start at 1).</summary>
    public const int MaxStickAxes = 16;

    /// <summary>Maximum length of a cleaned joystick device name.</summary>
    public const int MaxDeviceNameLength = 64;

    private static readonly string[] s_mouse =
        ["Mouse Left", "Mouse Right", "Mouse Middle", "Mouse Wheel Up", "Mouse Wheel Down", "Mouse Back", "Mouse Forward", "Mouse X-", "Mouse X+", "Mouse Y-", "Mouse Y+"];

    private static readonly string[] s_gamepad =
    [
        "Joy A", "Joy B", "Joy X", "Joy Y", "Joy LB", "Joy RB", "Joy Back", "Joy Start", "Joy Guide", "Joy L3", "Joy R3", "Joy Up", "Joy Down", "Joy Left", "Joy Right",
        "Joy LX-", "Joy LX+", "Joy LY-", "Joy LY+", "Joy RX-", "Joy RX+", "Joy RY-", "Joy RY+", "Joy LT", "Joy RT",
    ];

    private static readonly string[] s_hatDirections = ["Up", "Down", "Left", "Right"];
    private static readonly SearchValues<char> s_badDeviceChars = SearchValues.Create("|()=\t\r\n");

    /// <summary>Every mouse input, as it is written.</summary>
    public static IReadOnlyList<string> MouseInputs => s_mouse;

    /// <summary>Every gamepad input, as it is written.</summary>
    public static IReadOnlyList<string> GamepadInputs => s_gamepad;

    public static InputDevice DeviceOf(string input) =>
        input.StartsWith("Mouse ", StringComparison.OrdinalIgnoreCase) ? InputDevice.Mouse
        : input.StartsWith("Joy ", StringComparison.OrdinalIgnoreCase) ? InputDevice.Gamepad
        : input.StartsWith("Stick ", StringComparison.OrdinalIgnoreCase) ? InputDevice.Joystick
        : InputDevice.Keyboard;

    /// <summary>A stick direction, a mouse motion direction, a trigger or a joystick axis: inputs with a strength between 0 and 1 (more, for the mouse), not just down or up.</summary>
    public static bool IsAxis(string input)
    {
        string baseInput = BaseInput(input);
        InputDevice device = DeviceOf(baseInput);
        if (device == InputDevice.Keyboard)
        {
            return false;
        }

        if (baseInput.EndsWith('-') || baseInput.EndsWith('+'))
        {
            return true;
        }

        return IsTrigger(baseInput) || baseInput.StartsWith("Stick Axis ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A gamepad trigger: an axis that only goes one way, so its name has no sign.</summary>
    public static bool IsTrigger(string input) => input is "Joy LT" or "Joy RT";

    /// <summary>The input name without a trailing bracketed device name (<c>Stick Axis 1 (Logitech G29)</c> becomes <c>Stick Axis 1</c>).</summary>
    public static string BaseInput(string input)
    {
        if (!input.StartsWith("Stick ", StringComparison.OrdinalIgnoreCase))
        {
            return input;
        }

        int paren = input.IndexOf(" (", StringComparison.Ordinal);
        return paren > 0 && input.EndsWith(')') ? input[..paren] : input;
    }

    /// <summary>The device name in brackets at the end of a joystick binding (<c>Stick Axis 1 (Logitech G29)</c> gives <c>Logitech G29</c>), or null when none is named.</summary>
    public static string? DeviceNameOf(string input)
    {
        if (!input.StartsWith("Stick ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int paren = input.IndexOf(" (", StringComparison.Ordinal);
        return paren > 0 && input.EndsWith(')') ? input[(paren + 2)..^1] : null;
    }

    /// <summary>
    /// Cleans a controller name so it can sit inside a bracketed binding and saved binding line: <c>|</c>, <c>(</c>, <c>)</c>, <c>=</c>, tabs and line breaks become spaces,
    /// runs of spaces collapse to one, leading and trailing spaces are trimmed, the result is cut to at most 64 characters, and an empty result becomes <c>Joystick</c>.
    /// </summary>
    public static string CleanDeviceName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "Joystick";
        }

        var builder = new StringBuilder(Math.Min(name.Length, MaxDeviceNameLength));
        bool pendingSpace = false;
        foreach (char c in name)
        {
            if (c is '|' or '(' or ')' or '=' or '\t' or '\r' or '\n' or ' ')
            {
                if (builder.Length > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                if (builder.Length + 1 >= MaxDeviceNameLength)
                {
                    break;
                }

                builder.Append(' ');
                pendingSpace = false;
            }

            if (builder.Length >= MaxDeviceNameLength)
            {
                break;
            }

            builder.Append(c);
        }

        return builder.Length == 0 ? "Joystick" : builder.ToString();
    }

    internal static bool IsUnsignedStickAxis(string baseInput) =>
        baseInput.StartsWith("Stick Axis ", StringComparison.OrdinalIgnoreCase) && !baseInput.EndsWith('-') && !baseInput.EndsWith('+');

    internal static bool InputsEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static bool InputsOverlap(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (DeviceOf(a) != InputDevice.Joystick || DeviceOf(b) != InputDevice.Joystick)
        {
            return false;
        }

        if (!string.Equals(BaseInput(a), BaseInput(b), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? devA = DeviceNameOf(a);
        string? devB = DeviceNameOf(b);
        return devA is null || devB is null || string.Equals(devA, devB, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool MatchesInput(string bindingInput, string baseInput, string? deviceName)
    {
        if (string.Equals(bindingInput, baseInput, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!bindingInput.StartsWith("Stick ", StringComparison.OrdinalIgnoreCase) || deviceName is null)
        {
            return false;
        }

        int paren = bindingInput.IndexOf(" (", StringComparison.Ordinal);
        if (paren < 0 || !bindingInput.EndsWith(')'))
        {
            return false;
        }

        return bindingInput.AsSpan(0, paren).Equals(baseInput.AsSpan(), StringComparison.OrdinalIgnoreCase)
            && bindingInput.AsSpan(paren + 2, bindingInput.Length - paren - 3).Equals(deviceName.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The text form: <c>Hold Ctrl+Shift+L</c>.</summary>
    public override string ToString() => Prefix(Trigger) + Prefix(Modifiers) + Input;

    public static string Prefix(Modifiers modifiers) =>
        (modifiers.HasFlag(Modifiers.Ctrl) ? "Ctrl+" : "") + (modifiers.HasFlag(Modifiers.Shift) ? "Shift+" : "") + (modifiers.HasFlag(Modifiers.Alt) ? "Alt+" : "");

    public static string Prefix(Trigger trigger) => trigger switch { Trigger.Hold => "Hold ", Trigger.DoubleTap => "Double ", _ => "" };

    /// <summary>Reads the text form; <paramref name="error"/> says what is wrong when it returns false.</summary>
    public static bool TryParse(string text, out Binding binding, out string error)
    {
        binding = default;
        error = "";
        string rest = text.Trim();
        Trigger trigger = Trigger.Press;
        if (rest.StartsWith("hold ", StringComparison.OrdinalIgnoreCase))
        {
            trigger = Trigger.Hold;
            rest = rest[5..].TrimStart();
        }
        else if (rest.StartsWith("double ", StringComparison.OrdinalIgnoreCase))
        {
            trigger = Trigger.DoubleTap;
            rest = rest[7..].TrimStart();
        }

        Modifiers modifiers = Modifiers.None;
        for (bool more = true; more;)
        {
            more = false;
            foreach ((string name, Modifiers flag) in new[] { ("ctrl+", Modifiers.Ctrl), ("shift+", Modifiers.Shift), ("alt+", Modifiers.Alt) })
            {
                if (rest.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                {
                    modifiers |= flag;
                    rest = rest[name.Length..];
                    more = true;
                    break;
                }
            }
        }

        if (rest.Length == 0)
        {
            error = $"'{text}' names no input";
            return false;
        }

        if (rest.StartsWith("Stick ", StringComparison.OrdinalIgnoreCase))
        {
            if (modifiers != Modifiers.None)
            {
                error = $"'{text}': Ctrl, Shift and Alt go with keys and mouse buttons";
                return false;
            }

            if (!TryParseJoystick(rest, out string stick, out error))
            {
                return false;
            }

            binding = new Binding(stick, Modifiers.None, trigger);
            return true;
        }

        string? known = Canonical(rest);
        InputDevice device = DeviceOf(known ?? rest);
        string input;
        if (device != InputDevice.Keyboard)
        {
            if (known is null)
            {
                error = device == InputDevice.Mouse
                    ? $"'{rest}' is not a mouse input ({string.Join(", ", s_mouse)})"
                    : $"'{rest}' is not a gamepad input ({string.Join(", ", s_gamepad)})";
                return false;
            }

            if (device == InputDevice.Gamepad && modifiers != Modifiers.None)
            {
                error = $"'{text}': Ctrl, Shift and Alt go with keys and mouse buttons";
                return false;
            }

            input = known;
        }
        else if (KeyNames.TryParse(rest, out _, out string? key))
        {
            input = key;
        }
        else
        {
            error = $"unknown key '{rest}'";
            return false;
        }

        binding = new Binding(input, modifiers, trigger);
        return true;
    }

    /// <summary>Reads the text form, or throws a <see cref="ValueException"/> (a script error) that says what is wrong.</summary>
    public static Binding Parse(string text) => TryParse(text, out Binding binding, out string error) ? binding : throw new ValueException(error);

    private static bool TryParseJoystick(string rest, out string input, out string error)
    {
        input = "";
        error = "";
        string basePart = rest;
        string? device = null;
        int open = rest.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            if (!rest.EndsWith(')'))
            {
                error = $"'{rest}': missing closing ')' for device name";
                return false;
            }

            string rawDevice = rest[(open + 1)..^1];
            if (rawDevice.AsSpan().ContainsAny(s_badDeviceChars))
            {
                error = $"'{rest}': device name cannot contain '|', '(', ')', '=', tabs or line breaks";
                return false;
            }

            string trimmed = CollapseSpaces(rawDevice);
            if (trimmed.Length == 0)
            {
                error = $"'{rest}': device name cannot be empty";
                return false;
            }

            if (trimmed.Length > MaxDeviceNameLength)
            {
                trimmed = trimmed[..MaxDeviceNameLength].TrimEnd();
            }

            device = trimmed;
            basePart = rest[..open].TrimEnd();
        }
        else if (rest.Contains(')', StringComparison.Ordinal))
        {
            error = $"'{rest}': unexpected ')'";
            return false;
        }

        string? canonicalBase = CanonicalJoystick(basePart);
        if (canonicalBase is null)
        {
            error = $"'{basePart}' is not a joystick input (Stick Button 1..{MaxStickButtons}, Stick Hat 1..{MaxStickHats} Up|Down|Left|Right, Stick Axis 1..{MaxStickAxes}[+|-])";
            return false;
        }

        input = device is null ? canonicalBase : $"{canonicalBase} ({device})";
        return true;
    }

    private static string CollapseSpaces(string text)
    {
        var builder = new StringBuilder(text.Length);
        bool pendingSpace = false;
        foreach (char c in text)
        {
            if (c == ' ')
            {
                if (builder.Length > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static string? CanonicalJoystick(string input)
    {
        if (!input.StartsWith("Stick ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        ReadOnlySpan<char> afterStick = input.AsSpan(6);
        if (afterStick.StartsWith("Button ", StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseIndex(afterStick[7..], MaxStickButtons, out int button))
            {
                return string.Create(CultureInfo.InvariantCulture, $"Stick Button {button}");
            }

            return null;
        }

        if (afterStick.StartsWith("Axis ", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> rest = afterStick[5..];
            char sign = '\0';
            if (rest.Length > 0 && rest[^1] is '+' or '-')
            {
                sign = rest[^1];
                rest = rest[..^1];
            }

            if (TryParseIndex(rest, MaxStickAxes, out int axis))
            {
                return sign == '\0'
                    ? string.Create(CultureInfo.InvariantCulture, $"Stick Axis {axis}")
                    : string.Create(CultureInfo.InvariantCulture, $"Stick Axis {axis}{sign}");
            }

            return null;
        }

        if (afterStick.StartsWith("Hat ", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> rest = afterStick[4..];
            int space = rest.IndexOf(' ');
            if (space > 0 && TryParseIndex(rest[..space], MaxStickHats, out int hat))
            {
                ReadOnlySpan<char> dirSpan = rest[(space + 1)..];
                foreach (string dir in s_hatDirections)
                {
                    if (dirSpan.Equals(dir.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        return string.Create(CultureInfo.InvariantCulture, $"Stick Hat {hat} {dir}");
                    }
                }
            }

            return null;
        }

        return null;
    }

    private static bool TryParseIndex(ReadOnlySpan<char> text, int max, out int number)
    {
        if (text.Length == 0 || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            number = 0;
            return false;
        }

        return number >= 1 && number <= max;
    }

    private static string? Canonical(string input)
    {
        foreach (string name in s_mouse)
        {
            if (string.Equals(name, input, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        foreach (string name in s_gamepad)
        {
            if (string.Equals(name, input, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    internal static string Join(IEnumerable<Binding> bindings) => string.Join(" | ", bindings);

    internal static StringBuilder AppendLine(StringBuilder builder, string id, IEnumerable<Binding> bindings) => builder.Append(id).Append(" = ").Append(Join(bindings)).Append('\n');
}
