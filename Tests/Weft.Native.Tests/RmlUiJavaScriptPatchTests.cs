using System;
using System.Diagnostics;
using Xunit;

namespace Weft.Native.Tests;

/// <summary>One test for each patch of QuickJS (Native/rmlui/quickjs-patches) that a test can show, through the pages that run it.</summary>
public sealed unsafe partial class RmlUiSmokeTests
{
    // Runs the script in a page and returns what it left in `result` (a string, or what it threw).
    private string Script(string code)
    {
        ArContextCreateOnce();
        ulong document = Load(_context, "<!DOCTYPE html><body><p id=\"out\"></p><script>var result = ''; try {\n" + code
            + "\n} catch (e) { result = e.name } document.getElementById('out').setAttribute('r', String(result));</script></body>");
        return Attribute(ById(document, "out"), "r");
    }

    private Native.RmlUi.ArContext* _context;

    private void ArContextCreateOnce()
    {
        if (_context == null)
        {
            _context = Context();
        }
    }

    // Loads a page whose script never ends by itself, and expects the time limit to end it soon.
    private void Stops(string setup, string step)
    {
        Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 200, 0);
        try
        {
            var watch = Stopwatch.StartNew();
            Script(setup + "; for (;;) { " + step + " }");
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1500), $"took {watch.Elapsed.TotalMilliseconds} ms");
            Assert.Contains(_state.Log, m => m.Contains("more than 200 ms", StringComparison.Ordinal) || m.Contains("may use", StringComparison.Ordinal));
        }
        finally
        {
            Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 0, 0);
        }
    }

    [Fact]
    public void BuiltInsThatUpstreamNeverInterruptsAreStopped() => Stops("const o = { length: 2 ** 32 }", "Array.prototype.join.call(o, '');");

    [Fact]
    public void ABigIntHasASizeAtWhichItIsQuick() =>
        Assert.Equal("true,RangeError", Script("const ok = (1n << 65000n) > 0n; try { 1n << 100000n } catch (e) { result = [ok, e.name] }"));

    [Fact]
    public void ManyLongComparisonsAreStopped() => Stops("const s = ' '.repeat(2e7), t = ' '.repeat(2e7)", "eval('s === t;'.repeat(5000));");

    [Fact]
    public void ALongPatternIsSearchedInTimeAndRight()
    {
        Stops("const s = 'a'.repeat(2e7), p = 'a'.repeat(5e6) + 'b'", "s.indexOf(p);");
        // Against a search written in the page, over strings of few letters, where a pattern nearly matches in many places.
        // The comparison is many searches in one run: more than the usual limit on a slow machine, and not what is tested here.
        Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 10_000, 10_000);
        try
        {
            Assert.Equal("0", Script("""
                let seed = 7, wrong = 0;
                const random = n => (seed = (seed * 48271) % 2147483647) % n;
                const make = (length, letters) => Array.from({ length }, () => letters[random(letters.length)]).join('');
                const first = (s, p, from) => { for (let i = from; i + p.length <= s.length; i++) if (s.substr(i, p.length) === p) return i; return -1; };
                const last = (s, p, from) => { for (let i = Math.min(from, s.length - p.length); i >= 0; i--) if (s.substr(i, p.length) === p) return i; return -1; };
                for (let round = 0; round < 3000; round++) {
                    const letters = round % 3 === 0 ? 'a\u0100' : round % 3 === 1 ? 'ab' : 'abc';
                    const s = make(random(80), letters);
                    const at = random(s.length + 1);
                    const p = round % 2 ? s.substr(at, 9 + random(20)) : make(9 + random(8), round % 5 ? letters : 'ab');
                    const from = random(90);
                    if (p.length && (s.indexOf(p, from) !== first(s, p, from) || s.lastIndexOf(p, from) !== last(s, p, from)))
                        wrong++;
                }
                result = wrong;
                """));
        }
        finally
        {
            Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 0, 0);
        }
    }

    [Fact]
    public void CombiningMarksAreOrderedInTimeAndAStringTooLongIsRefused()
    {
        Assert.Equal("true,true,RangeError", Script("""
            const marks = '\u0301\u0323'.repeat(5000);
            const out = ('a' + marks).normalize('NFD');
            result = [out === 'a' + '\u0323'.repeat(5000) + '\u0301'.repeat(5000), ('q\u0307\u0323').normalize('NFC') === 'q\u0323\u0307'];
            try { 'a'.repeat(3e5).normalize() } catch (e) { result.push(e.name) }
            """));
    }

    [Fact]
    public void APageThatRunsOutOfMemoryWhileItCompilesDoesNotCrash()
    {
        // Every limit just under the one that is enough: the memory runs out near the end of a long compile, where the parser used to
        // pop a scope that it had not pushed and read before its array.
        const string Long = "const x = {}; eval('x' + '?.a'.repeat(400) + ';' + 'if (x) { x?.b }'.repeat(40)); result = 'ran';";
        try
        {
            ulong least = 64 << 10, enough = 16 << 20;
            while (enough - least > 512)
            {
                ulong middle = least + (enough - least) / 2;
                Native.RmlUi.Rml.SetJavascriptLimits(middle, 0, 10_000, 10_000);
                if (Script(Long) == "ran")
                {
                    enough = middle;
                }
                else
                {
                    least = middle;
                }
            }

            for (ulong limit = enough; limit > enough - (96 << 10); limit -= 512)
            {
                Native.RmlUi.Rml.SetJavascriptLimits(limit, 0, 10_000, 10_000);
                Script(Long);
            }
        }
        finally
        {
            Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 0, 0);
        }
    }

    [Fact]
    public void ASourceTooLongToCompileIsRefused()
    {
        // Making a string of 5 MiB can take longer than the usual time limit on a busy machine.
        Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 10_000, 10_000);
        try
        {
            Assert.Equal("RangeError", Script("eval(' '.repeat(5 << 20) + '1'); result = 'ran';"));
        }
        finally
        {
            Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 0, 0);
        }
    }

    [Fact]
    public void ALargeFunctionWithoutShortJumpsRunsRightAndOneThatDoesNotFitFailsCleanly()
    {
        // More time than the usual limit, which a slow machine needs for this and which is not what is tested here.
        Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 10_000, 10_000);
        Assert.Equal("5000", Script("result = Function('let n = 0, x = 1;' + 'if (x) { n++; }'.repeat(5000) + 'return n;')();"));
        Native.RmlUi.Rml.SetJavascriptLimits(6 << 20, 0, 1000, 0);
        try
        {
            foreach (int count in new[] { 20000, 40000, 60000, 80000, 100000 })
            {
                string outcome = Script($"const x = {{}}; eval('x' + '?.a'.repeat({count}) + ';' + 'if (x) {{ x?.b }}'.repeat({count} / 10)); result = 'ran';");
                // "<none>": there was no memory left to say what happened.
                Assert.True(outcome is "ran" or "InternalError" or "SyntaxError" or "" or "<none>", outcome);
            }
        }
        finally
        {
            Native.RmlUi.Rml.SetJavascriptLimits(0, 0, 0, 0);
        }
    }

    [Fact]
    public void APageHasNoSharedMemory() => Assert.Equal("undefined,undefined", Script("result = [typeof SharedArrayBuffer, typeof Atomics]"));
}
