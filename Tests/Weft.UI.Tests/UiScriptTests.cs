using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>A UI system with a Luau VM behind it, as the runtime has them: the VM sees <c>ui</c>, and documents run their scripts in it.</summary>
internal sealed class ScriptedRig : IDisposable
{
    private sealed class Sink(List<string> errors) : ILogSink
    {
        public void Write(in LogEntry entry)
        {
            if (entry.Level >= LogLevel.Warning)
            {
                errors.Add($"{entry.Category}: {entry.Message}");
            }
        }
    }

    private readonly Sink _sink;

    public ScriptedRig(int width = 200, int height = 100, Func<ScriptOwner, string, bool, bool>? canAccessFile = null)
    {
        Rig = new UiRig(width, height);
        Vm = new LuauVm(new LuauVmOptions
        {
            Files = new VfsScriptFiles(Rig.Files),
            FileSystem = Rig.Files,
            CanAccessFile = canAccessFile,
            Output = (_, text, _) => Output.Add(text),
        });
        Vm.AddRoot("res://");
        Rig.Ui.Adopt();
        Rig.Ui.ScriptEnvironments = Vm;
        Vm.SetGlobal("ui", Rig.Ui);
        _sink = new Sink(Problems);
        Log.AddSink(_sink);
    }

    public UiRig Rig { get; }

    public LuauVm Vm { get; }

    public UiSystem Ui => Rig.Ui;

    /// <summary>What scripts printed.</summary>
    public List<string> Output { get; } = [];

    /// <summary>Warnings and errors the engine logged while the rig lived.</summary>
    public List<string> Problems { get; } = [];

    public IReadOnlyList<Value> Run(string source) => Vm.Execute(Vm.BaseOwner, "=test", source);

    public void Frame() => Ui.Update(0.016f);

    /// <summary>Moves the pointer to the middle of the element and clicks.</summary>
    public void Click(UiElement element)
    {
        (float x, float y, float width, float height) = element.Rect();
        Ui.MouseMove((int)(x + (width / 2)), (int)(y + (height / 2)));
        Ui.MouseButton(0, true);
        Ui.MouseButton(0, false);
    }

    public void Dispose()
    {
        Log.RemoveSink(_sink);
        Vm.Dispose();
        Rig.Dispose();
    }
}

