using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Weft.Editor.Windows;

/// <summary>The size of a window of the editor in points, where it is on the desktop (null where the system does not say) and whether it takes the whole of its display.</summary>
public readonly record struct WindowPlace(int Width, int Height, (int X, int Y)? At = null, bool Maximized = false);

/// <summary>
/// Which window of the editor each panel is in: the main one (<see cref="Main"/>), where a panel is until it is moved, or one of the others, which have a number and are there for as long as a panel is in them. It is kept in the
/// preferences as one line of text (<see cref="Format"/>, <see cref="Parse"/>).
/// </summary>
public sealed class PanelPlaces
{
    /// <summary>The number of the editor's main window.</summary>
    public const int Main = 0;

    /// <summary>The smallest size a window is made with, in points.</summary>
    public const int MinSize = 240;

    private readonly SortedDictionary<int, List<string>> _windows = [];
    private readonly Dictionary<int, WindowPlace> _places = [];

    /// <summary>The numbers of the windows besides the main one, in order.</summary>
    public IReadOnlyList<int> Windows => [.. _windows.Keys];

    /// <summary>The window a panel is in.</summary>
    public int WindowOf(string panel)
    {
        foreach ((int number, List<string> panels) in _windows)
        {
            if (panels.Contains(panel))
            {
                return number;
            }
        }

        return Main;
    }

    /// <summary>The panels of a window besides the main one, in the order they came; none for a window that is not there.</summary>
    public IReadOnlyList<string> PanelsIn(int window) => _windows.TryGetValue(window, out List<string>? panels) ? panels : [];

    /// <summary>Moves a panel to a window of its own. Returns the window's number.</summary>
    public int MoveToNew(string panel, WindowPlace place)
    {
        int number = Main + 1;
        while (_windows.ContainsKey(number))
        {
            number++;
        }

        Remove(panel);
        _windows[number] = [panel];
        _places[number] = place;
        return number;
    }

    /// <summary>Moves a panel to another window that is there. The one it leaves goes when it was the last in it. Returns false when the panel is there already, or the window does not exist.</summary>
    public bool Move(string panel, int window)
    {
        if (WindowOf(panel) == window || (window != Main && !_windows.ContainsKey(window)))
        {
            return false;
        }

        Remove(panel);
        if (window != Main)
        {
            _windows[window].Add(panel);
        }

        return true;
    }

    /// <summary>Closes a window: its panels are in the main one again.</summary>
    public void Close(int window)
    {
        _ = _windows.Remove(window);
        _ = _places.Remove(window);
    }

    /// <summary>Closes every window besides the main one.</summary>
    public void Clear()
    {
        _windows.Clear();
        _places.Clear();
    }

    /// <summary>The size a window has, or is made with.</summary>
    public WindowPlace PlaceOf(int window) => _places.GetValueOrDefault(window, new WindowPlace(900, 650));

    /// <summary>Remembers the size and the place of a window that is there.</summary>
    public void SetPlace(int window, WindowPlace place)
    {
        if (_windows.ContainsKey(window))
        {
            _places[window] = place;
        }
    }

    private void Remove(string panel)
    {
        int from = WindowOf(panel);
        if (from != Main && _windows[from].Remove(panel) && _windows[from].Count == 0)
        {
            Close(from);
        }
    }

    /// <summary>The windows and their panels as text: <c>1 900x650+2560+40: Assets, Console; 2 1200x800 max: Viewport</c>. Empty when every panel is in the main window.</summary>
    public string Format()
    {
        var text = new StringBuilder();
        foreach ((int number, List<string> panels) in _windows)
        {
            WindowPlace place = PlaceOf(number);
            _ = text.Append(text.Length == 0 ? "" : "; ").Append(CultureInfo.InvariantCulture, $"{number} {place.Width}x{place.Height}");
            if (place.At is { } at)
            {
                _ = text.Append(CultureInfo.InvariantCulture, $"{at.X:+0;-0;+0}{at.Y:+0;-0;+0}");
            }

            _ = text.Append(place.Maximized ? " max" : "").Append(": ").AppendJoin(", ", panels);
        }

        return text.ToString();
    }

    /// <summary>Reads what <see cref="Format"/> wrote. A panel that is not one of <paramref name="known"/>, and a window that cannot be read, are left out.</summary>
    public static PanelPlaces Parse(string text, IReadOnlyCollection<string> known)
    {
        ArgumentNullException.ThrowIfNull(text);
        var places = new PanelPlaces();
        foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int colon = part.IndexOf(':', StringComparison.Ordinal);
            string[] head = colon < 0 ? [] : part[..colon].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length < 2 || !int.TryParse(head[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number == Main || places._windows.ContainsKey(number) || ReadPlace(head[1]) is not { } place)
            {
                continue;
            }

            List<string> panels = [.. part[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Where(p => known.Contains(p) && places.WindowOf(p) == Main)];
            if (panels.Count > 0)
            {
                places._windows[number] = panels;
                places._places[number] = place with { Maximized = head.Contains("max") };
            }
        }

        return places;
    }

    // 900x650, or 900x650+2560-40.
    private static WindowPlace? ReadPlace(string text)
    {
        int sign = text.IndexOfAny(['+', '-']);
        string[] size = (sign < 0 ? text : text[..sign]).Split('x');
        if (size.Length != 2 || !Number(size[0], out int width) || !Number(size[1], out int height) || width < MinSize || height < MinSize)
        {
            return null;
        }

        if (sign < 0)
        {
            return new WindowPlace(width, height);
        }

        string at = text[sign..];
        int second = at.IndexOfAny(['+', '-'], 1);
        return second > 0 && Number(at[..second], out int x) && Number(at[second..], out int y) ? new WindowPlace(width, height, (x, y)) : new WindowPlace(width, height);
    }

    private static bool Number(string text, out int value) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) && Math.Abs((long)value) <= 65535;
}
