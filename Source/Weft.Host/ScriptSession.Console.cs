using System;
using Weft.Scripting;

namespace Weft.Host;

public sealed partial class ScriptSession
{
    // What a line gives, as a person reads it: a text in quotes inside a table, a table with its first entries one level deep, everything else as tostring has it.
    private const string ConsoleHeader = """
        local function show(value, inside)
            if type(value) == "string" then return if inside then string.format("%q", value) else value end
            if type(value) ~= "table" or inside or (getmetatable(value) and getmetatable(value).__tostring) then return tostring(value) end
            local parts, more = {}, 0
            for k, v in value do
                if #parts == 32 then more += 1 continue end
                table.insert(parts, if type(k) == "number" then show(v, true) else `{tostring(k)} = {show(v, true)}`)
            end
            if more > 0 then table.insert(parts, `and {more} more`) end
            return "{ " .. table.concat(parts, ", ") .. " }"
        end
        local results = table.pack((function(...)
        """;

    private const string ConsoleFooter = """

        end)())
        for i = 1, results.n do results[i] = show(results[i]) end
        return table.concat(results, "  ")
        """;

    private ScriptOwner? _console;

    /// <summary>
    /// Runs a line of Luau in the game, as a console does: with the globals and the packages the scripts of the game have, as an owner of its own (<c>console</c>). An expression gives its value (<c>world:lookup("Fox")</c>); anything
    /// else is run as it is, and what it returns is its value. A line that does not compile, fails or does not end in time is a <see cref="ScriptException"/>.
    /// </summary>
    /// <param name="line">The code. It has its locals to itself: what the next line should see goes into a global.</param>
    /// <returns>The values the line gives, as text; empty when it gives none.</returns>
    public string RunConsoleLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _console ??= _vm.CreateOwner("console", isMod: false);
        string head = ConsoleHeader.ReplaceLineEndings(" "); // on one line, so that a message names line 1
        try
        {
            return Text(_vm.ExecuteLine(_console, "=console", head + " return " + line + ConsoleFooter));
        }
        catch (ScriptException problem) when (problem.Kind == ScriptErrorKind.Compile)
        {
            return Text(_vm.ExecuteLine(_console, "=console", head + " " + line + ConsoleFooter));
        }

        static string Text(System.Collections.Generic.IReadOnlyList<Weft.Reflection.Value> values) => values.Count > 0 ? values[0].ToStringValue() : "";
    }
}