[Collection("gpu")]
public sealed class UiScriptTests
{
    [Fact]
    public void AModelIsClosedByAHandlerOfItsOwnEvent()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local model
            model = ui:open_data_model("m", { n = 1, go = function() model:close() end })
            local d = ui:load_document_text("<rml><body data-model='m'><div id='b' style='width: 50px; height: 50px' data-event-click='go(); n = n + 1; go()'>{{n}}</div></body></rml>")
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        rig.Click(document.ById("b")!);
        rig.Frame();
        rig.Click(document.ById("b")!);
        rig.Frame();
        Assert.Equal("1", document.ById("b")!.InnerRml);
        rig.Run("print(ui:open_data_model('m', { n = 2 }) ~= nil)");
        Assert.Equal(["true"], rig.Output);
    }

    /// <summary>Files that cannot be read, in a way that is not one of the usual ones.</summary>
    private sealed class BrokenSource : IFileSource
    {
        public string Description => "broken";

        public FileKind Kind(string path) => FileKind.File;

        public byte[] ReadAllBytes(string path) => throw new System.IO.InvalidDataException("the data is damaged");

        public System.IO.Stream OpenRead(string path) => throw new System.IO.InvalidDataException("the data is damaged");

        public void List(string directory, List<(string Name, FileKind Kind)> into)
        {
        }
    }

    private sealed class NoEnvironments : IScriptEnvironments
    {
        public object BaseOwner => this;

        public ScriptEnvironment Create() => throw new ValueException("not enough memory");

        public bool CanRead(object owner, string path) => true;

        public object? OwnerOfFile(string path) => this;
    }

    [Fact]
    public void ADocumentThatCannotBeReadIsAProblemAndNotTheEndOfTheProcess()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Files.Mount("broken://", new BrokenSource());
        Assert.Null(rig.Ui.LoadDocument("broken://x.rml"));
        rig.Run("ui:load_document_text(\"<rml><head><script src='broken://x.luau'></script><link type='text/rcss' href='broken://x.rcss'/></head><body/></rml>\")");
        Assert.Contains(rig.Problems, p => p.Contains("broken://x.rml cannot be read: the data is damaged"));
        Assert.Contains(rig.Problems, p => p.Contains("the script broken://x.luau failed: the data is damaged"));
    }

    [Fact]
    public void ADocumentWhoseScriptsCannotHaveAnEnvironmentLoadsWithoutThem()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("x.luau", "print('no')");
        rig.Ui.ScriptEnvironments = new NoEnvironments();
        Assert.NotNull(rig.Ui.LoadDocumentText("<rml><head><script src='res://x.luau'></script></head><body/></rml>"));
        Assert.Contains(rig.Problems, p => p.Contains("the script res://x.luau failed: not enough memory"));
    }

    [Fact]
    public void AModelThatIsClosedLeavesNothingBehind()
    {
        using var rig = new ScriptedRig();
        const string OpenAndClose = """
            local model = ui:open_data_model("m", { list = { 1, 2, 3 }, go = function() end })
            local d = ui:load_document_text("<rml><body data-model='m'><p data-for='n : list'>{{n}}</p></body></rml>")
            d:show()
            ui:update(0.016)
            model:close()
            d:close()
            ui:update(0.016)
            """;
        for (int i = 0; i < 20; i++)
        {
            rig.Run(OpenAndClose);
        }

        Assert.Equal((0, 0), rig.Ui.DataModelEntries);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AChangeHandlerReplacesTheFormItIsIn()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<rml><body><div id='form'><input id='f' type='text' style='width: 100px; height: 20px'/></div></body></rml>")
            d:show()
            field = d:by_id("f")
            field:listen("change", function() d:by_id("form").inner_rml = "<p id='done'>done</p>" print(field.is_alive, d:by_id("done").is_alive) end)
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        document.ById("f")!.Focus();
        rig.Ui.Text("x");
        rig.Frame();
        rig.Ui.Text("y");
        rig.Frame();
        Assert.Equal(["false\ttrue"], rig.Output);
        Assert.Equal("done", document.ById("done")!.InnerRml);
    }

    [Fact]
    public void AnElementDestroysItselfWhenItsTransitionEnds()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<rml><head><style>#t { width: 10px; height: 10px; transition: width 0.05s linear-in; } #t.on { width: 90px; }</style></head><body><div id='t'></div></body></rml>")
            d:show()
            ui:update(0.016)
            local t = d:by_id("t")
            t:listen("transitionend", function() t:destroy_element() print("ended") end)
            t.class_name = "on"
            return d
            """)[0].ToObject<UiElement>();
        for (int i = 0; i < 10; i++)
        {
            rig.Frame();
        }

        Assert.Equal(["ended"], rig.Output);
        Assert.Null(document.ById("t"));
    }

    [Fact]
    public void AnInputChangesItsTypeInItsOwnChangeHandler()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<rml><body><input id='f' type='text' value='4' style='width: 100px; height: 20px'/></body></rml>")
            d:show()
            local f = d:by_id("f")
            f:listen("change", function() f:set_attribute("type", "range") end)
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        document.ById("f")!.Focus();
        rig.Ui.Text("2");
        rig.Frame();
        rig.Frame();
        Assert.Contains("range", document.ById("f")!.ClassName);
    }

    [Fact]
    public void ThePartsThatAControlIsMadeOfStay()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<rml><body><select id='s' style='display: block; width: 100px; height: 20px'><option value='1'>one</option><option id='two' value='2'>two</option></select></body></rml>")
            d:show()
            d:by_id("s"):listen("click", function(e) if e.target.tag ~= "option" then local part = e.target part:destroy_element() part.inner_rml = "x" print(part.tag, part.is_alive, part.inner_rml == "x") end end)
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        rig.Click(document.ById("s")!);
        rig.Frame();
        Assert.Equal(["selectarrow\ttrue\tfalse"], rig.Output);
    }

    [Fact]
    public void AScriptRemovesARowOfALoop()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local items = { "a", "b", "c" }
            local model = ui:open_data_model("m", { items = items })
            local d = ui:load_document_text("<rml><body data-model='m'><div id='host'><p data-for='i : items'>{{i}}</p></div></body></rml>")
            d:show()
            d:by_id("host"):listen("click", function()
                if #items == 3 then table.remove(items) table.remove(items) else table.insert(items, "z") end
                model:dirty("items")
            end)
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        UiElement host = document.ById("host")!;
        host.Child(1)!.DestroyElement();
        host.Click();
        rig.Frame();
        Assert.Equal("a", host.Child(0)!.InnerRml);
        host.Click();
        rig.Frame();
        Assert.Equal("z", host.Child(1)!.InnerRml);
    }

    [Fact]
    public void AnUpdateInsideAHandlerDoesNothing()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<rml><body><div id='b' style='width: 50px; height: 50px'></div></body></rml>")
            d:show()
            d:by_id("b"):listen("click", function() print("click", ui:update(1)) end)
            ui:on_update(function() print("update", ui:update(1)) end)
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        rig.Click(document.ById("b")!);
        Assert.Equal(["update\tfalse", "click\tfalse"], rig.Output);
        Assert.Equal(0.016, rig.Ui.Time, 5);
        Assert.Equal(2, rig.Problems.Count);
    }

    [Fact]
    public void AScriptInTheHeadDefinesFunctionsThatTheDocumentsAttributesCall()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local doc = ui:load_document_text([[
            <rml><head>
              <script>
                clicks = 0
                function bump(element, event)
                  clicks = clicks + 1
                  print("bump", element.id, event.type, document.tag)
                end
              </script>
            </head><body>
              <div id="button" style="width: 100px; height: 40px" onclick="bump(element, event)"></div>
            </body></rml>]])
            doc:show()
            return doc
            """)[0].ToObject<UiElement>();
        rig.Frame();

        rig.Click(document.ById("button")!);
        rig.Click(document.ById("button")!);

        Assert.Equal(["bump\tbutton\tclick\tbody", "bump\tbutton\tclick\tbody"], rig.Output);
        Assert.Empty(rig.Problems);
        Assert.Equal(1, rig.Ui.ScriptedDocuments);
    }

    [Fact]
    public void AnAttributeAnotherScriptWritesRunsAsThatScriptAndNotAsTheDocumentsOwner()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text([[<rml><head><script>function secret() print("base ran") end</script></head>
              <body><div id="host" style="width: 100px; height: 100px"></div></body></rml>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("shared_doc", document);
        rig.Frame();

        // A mod puts an onclick into the base game's document. The handler is the mod's own code: the base document's functions are not in its globals.
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", """shared_doc:by_id("host").inner_rml = [[<div id="x" style="width: 50px; height: 50px" onclick="print('mod ran'); secret()"></div>]]""");
        rig.Frame();
        rig.Click(document.ById("x")!);

        Assert.Equal(["mod ran"], rig.Output);
        Assert.Contains(rig.Problems, p => p.Contains("attempt to call a nil value", StringComparison.Ordinal)); // secret() is nil for the mod
    }

    [Fact]
    public void ADocumentSaysItHasLoadedAndItsBodyIsThereByThen()
    {
        using var rig = new ScriptedRig();
        rig.Run("""
            ui:load_document_text([[<rml><head><script>
                print("head", document:by_id("later") == nil)
                document:listen("load", function() print("loaded", document:by_id("later") ~= nil) end)
            </script></head><body><div id="later"></div></body></rml>]])
            """);

        Assert.Equal(["head\ttrue", "loaded\ttrue"], rig.Output);
    }

    [Fact]
    public void ADocumentsFunctionsAreItsOwnAndAnotherDocumentDoesNotSeeThem()
    {
        using var rig = new ScriptedRig();
        IReadOnlyList<Value> documents = rig.Run("""
            local a = ui:load_document_text("<rml><head><script>function who() return 'a' end</script></head><body><div id='x' style='width: 50px; height: 50px' onclick=\"print(who())\"></div></body></rml>")
            local b = ui:load_document_text("<rml><head><script>function who() return 'b' end</script></head><body><div id='x' style='width: 50px; height: 50px' onclick=\"print(who())\"></div></body></rml>")
            a:hide()
            b:show()
            return a, b
            """);
        UiElement b = documents[1].ToObject<UiElement>();
        rig.Frame();

        rig.Click(b.ById("x")!);
        Assert.Equal(["b"], rig.Output);
    }

    [Fact]
    public void AnExternalScriptIsReadFromTheFileSystemAndRequiresRelativeToItself()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/helper.luau", "return { greet = function(name) return 'hello ' .. name end }");
        rig.Rig.Write("ui/menu.luau", "local helper = require('./helper')\nfunction greet() print(helper.greet('menu')) end\nprint('loaded')");
        rig.Rig.Write("ui/menu.rml", "<rml><head><script src=\"menu.luau\"/></head><body><div id=\"b\" style=\"width: 50px; height: 50px\" onclick=\"greet()\"></div></body></rml>");

        UiElement document = rig.Run("local d = ui:load_document('res://ui/menu.rml'); d:show(); return d")[0].ToObject<UiElement>();
        rig.Frame();
        rig.Click(document.ById("b")!);

        Assert.Equal(["loaded", "hello menu"], rig.Output);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ABrokenScriptOrHandlerIsLoggedAndDoesNotStopTheDocument()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text([[<rml><head><script>this is not luau</script><script>print("second ran")</script></head>
              <body><div id="b" style="width: 50px; height: 50px" onclick="error('boom')"></div><div id="c" style="width: 50px; height: 50px" onclick="((("></div></body></rml>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        rig.Click(document.ById("b")!);
        rig.Click(document.ById("c")!);

        Assert.Equal(["second ran"], rig.Output);
        Assert.Contains(rig.Problems, p => p.Contains("script", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("boom", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("does not compile", StringComparison.Ordinal));
    }

    /// <summary>The ways a mod can have the UI make its markup later, when no script is calling. Each gives an element "evil" in the document of the base game.</summary>
    [Theory]
    [InlineData("""host.inner_rml = "<div data-model='evil'><div data-for='i : items' id='evil' class='box' onclick='try()'/></div>" """)]
    [InlineData("""host.inner_rml = "<div data-model='evil'><div data-for='i : items'><div id='evil' class='box' onclick='try()'/></div></div>" """)]
    [InlineData("""host.inner_rml = "<div data-model='evil'><div data-rml='html'/></div>" """)]
    [InlineData("""host.inner_rml = "<div data-model='evil'><div id='evil' class='box' data-attr-onclick='code'/></div>" """)]
    [InlineData("""local rows = game:by_id("rows") rows.parent:remove(rows) host.inner_rml = "<div data-model='evil'/>" host:child(0):append(rows)""")] // the game's own data-rml, over the mod's model
    [InlineData("""local e = game:create_element("div") e:set_attribute("data-rml", "html") host.inner_rml = "<div data-model='evil'/>" host:child(0):append(e)""")]
    [InlineData("""host.inner_rml = "<head><script>try()</script></head><div id='evil' class='box'/>" """)]
    [InlineData("""host.inner_rml = "<head><script src='res://ui/mod.luau'/></head><div id='evil' class='box'/>" """)]
    public void WhatAModWritesIntoADocumentOfTheGameIsAlwaysTheMods(string write)
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, path, _) => !owner.IsMod || path == "res://ui/mod.luau");
        rig.Rig.Write("ui/mod.luau", "try()");
        UiElement document = rig.Run("""
            function try() print("as the game", fs.exists("res://ui/mod.luau")) end
            local d = ui:load_document_text([[<rml><head><style>.box { width: 50px; height: 50px; } #rows { width: 60px; height: 60px; }</style>
                <script>function try() print("in the document of the game") end</script></head>
                <body><div id="host" style="width: 100px; height: 100px"/><div id="rows"><div data-rml="html"/></div></body></rml>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("game", document);
        rig.Frame();
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", $$"""
            evil = { items = { 1 }, code = "try()", html = "<div id='evil' class='box' onclick='try()'/>" }
            ui:open_data_model("evil", evil)
            local host = game:by_id("host")
            {{write}}
            """);
        rig.Frame();
        rig.Frame();

        UiElement? evil = document.ById("evil");
        Assert.NotNull(evil);
        rig.Click(evil);
        rig.Frame();

        Assert.Empty(rig.Output); // the mod has no function try()
        Assert.Contains(rig.Problems, p => p.Contains("attempt to call a nil value", StringComparison.Ordinal));
    }

    [Fact]
    public void AModsOwnDocumentIsTheModsWhenItsFirstHandlerRuns()
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, path, _) => !owner.IsMod);
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        UiElement document = rig.Vm.Execute(mod, "=mod", """
            ui:open_data_model("mine", { items = { 1 } })
            local d = ui:load_document_text([[<rml><body data-model="mine"><div data-for="i : items" id="b" style="width: 50px; height: 50px" onclick="print(fs.write_text('user://stolen.txt', 'x'))"/></body></rml>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        rig.Frame();
        rig.Click(document.ById("b")!);

        Assert.Equal(["nil\tuser://stolen.txt: access denied"], rig.Output);
    }

    /// <summary>A mod may not see a file through the UI that it may not read, also when the game has loaded it already.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AModSeesOnlyTheFilesItMayRead(bool loadedByTheGame)
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, path, _) => !owner.IsMod || !path.Contains("secret", StringComparison.Ordinal));
        foreach (string name in new[] { "secret", "open" })
        {
            rig.Rig.Write($"ui/{name}.rml", "<rml><body><p id='text'>words</p></body></rml>");
            rig.Rig.Write($"ui/{name}.rcss", "#b { display: block; width: 77px; height: 10px; }");
            rig.Rig.Write($"ui/{name}_page.rml", $"<template name='{name}' content='c'><head></head><body><p id='text'>words</p><div id='c'/></body></template>");
            rig.Rig.Write($"ui/{name}.png", Png.Encode(23, 11, new byte[23 * 11 * 4]));
            rig.Rig.Write($"ui/{name}.ttf", "not a font");
        }

        const string Look = """
            function look(name)
                local seen = {}
                local file = "res://ui/" .. name
                local loaded = ui:load_document(file .. ".rml")
                seen[1] = loaded and loaded:by_id("text") and "document" or "-"

                local styled = ui:load_document_text("<rml><head><link type='text/rcss' href='" .. file .. ".rcss'/></head><body><div id='b'/></body></rml>")
                local templated = ui:load_document_text("<rml><head><link type='text/template' href='" .. file .. "_page.rml'/></head><body template='" .. name .. "'></body></rml>")
                local pictured = ui:load_document_text("<rml><body><img id='i' src='" .. file .. ".png' style='position: absolute'/><img id='j' style='position: absolute'/></body></rml>")
                pictured:by_id("j"):set_attribute("src", file .. ".png")
                styled:show() templated:show() pictured:show()
                ui:update(0.01)
                local function width(d, id) local x, y, w = d:by_id(id):rect() return w end
                seen[2] = width(styled, "b") == 77 and "style" or "-"
                seen[3] = templated:by_id("text") and "template" or "-"
                seen[4] = width(pictured, "i") == 23 and "image" or "-"
                seen[5] = width(pictured, "j") == 23 and "image" or "-"
                print(table.concat(seen, " "))
            end
            """;
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        if (loadedByTheGame)
        {
            rig.Run(Look + " look('secret')");
            Assert.Equal(["document style template image image"], rig.Output);
            rig.Output.Clear();
        }

        rig.Vm.Execute(mod, "=mod", Look + " look('open') look('secret')");
        Assert.Equal(["document style template image image", "- - - - -"], rig.Output);

        // An image in a style, on an element of the mod's and on one of the game's; and a font.
        rig.Problems.Clear();
        rig.Vm.SetGlobal("game", rig.Run("local d = ui:load_document_text(\"<rml><body><div id='host' style='width: 20px; height: 20px'/><img id='i'/></body></rml>\") d:show() return d")[0].ToObject<UiElement>());
        rig.Vm.Execute(mod, "=mod", """
            game:by_id("host").inner_rml = "<div style='width: 5px; height: 5px; decorator: image(res://ui/secret.png)'/>"
            game:by_id("host"):set_property("decorator", "image(res://ui/secret.png cover)")
            game:by_id("i"):set_attribute("src", "res://ui/secret.png")
            print(ui:load_font("res://ui/secret.ttf", "Secret"), ui:load_font("res://ui/open.ttf", "Open"))
            """);
        rig.Frame();
        Assert.Equal(3, rig.Problems.Count(p => p.Contains("ui/secret.png is not a file", StringComparison.Ordinal)));
        Assert.Equal(1, rig.Problems.Count(p => p.Contains("ui/secret.ttf is not a file", StringComparison.Ordinal)));
    }

    [Fact]
    public void AScriptFileTheOwnerMayNotReadIsRefused()
    {
        using var rig = new ScriptedRig(canAccessFile: (_, path, _) => !path.Contains("secret", StringComparison.Ordinal));
        rig.Rig.Write("ui/secret.luau", "print('should not run')");
        rig.Rig.Write("ui/open.luau", "print('ran')");
        rig.Run("""
            ui:load_document_text("<rml><head><script src='res://ui/secret.luau'/><script src='res://ui/open.luau'/></head><body></body></rml>")
            """);

        Assert.Equal(["ran"], rig.Output);
        Assert.Contains(rig.Problems, p => p.Contains("secret.luau", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosingADocumentEndsItsScripts()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("return ui:load_document_text('<rml><head><script>x = 1</script></head><body></body></rml>')")[0].ToObject<UiElement>();
        Assert.Equal(1, rig.Ui.ScriptedDocuments);
        document.Close();
        rig.Frame(); // RmlUi destroys an unloaded document at its next update
        Assert.Equal(0, rig.Ui.ScriptedDocuments);
    }

    // ---- Data models ----

    /// <summary>A model "stats" over a table, a document that shows it, and a function the test calls to change the table the way a script would.</summary>
    private sealed class StatsRig : IDisposable
    {
        public StatsRig()
        {
            Rig = new ScriptedRig();
            IReadOnlyList<Value> result = Rig.Run("""
                local stats
                stats = {
                    score = 5, name = "Ada", alive = true, player = { hp = 10 },
                    items = { { name = "sword", qty = 1 }, { name = "bow", qty = 2 } },
                    bought = {},
                    buy = function(event, amount, what) table.insert(stats.bought, `{amount} {what} {event.type}`) end,
                }
                local model = ui:open_data_model("stats", stats)
                local doc = ui:load_document_text([[
                <rml><body data-model="stats" style="width: 200px">
                  <div id="score">{{score}}</div>
                  <div id="hp">{{player.hp}}</div>
                  <div id="shown" data-if="alive" style="height: 10px">alive</div>
                  <div id="list"><div class="item" data-for="item : items">{{item.name}} x{{item.qty}}</div></div>
                  <div id="buy" style="width: 50px; height: 20px" data-event-click="buy(3, 'sword')"></div>
                  <input id="name" type="text" data-value="name"/>
                </body></rml>]])
                doc:show()
                local actions = {
                    hp = function(v) stats.player.hp = v end,
                    add_item = function(name, qty) table.insert(stats.items, { name = name, qty = qty }) end,
                    alive = function(v) stats.alive = v end,
                    name = function() return stats.name end,
                    bought = function() return table.concat(stats.bought, ";") end,
                    score = function() return stats.score end,
                }
                return doc, model, function(name, ...) return actions[name](...) end
                """);
            Document = result[0].ToObject<UiElement>();
            Model = result[1].ToObject<UiDataModel>();
            Act = result[2].ToFunction();
            Rig.Frame();
        }

        public ScriptedRig Rig { get; }

        public UiElement Document { get; }

        public UiDataModel Model { get; }

        public ScriptFunction Act { get; }

        public Value Do(string action, params Value[] arguments)
        {
            Span<Value> result = new Value[1];
            Act.Call([Value.String(action), .. arguments], result);
            return result[0];
        }

        public string Html(string id) => Document.ById(id)!.InnerRml;

        /// <summary>The rows of a data-for: its visible children (RmlUi keeps the template element, hidden).</summary>
        public List<string> Rows(string id)
        {
            UiElement parent = Document.ById(id)!;
            var rows = new List<string>();
            for (int i = 0; i < parent.ChildCount; i++)
            {
                UiElement child = parent.Child(i)!;
                if (child.IsVisible)
                {
                    rows.Add(child.InnerRml);
                }
            }

            return rows;
        }

        public void Dispose() => Rig.Dispose();
    }

    [Fact]
    public void ADataModelShowsTheTablesValuesAndFollowsChangesOnceTheyAreMarkedDirty()
    {
        using var stats = new StatsRig();
        Assert.Equal("5", stats.Html("score"));
        Assert.Equal("10", stats.Html("hp"));

        // The table is read when RmlUi needs a value: a change in a struct shows after Dirty on the whole.
        stats.Do("hp", Value.Float(25));
        stats.Rig.Frame();
        Assert.Empty(stats.Rig.Problems);
        Assert.Equal("10", stats.Html("hp")); // not yet: nobody said it changed
        stats.Model.Dirty("player");
        stats.Rig.Frame();
        Assert.Equal("25", stats.Html("hp"));

        // Set writes a top-level field and marks it dirty in one go.
        Assert.True(stats.Model.Set("score", Value.Float(9)));
        stats.Rig.Frame();
        Assert.Equal("9", stats.Html("score"));
        Assert.Equal(9.0, stats.Do("score").ToDouble());
        Assert.Empty(stats.Rig.Problems);
    }

    [Fact]
    public void DataIfAndDataForFollowTheTable()
    {
        using var stats = new StatsRig();
        Assert.True(stats.Document.ById("shown")!.IsVisible);
        Assert.Equal(["sword x1", "bow x2"], stats.Rows("list"));

        stats.Do("alive", Value.Bool(false));
        stats.Model.Dirty("alive");
        stats.Do("add_item", Value.String("axe"), Value.Float(3));
        stats.Model.Dirty("items");
        stats.Rig.Frame();

        Assert.False(stats.Document.ById("shown")!.IsVisible);
        Assert.Equal(["sword x1", "bow x2", "axe x3"], stats.Rows("list"));
    }

    [Fact]
    public void ADataEventCallsTheTablesFunctionWithTheEventAndTheExpressionsArguments()
    {
        using var stats = new StatsRig();
        stats.Rig.Click(stats.Document.ById("buy")!);
        Assert.Equal("3 sword click", stats.Do("bought").ToStringValue());
        Assert.Empty(stats.Rig.Problems);
    }

    [Fact]
    public void DataValueWritesWhatThePlayerTypesBackIntoTheTable()
    {
        using var stats = new StatsRig();
        UiElement input = stats.Document.ById("name")!;
        Assert.Equal("Ada", input.GetAttribute("value"));

        input.Focus();
        stats.Rig.Ui.Text("Bob");
        stats.Rig.Ui.Key(Weft.Native.RmlUi.ArKey.Return, true);
        stats.Rig.Ui.Key(Weft.Native.RmlUi.ArKey.Return, false);
        input.Blur(); // a text field says it changed when it loses the focus
        stats.Rig.Frame();

        Assert.Equal("BobAda", stats.Do("name").ToStringValue()); // typed at the start: the caret was there
    }

    [Fact]
    public void AModelClosesAndTheNameCanBeUsedAgainButNotWhileItIsOpen()
    {
        using var stats = new StatsRig();
        Assert.True(stats.Rig.Run("return ui:open_data_model('stats', { x = 1 })")[0].IsNil);
        Assert.Contains(stats.Rig.Problems, p => p.Contains("'stats' already", StringComparison.Ordinal));

        stats.Document.Close();
        stats.Rig.Frame();
        stats.Model.Close();
        Assert.False(stats.Model.IsOpen);

        UiDataModel reopened = stats.Rig.Run("return ui:open_data_model('stats', { x = 1 })")[0].ToObject<UiDataModel>();
        Assert.True(reopened.IsOpen);
    }
}

/// <summary>An editor that shows the game in a panel feeds the pointer itself and gates the keyboard: UiInput can be told to ignore the pointer and to take keys and text only when asked.</summary>
[Collection("gpu")]
public sealed unsafe class UiInputGateTests
{
    [Fact]
    public void TextAndKeysReachTheUiOnlyWhileTheGateIsOpenAndThePointerCanBeLeftToTheHost()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Sdl.SDL).Assembly, "SDL3");
        Weft.Platform.PlatformHost.Initialize("dummy");
        try
        {
            using var rig = new UiRig(200, 100);
            UiElement document = rig.Show("<rml><body><input id=\"field\" type=\"text\" style=\"width: 100px; height: 20px\"/><div id=\"hit\" style=\"width: 50px; height: 50px; margin-top: 30px\"/></body></rml>");
            var clicks = new Handler(_ => { });
            document.ById("hit")!.Listen("click", clicks);
            UiElement field = document.ById("field")!;
            field.Focus();

            bool gate = false;
            using var input = new UiInput(rig.Ui, 0) { PointerEnabled = false, KeyboardEnabled = () => gate };

            void Push(Weft.Native.Sdl.EventType type, string? text = null, float x = 0, float y = 0, byte button = 0)
            {
                Weft.Native.Sdl.Event e = default;
                e.Type = (uint)type;
                nint memory = text is null ? 0 : System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(text);
                if (type == Weft.Native.Sdl.EventType.TextInput)
                {
                    e.Text.Text = (byte*)memory;
                }
                else if (type is Weft.Native.Sdl.EventType.MouseButtonDown or Weft.Native.Sdl.EventType.MouseButtonUp)
                {
                    e.Button.X = x;
                    e.Button.Y = y;
                    e.Button.Button = button;
                }

                Assert.True(Weft.Native.Sdl.SDL.PushEvent(&e));
                Weft.Platform.PlatformHost.PumpEvents();
                if (memory != 0)
                {
                    System.Runtime.InteropServices.Marshal.FreeCoTaskMem(memory);
                }
            }

            Push(Weft.Native.Sdl.EventType.TextInput, "ab");
            Assert.Equal("", field.GetAttribute("value") ?? "");            // the gate is shut: nothing typed

            gate = true;
            Push(Weft.Native.Sdl.EventType.TextInput, "cd");
            rig.Ui.Update(0.016f);
            Assert.Equal("cd", field.GetAttribute("value"));

            // The pointer is the host's: a click event from SDL does nothing while PointerEnabled is false.
            Push(Weft.Native.Sdl.EventType.MouseButtonDown, x: 10, y: 70, button: 1);
            Push(Weft.Native.Sdl.EventType.MouseButtonUp, x: 10, y: 70, button: 1);
            Assert.Equal(0, clicks.Calls);
            input.PointerEnabled = true;
            Push(Weft.Native.Sdl.EventType.MouseButtonDown, x: 10, y: 70, button: 1);
            Push(Weft.Native.Sdl.EventType.MouseButtonUp, x: 10, y: 70, button: 1);
            Assert.Equal(1, clicks.Calls);
        }
        finally
        {
            Weft.Platform.PlatformHost.Shutdown();
        }
    }
}
