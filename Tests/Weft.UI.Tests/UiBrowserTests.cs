using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>
/// Pages laid out as a browser lays them out: each page of Fixtures/browser is loaded at 800x600, and every element with an id is where
/// expected.json (made by measure.py with a browser, under the engine's base style sheet and font) says, within a pixel. A difference
/// that is known is listed here, and fails once it is gone, so that the list stays true.
/// </summary>
[Collection("gpu")]
public sealed class UiBrowserTests
{
    // Page, element, and why.
    private static readonly Dictionary<(string Page, string Id), string> s_known = Known(
        ("block.html", "e f g", "a child's margin does not collapse through its parent"),
        ("inline.html", "b c s3", "text is up to 2 px wider or narrower"),
        ("forms.html", "e", "text is up to 3 px wider or narrower"),
        ("overflow.html", "s", "text is up to 2 px wider or narrower"),
        ("table.html", "t r0 h1 h2 r1 a b r2 c d u e f g h i", "the columns of a table without widths are equal, not sized by their content"));

    private static Dictionary<(string Page, string Id), string> Known(params (string Page, string Ids, string Why)[] differences) =>
        differences.SelectMany(difference => difference.Ids.Split(' ').Select(id => (Key: (difference.Page, id), difference.Why)))
            .ToDictionary(known => known.Key, known => known.Why);

    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures", "browser");

    public static TheoryData<string> Pages()
    {
        using JsonDocument expected = Expected();
        return [.. expected.RootElement.EnumerateObject().Select(page => page.Name)];
    }

    private static JsonDocument Expected() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures, "expected.json")));

    [Theory]
    [MemberData(nameof(Pages))]
    public void APageIsLaidOutAsABrowserLaysItOut(string page)
    {
        using JsonDocument expected = Expected();
        using var rig = new ScriptedRig(800, 600);
        rig.Rig.Write("ui/" + page, File.ReadAllText(Path.Combine(Fixtures, page)));
        UiElement? document = rig.Ui.LoadDocument("res://ui/" + page);
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        rig.Frame();

        var different = new List<string>();
        var gone = s_known.Keys.Where(key => key.Page == page).ToHashSet();
        foreach (JsonProperty element in expected.RootElement.GetProperty(page).EnumerateObject())
        {
            float[] wanted = [.. element.Value.EnumerateArray().Select(number => number.GetSingle())];
            UiElement? found = document.ById(element.Name);
            (float x, float y, float width, float height) = found?.Rect() ?? default;
            float[] actual = [x, y, width, height];
            if (found is not null && wanted.Zip(actual).All(pair => Math.Abs(pair.First - pair.Second) <= 1.0f))
            {
                continue;
            }

            if (!gone.Remove((page, element.Name)) && !s_known.ContainsKey((page, element.Name)))
            {
                different.Add($"{element.Name}: browser {Text(wanted)}, here {(found is null ? "no element" : Text(actual))}");
            }
        }

        Assert.True(different.Count == 0, page + "\n" + string.Join("\n", different));
        Assert.True(gone.Count == 0, "no longer different: " + string.Join(", ", gone));
    }

    private static string Text(float[] rect) => string.Join(' ', rect.Select(number => number.ToString("0.##", CultureInfo.InvariantCulture)));
}
