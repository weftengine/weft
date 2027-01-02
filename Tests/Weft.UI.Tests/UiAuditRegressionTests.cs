using System;
using System.Linq;
using Xunit;

namespace Weft.UI.Tests;

[Collection("gpu")]
public sealed class UiAuditRegressionTests
{
    private static UiElement Load(ScriptedRig rig, string html, string name = "ui/audit.html")
    {
        rig.Rig.Write(name, "<!DOCTYPE html>" + html);
        UiElement? document = rig.Ui.LoadDocument("res://" + name);
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    // B-02: eval() / new Function() with >4 MiB source throws RangeError and does not bypass the memory limit.
    [Fact]
    public void EvalAndFunctionRejectOversizedSource()
    {
        using var rig = new ScriptedRig();
        UiElement doc = Load(rig, """
            <body>
              <div id="out"></div>
              <script>
                const big = "var x = 1;" + " ".repeat(4 * 1024 * 1024 + 64);
                let evalThrew = false;
                let fnThrew = false;
                try { eval(big); } catch (e) { evalThrew = e instanceof RangeError; }
                try { new Function(big); } catch (e) { fnThrew = e instanceof RangeError; }
                document.getElementById("out").textContent = evalThrew + "," + fnThrew;
              </script>
            </body>
            """);

        Assert.Equal("true,true", doc.ById("out")!.InnerHtml);
    }

    // B-03: { once: true } + re-entrant removeEventListener inside InvokeListening (DOM + custom events) without UAF,
    // and AbortController.abort() cleans up listeners and allows subsequent { signal } registrations.
    [Fact]
    public void ReentrantRemoveListenerAndAbortSignalDoNotUafOrLeak()
    {
        using var rig = new ScriptedRig();
        UiElement doc = Load(rig, """
            <body>
              <div id="target"></div>
              <div id="out"></div>
              <script>
                const el = document.getElementById("target");
                let calls = 0;
                function second() { calls++; }
                el.addEventListener("custom-ev", () => {
                  calls++;
                  el.removeEventListener("custom-ev", second);
                }, { once: true });
                el.addEventListener("custom-ev", second);
                el.dispatchEvent(new CustomEvent("custom-ev"));
                el.dispatchEvent(new CustomEvent("custom-ev"));

                const ac1 = new AbortController();
                el.addEventListener("click", () => { calls++; }, { signal: ac1.signal });
                ac1.abort();
                const ac2 = new AbortController();
                el.addEventListener("click", () => { calls += 10; }, { signal: ac2.signal });
                el.dispatchEvent(new Event("click"));
                ac2.abort();

                document.getElementById("out").textContent = String(calls);
              </script>
            </body>
            """);

        Assert.Equal("11", doc.ById("out")!.InnerHtml);
    }

    // B-04: Re-entrant game.post handler that closes the document interrupts the running JS cleanly without crashing.
    [Fact]
    public void ReentrantGamePostClosingDocumentInterruptsCleanly()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/close.html", """
            <!DOCTYPE html>
            <body>
              <script type="text/luau">
                document:on_post("close-now", function()
                  document:close()
                end)
              </script>
              <script>
                game.post("close-now", {});
                document.body.setAttribute("data-after", "1");
              </script>
            </body>
            """);

        UiElement? doc = rig.Ui.LoadDocument("res://ui/close.html");
        doc?.Show();
        rig.Frame();
    }

    // B-05: Deeply nested :not(:not(...)) (>300 levels) in CSS does not stack-overflow.
    [Fact]
    public void DeeplyNestedNotSelectorDoesNotStackOverflow()
    {
        using var rig = new ScriptedRig();
        string open = string.Concat(Enumerable.Repeat(":not(", 350));
        string close = string.Concat(Enumerable.Repeat(")", 350));
        UiElement doc = Load(rig, "<head><style>div" + open + "span" + close + " { width: 42px; }</style></head><body><div id=\"a\" style=\"width: 10px; height: 10px;\"></div></body>");

        Assert.InRange(Math.Abs(10f - doc.ById("a")!.Rect().Width), 0, 0.6f);
    }

    // B-06: Repeated nested innerHTML respects ancestor depth limit (kMaxDepth).
    [Fact]
    public void NestedInnerHtmlRespectsAncestorDepthLimit()
    {
        using var rig = new ScriptedRig();
        UiElement doc = Load(rig, """
            <body>
              <div id="root"></div>
              <div id="out"></div>
              <script>
                let cur = document.getElementById("root");
                let depth = 0;
                try {
                  for (let i = 0; i < 600; i++) {
                    cur.innerHTML = "<div></div>";
                    cur = cur.firstElementChild;
                    if (!cur) break;
                    depth++;
                  }
                } catch (e) {}
                document.getElementById("out").textContent = String(depth <= 512);
              </script>
            </body>
            """);

        Assert.Equal("true", doc.ById("out")!.InnerHtml);
    }

    // H-02: append_child / insert_before rejects building a DOM tree deeper than 256.
    [Fact]
    public void AppendChildRejectsDomTreeDeeperThan256()
    {
        using var rig = new ScriptedRig();
        UiElement doc = rig.Ui.CreateDocument()!;
        doc.Show();
        UiElement cur = doc;
        int count = 0;
        for (int i = 0; i < 300; i++)
        {
            if (doc.CreateElement("div") is not { } child || cur.AppendChild(child) is null)
            {
                break;
            }
            cur = child;
            count++;
        }
        rig.Frame();

        Assert.True(count <= 256);
    }

    // H-08 / H-12 / H-14: hsl(1e308turn ...), animation-iteration-count: NaN, RootFontSize physical units, and calc(min(10px, 0/0 * 1px)).
    [Fact]
    public void CssMathAndPhysicalUnitsAreSafe()
    {
        using var rig = new ScriptedRig();
        UiElement doc = Load(rig, """
            <head>
              <style>
                html { font-size: 12pt; }
                @keyframes pulse { from { opacity: 1; } to { opacity: 0.5; } }
              </style>
            </head>
            <body>
              <div id="a" style="width: 1rem; height: calc(min(10px, (0 / 0) * 1px)); color: hsl(1e308turn 50% 50%); animation: pulse 1s NaN;"></div>
            </body>
            """);

        // 12pt = 16px
        Assert.InRange(Math.Abs(16f - doc.ById("a")!.Rect().Width), 0, 0.6f);
    }

    // H-09: CSS Grid item with width: calc(50% - 10px) resolves to expected pixel width.
    [Fact]
    public void GridItemSupportsCalcWidth()
    {
        using var rig = new ScriptedRig();
        UiElement doc = Load(rig, """
            <body>
              <div style="display: grid; grid-template-columns: 200px; width: 200px;">
                <div id="item" style="justify-self: start; width: calc(50% - 10px); height: 20px;"></div>
              </div>
            </body>
            """);

        // 50% of 200px - 10px = 90px
        Assert.InRange(Math.Abs(90f - doc.ById("item")!.Rect().Width), 0, 0.6f);
    }
}
