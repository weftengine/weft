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
        LuauVm.RegisterVariadicValues("UiElement", "post", minArgs: 1, maxArgs: 2, maxDepth: 64, context: "to a UI page", allowBuffer: false,
            declaration: "function post(self, name: string, value: any): ()");
        LuauVm.RegisterVariadicStrings("UiClassList", "add", maxArgs: 64, declaration: "function add(self, ...: string): ()");
        LuauVm.RegisterVariadicStrings("UiClassList", "remove", maxArgs: 64, declaration: "function remove(self, ...: string): ()");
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
    public void DomNamesWorkForQueriesTreeEditsStylingEventsAndForms()
    {
        using var rig = new ScriptedRig();
        IReadOnlyList<Value> result = rig.Run("""
            local doc = ui:load_document_text([[<!DOCTYPE html><body>
              <div id="wrap" class="outer"><span id="first" class="item" data-k="v">hi</span>mid<span id="second" class="item">yo</span></div>
              <div id="other"></div>
              <input id="field" type="text" value="abc" style="width: 80px; height: 20px"/>
              <input id="box" type="checkbox"/>
              <button id="btn" style="width: 40px; height: 20px">ok</button>
              <select id="sel"><option value="1">One</option><option id="opt2">Two</option></select>
            </body>]])
            doc:show()
            ui:update(0.016)

            local wrap = doc:get_element_by_id("wrap")
            local first = doc:query_selector("#wrap .item")
            local items = doc:query_selector_all(".item")
            local rootMatch = doc:query_selector("body") == doc
            local badOne = doc:query_selector("[[[") == nil
            local badAll = #doc:query_selector_all("[[[") == 0
            local badMatch = not wrap:matches("[[[")
            local badClosest = wrap:closest("[[[") == nil

            local okLong = pcall(function() doc:query_selector(string.rep("a", 513)) end)
            local okLongAll = pcall(function() doc:query_selector_all(string.rep("a", 513)) end)
            local okLongMatch = pcall(function() wrap:matches(string.rep("a", 513)) end)
            local okLongClosest = pcall(function() wrap:closest(string.rep("a", 513)) end)

            -- Matches, closest, contains, relatives (skipping text nodes)
            local matched = first:matches(".item") and not first:matches(".outer")
            local closestOk = first:closest(".outer") == wrap
            local containsOk = wrap:contains(first) and not wrap:contains(doc) and not wrap:contains(nil)
            local relOk = first.parent_element == wrap
                and wrap.parent_element == doc
                and doc.parent_element == nil
                and #wrap.children == 2
                and wrap.first_element_child == first
                and wrap.last_element_child.id == "second"
                and first.next_element_sibling.id == "second"
                and wrap.last_element_child.previous_element_sibling == first
                and first.previous_element_sibling == nil
                and wrap.last_element_child.next_element_sibling == nil

            -- Select option parent/children unwrap selectbox
            local sel = doc:get_element_by_id("sel")
            local opt2 = doc:get_element_by_id("opt2")
            local selectOk = opt2.parent_element == sel and #sel.children == 2 and opt2.value == "Two"

            -- Attributes
            first:set_attribute("DATA-X", "42")
            local attrOk = first:has_attribute("data-x") and first:get_attribute("data-x") == "42"
            first:remove_attribute("DATA-X")
            attrOk = attrOk and not first:has_attribute("data-x") and first:get_attribute("data-x") == nil

            -- classList (multi-arg add/remove, toggle with/without force, contains)
            local cl = wrap.class_list
            cl:add("alpha", "beta")
            local clOk = cl:contains("alpha") and cl:contains("beta")
            local t1 = cl:toggle("gamma")
            local t2 = cl:toggle("gamma", true)
            local t3 = cl:toggle("gamma", false)
            cl:remove("alpha", "beta")
            clOk = clOk and t1 and t2 and (not t3) and not cl:contains("alpha") and not cl:contains("beta") and not cl:contains("gamma")

            -- style
            local st = wrap.style
            local setStyle = st:set_property("backgroundColor", "red")
            local gotStyle = st:get_property_value("background-color") ~= ""
            local cssText = st.css_text
            st:remove_property("background-color")
            local clearedStyle = st:get_property_value("background-color") == ""
            st.css_text = "margin-left: 4px;"
            local styleOk = setStyle and gotStyle and cssText ~= "" and clearedStyle and st:get_property_value("margin-left") == "4px"

            -- Tree editing: create, append, append_child move, insert_before, remove(child), remove(), replace_child, loops, clone_node
            local made = doc:create_element("b")
            local txt = doc:create_text_node("new")
            made:append(txt)
            local added = wrap:append_child(made)
            local loopSelf = wrap:append_child(wrap) == nil
            local loopAnc = made:append_child(wrap) == nil
            local other = doc:get_element_by_id("other")
            local moved = other:append_child(made) == made and made.parent_element == other and not wrap:contains(made)

            local rep = doc:create_element("em")
            local badGrandchild = doc:replace_child(rep, first) == nil
            local repOk = other:replace_child(rep, made) == made and made.parent_element == nil and rep.parent_element == other
            local inserted = other:insert_before(made, rep)
            local rmOk = other:remove(rep) and rep.parent_element == nil
            local rmChildOk = other:remove_child(made) == made and made.parent_element == nil
            other:append_child(rep)
            local rmSelfOk = rep:remove() and rep.parent_element == nil

            local shallow = wrap:clone_node(false)
            local deep = wrap:clone_node(true)
            local noDocClone = doc:clone_node(true) == nil
            local cloneOk = shallow ~= nil and #shallow.children == 0 and shallow.id == "wrap"
                and deep ~= nil and #deep.children == 2 and deep.first_element_child.text_content == "hi"
                and noDocClone

            -- text_content (plain text, no HTML parsing)
            other.text_content = "<b>plain</b>"
            local textOk = other.text_content == "<b>plain</b>" and #other.children == 0 and wrap.text_content == "himidyo"

            -- Form state
            local field = doc:get_element_by_id("field")
            local box = doc:get_element_by_id("box")
            local btn = doc:get_element_by_id("btn")
            local beforeVal = field.value
            field.value = "xyz"
            box.checked = true
            btn.disabled = true
            local formOk = beforeVal == "abc" and field.value == "xyz" and box.checked and btn.disabled
            box.checked = false
            btn.disabled = false
            formOk = formOk and not box.checked and not btn.disabled

            -- Events: add_event_listener, remove_event_listener, dispatch_event, focus, blur, click, get_bounding_client_rect
            local seen = 0
            local tok = wrap:add_event_listener("ping", function(ev)
                seen += 1
                ev:stop_propagation()
            end)
            local canceled = wrap:dispatch_event("ping", true, true)
            local notCanceled = wrap:dispatch_event("ping", true, false)
            wrap:remove_event_listener(tok)
            wrap:dispatch_event("ping", true, true)
            local evOk = (not canceled) and notCanceled and seen == 2

            local clicks = 0
            btn:add_event_listener("click", function() clicks += 1 end)
            btn:click()
            local focused = field:focus()
            field:blur()
            local rect = field:get_bounding_client_rect()
            local rectOk = rect.width == 80 and rect.height == 20 and rect.right == rect.left + rect.width and rect.bottom == rect.top + rect.height and rect.x == rect.left and rect.y == rect.top

            return first ~= nil, #items == 2, rootMatch,
                badOne and badAll and badMatch and badClosest,
                (not okLong) and (not okLongAll) and (not okLongMatch) and (not okLongClosest),
                matched, closestOk, containsOk, relOk, selectOk,
                attrOk, clOk, styleOk,
                added == made and loopSelf and loopAnc and moved,
                badGrandchild and repOk and inserted and rmOk and rmChildOk and rmSelfOk,
                cloneOk, textOk, formOk, evOk, clicks == 1 and focused and rectOk
            """);
        Assert.All(result, static value => Assert.True(value.ToBool()));
        Assert.Equal(20, result.Count);
    }

    [Fact]
    public void DomNamesHandleDestroyedAndClosedElementsSafely()
    {
        using var rig = new ScriptedRig();
        IReadOnlyList<Value> result = rig.Run("""
            local doc = ui:load_document_text("<!DOCTYPE html><body><div id='parent' class='on' style='width: 50px'><span id='child'>hi</span></div><div id='dead'>gone</div><div id='detach'>keep</div></body>")
            local parent = doc:get_element_by_id("parent")
            local child = doc:get_element_by_id("child")
            local dead = doc:get_element_by_id("dead")
            local detach = doc:get_element_by_id("detach")
            local cl = parent.class_list
            local st = parent.style

            -- Detach keeps the element alive even after closing the document
            local detached = doc:remove_child(detach)
            local detachAliveBefore = detach.is_alive

            -- destroy_element kills immediately
            dead:destroy_element()
            local deadChecks = (not dead.is_alive)
                and dead:query_selector("*") == nil
                and #dead:query_selector_all("*") == 0
                and dead:closest("div") == nil
                and not dead:matches("div")
                and not dead:contains(child)
                and dead.text_content == ""
                and dead.value == ""
                and not dead.checked
                and not dead.disabled
                and dead.class_list == nil
                and dead.style == nil
                and #dead.children == 0
                and dead.parent_element == nil
                and dead.first_element_child == nil
                and dead.last_element_child == nil
                and dead.next_element_sibling == nil
                and dead.previous_element_sibling == nil
                and dead:clone_node(true) == nil
                and not dead:dispatch_event("click", true, true)
                and dead:get_bounding_client_rect().width == 0

            -- Replacing text_content destroys old children
            local oldChild = child
            doc:close()
            ui:update(0.016)

            local closedChecks = (not doc.is_alive)
                and (not parent.is_alive)
                and (not oldChild.is_alive)
                and doc:get_element_by_id("parent") == nil
                and doc:query_selector("#parent") == nil
                and #doc:query_selector_all("div") == 0
                and doc:create_element("div") == nil
                and doc:create_text_node("x") == nil
                and parent.class_list == nil
                and parent.style == nil
                and not cl:contains("on")
                and not cl:toggle("on")
                and st.css_text == ""
                and st:get_property_value("width") == ""
                and not st:set_property("width", "10px")

            cl:add("x")
            cl:remove("x")
            st:remove_property("width")
            st.css_text = "height: 1px"

            return detached == detach, detachAliveBefore, detach.is_alive, deadChecks, closedChecks
            """);
        Assert.Equal([true, true, true, true, true], result.Select(static value => value.ToBool()).ToArray());
    }

    [Fact]
    public void QuerySelectorAllOverFiveThousandElementsReusesWrappersQuicklyAndDoesNotMatchReusedAddresses()
    {
        using var rig = new ScriptedRig();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<Value> result = rig.Run("""
            local html = "<!DOCTYPE html><body>" .. string.rep('<p class="n"></p>', 5000) .. "</body>"
            local doc = ui:load_document_text(html)
            local first = doc:query_selector_all(".n")
            local second = doc:query_selector_all(".n")
            local sameCount = #first == 5000 and #second == 5000
            local allSame = sameCount
            if sameCount then
                for i = 1, #first do
                    if first[i] ~= second[i] then
                        allSame = false
                        break
                    end
                end
            end

            -- Removing an element and creating another must not equate the new wrapper with the dead handle even if memory is reused
            local notReused = true
            local gone = {}
            for i = 1, 20 do
                local old = doc:create_element("div")
                doc:append_child(old)
                table.insert(gone, old)
                doc:remove_child(old)
                old:destroy_element()
                local fresh = doc:create_element("div")
                fresh:set_attribute("id", "fresh" .. i)
                doc:append_child(fresh)
                local looked = doc:get_element_by_id("fresh" .. i)
                if looked ~= fresh then
                    notReused = false
                end
                for _, dead in ipairs(gone) do
                    if fresh == dead or looked == dead or dead.is_alive then
                        notReused = false
                    end
                end
            end

            -- Sibling walk across 5,020 elements stays linear
            local walked = 0
            local cur = doc.first_element_child
            while cur ~= nil do
                walked += 1
                cur = cur.next_element_sibling
            end

            return sameCount, allSame, notReused, walked == 5020
            """);
        watch.Stop();
        Assert.Equal([true, true, true, true], result.Select(static value => value.ToBool()).ToArray());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void AModelIsClosedByAHandlerOfItsOwnEvent()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local model
            model = ui:open_data_model("m", { n = 1, go = function() model:close() end })
            local d = ui:load_document_text("<!DOCTYPE html><body data-model='m'><div id='b' style='width: 50px; height: 50px' data-event-click='go(); n = n + 1; go()'>{{n}}</div></body>")
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        rig.Click(document.ById("b")!);
        rig.Frame();
        rig.Click(document.ById("b")!);
        rig.Frame();
        Assert.Equal("1", document.ById("b")!.InnerHtml);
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
        Assert.Null(rig.Ui.LoadDocument("broken://x.html"));
        rig.Run("ui:load_document_text(\"<!DOCTYPE html><head><script type='text/luau' src='broken://x.luau'></script><link rel='stylesheet' href='broken://x.css'></head><body></body>\")");
        Assert.Contains(rig.Problems, p => p.Contains("broken://x.html cannot be read: the data is damaged"));
        Assert.Contains(rig.Problems, p => p.Contains("the script broken://x.luau failed: the data is damaged"));
    }

    [Fact]
    public void ADocumentWhoseScriptsCannotHaveAnEnvironmentLoadsWithoutThem()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("x.luau", "print('no')");
        rig.Ui.ScriptEnvironments = new NoEnvironments();
        Assert.NotNull(rig.Ui.LoadDocumentText("<!DOCTYPE html><head><script type='text/luau' src='res://x.luau'></script></head><body></body>"));
        Assert.Contains(rig.Problems, p => p.Contains("the script res://x.luau failed: not enough memory"));
    }

    [Fact]
    public void AModelThatIsClosedLeavesNothingBehind()
    {
        using var rig = new ScriptedRig();
        const string OpenAndClose = """
            local model = ui:open_data_model("m", { list = { 1, 2, 3 }, go = function() end })
            local d = ui:load_document_text("<!DOCTYPE html><body data-model='m'><p data-for='n : list'>{{n}}</p></body>")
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
            local d = ui:load_document_text("<!DOCTYPE html><body><div id='form'><input id='f' type='text' style='width: 100px; height: 20px'/></div></body>")
            d:show()
            field = d:by_id("f")
            field:listen("change", function() d:by_id("form").inner_html = "<p id='done'>done</p>" print(field.is_alive, d:by_id("done").is_alive) end)
            return d
            """)[0].ToObject<UiElement>();
        rig.Frame();
        document.ById("f")!.Focus();
        rig.Ui.Text("x");
        rig.Frame();
        rig.Ui.Text("y");
        rig.Frame();
        Assert.Equal(["false\ttrue"], rig.Output);
        Assert.Equal("done", document.ById("done")!.InnerHtml);
    }

    [Fact]
    public void AnElementDestroysItselfWhenItsTransitionEnds()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<!DOCTYPE html><head><style>#t { width: 10px; height: 10px; transition: width 0.05s linear-in; } #t.on { width: 90px; }</style></head><body><div id='t'></div></body>")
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
            local d = ui:load_document_text("<!DOCTYPE html><body><input id='f' type='text' value='4' style='width: 100px; height: 20px'/></body>")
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
            local d = ui:load_document_text("<!DOCTYPE html><body><select id='s' style='display: block; width: 100px; height: 20px'><option value='1'>one</option><option id='two' value='2'>two</option></select></body>")
            d:show()
            d:by_id("s"):listen("click", function(e) if e.target.tag ~= "option" then local part = e.target part:destroy_element() part.inner_html = "x" print(part.tag, part.is_alive, part.inner_html == "x") end end)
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
            local d = ui:load_document_text("<!DOCTYPE html><body data-model='m'><div id='host'><p data-for='i : items'>{{i}}</p></div></body>")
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
        Assert.Equal("a", host.Child(0)!.InnerHtml);
        host.Click();
        rig.Frame();
        Assert.Equal("z", host.Child(1)!.InnerHtml);
    }

    [Fact]
    public void AnUpdateInsideAHandlerDoesNothing()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("""
            local d = ui:load_document_text("<!DOCTYPE html><body><div id='b' style='width: 50px; height: 50px'></div></body>")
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
            <!DOCTYPE html><head>
              <script type="text/luau">
                clicks = 0
                function bump(element, event)
                  clicks = clicks + 1
                  print("bump", element.id, event.type, document.tag)
                end
              </script>
            </head><body>
              <div id="button" style="width: 100px; height: 40px" onclick="bump(element, event)"></div>
            </body>]])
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
            local d = ui:load_document_text([[<!DOCTYPE html><head><script type="text/luau">function secret() print("base ran") end</script></head>
              <body><div id="host" style="width: 100px; height: 100px"></div></body>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("shared_doc", document);
        rig.Frame();

        // A mod puts an onclick into the base game's document. The handler is the mod's own code: the base document's functions are not in its globals.
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", """shared_doc:by_id("host").inner_html = [[<div id="x" style="width: 50px; height: 50px" onclick="print('mod ran'); secret()"></div>]]""");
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
            ui:load_document_text([[<!DOCTYPE html><head><script type="text/luau">
                print("head", document:by_id("later") == nil)
                document:listen("load", function() print("loaded", document:by_id("later") ~= nil) end)
            </script></head><body><div id="later"></div></body>]])
            """);

        Assert.Equal(["head\ttrue", "loaded\ttrue"], rig.Output);
    }

    [Fact]
    public void ADocumentsFunctionsAreItsOwnAndAnotherDocumentDoesNotSeeThem()
    {
        using var rig = new ScriptedRig();
        IReadOnlyList<Value> documents = rig.Run("""
            local a = ui:load_document_text("<!DOCTYPE html><head><script type='text/luau'>function who() return 'a' end</script></head><body><div id='x' style='width: 50px; height: 50px' onclick=\"print(who())\"></div></body>")
            local b = ui:load_document_text("<!DOCTYPE html><head><script type='text/luau'>function who() return 'b' end</script></head><body><div id='x' style='width: 50px; height: 50px' onclick=\"print(who())\"></div></body>")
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
        rig.Rig.Write("ui/menu.html", "<!DOCTYPE html><head><script type=\"text/luau\" src=\"menu.luau\"></script></head><body><div id=\"b\" style=\"width: 50px; height: 50px\" onclick=\"greet()\"></div></body>");

        UiElement document = rig.Run("local d = ui:load_document('res://ui/menu.html'); d:show(); return d")[0].ToObject<UiElement>();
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
            local d = ui:load_document_text([[<!DOCTYPE html><head><script type="text/luau">this is not luau</script><script type="text/luau">print("second ran")</script></head>
              <body><div id="b" style="width: 50px; height: 50px" onclick="error('boom')"></div><div id="c" style="width: 50px; height: 50px" onclick="((("></div></body>]])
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
    [InlineData("""host.inner_html = "<div data-model='evil'><div data-for='i : items' id='evil' class='box' onclick='try()'></div></div>" """)]
    [InlineData("""host.inner_html = "<div data-model='evil'><div data-for='i : items'><div id='evil' class='box' onclick='try()'></div></div></div>" """)]
    [InlineData("""host.inner_html = "<div data-model='evil'><div data-html='html'></div></div>" """)]
    [InlineData("""host.inner_html = "<div data-model='evil'><div id='evil' class='box' data-attr-onclick='code'></div></div>" """)]
    [InlineData("""local rows = game:by_id("rows") rows.parent:remove(rows) host.inner_html = "<div data-model='evil'></div>" host:child(0):append(rows)""")] // the game's own data-html, over the mod's model
    [InlineData("""local e = game:create_element("div") e:set_attribute("data-html", "html") host.inner_html = "<div data-model='evil'></div>" host:child(0):append(e)""")]
    public void WhatAModWritesIntoADocumentOfTheGameIsAlwaysTheMods(string write)
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, _, _) => !owner.IsMod);
        UiElement document = rig.Run("""
            function try() print("as the game", fs.exists("res://ui/mod.luau")) end
            local d = ui:load_document_text([[<!DOCTYPE html><head><style>.box { width: 50px; height: 50px; } #rows { width: 60px; height: 60px; }</style>
                <script type="text/luau">function try() print("in the document of the game") end</script></head>
                <body><div id="host" style="width: 100px; height: 100px"></div><div id="rows"><div data-html="html"></div></div></body>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("game", document);
        rig.Frame();
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", $$"""
            evil = { items = { 1 }, code = "try()", html = "<div id='evil' class='box' onclick='try()'></div>" }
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

    /// <summary>A drop-down shows a copy of the chosen option, made while no script is calling.</summary>
    [Theory]
    [InlineData("""host.inner_html = "<select><option value='1' selected><div class='box' onclick='try()'>x</div></option></select>" """, "select")]
    [InlineData("""host.inner_html = "<select value='&lt;div class=box onclick=try()&gt;x&lt;/div&gt;'></select>" """, "select")]
    [InlineData("""game:by_id("choice"):set_attribute("value", "<div class='box' onclick='try()'>x</div>")""", "choice")]
    public void WhatIsCopiedIntoADropDownKeepsTheRightsOfWhoWroteIt(string write, string select)
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, _, _) => !owner.IsMod);
        UiElement document = rig.Run("""
            function try() print("as the game") end
            local d = ui:load_document_text([[<!DOCTYPE html><head><style>.box { display: block; width: 100px; height: 40px; } select { display: block; width: 120px; height: 50px; }</style>
                <script type="text/luau">function try() print("in the document of the game") end</script></head>
                <body><div id="host"></div><select id="choice"></select></body>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("game", document);
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", "local host = game:by_id('host') " + write);
        rig.Frame();
        rig.Ui.RenderContext(); // which puts what the drop-down shows in its place

        rig.Click(select == "select" ? document.ById("host")!.Child(0)! : document.ById(select)!);
        rig.Frame();

        Assert.Empty(rig.Output);
    }

    /// <summary>The copy that follows the pointer in a drag is made while no script is calling, too.</summary>
    [Fact]
    public void ADraggedCopyShowsNoFileThatItsWriterMayNotRead()
    {
        var asked = new List<bool>(); // whether a mod asked for the file, each time
        using var rig = new ScriptedRig(canAccessFile: (owner, path, _) =>
        {
            if (path.Contains("secret", StringComparison.Ordinal))
            {
                asked.Add(owner.IsMod);
            }

            return !owner.IsMod;
        });
        rig.Rig.Write("ui/secret.png", Png.Encode(23, 11, new byte[23 * 11 * 4]));
        UiElement document = rig.Run("""
            local d = ui:load_document_text([[<!DOCTYPE html><body><div id="host" style="drag: clone; width: 60px; height: 40px"></div></body>]])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("game", document);
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", """game:by_id("host").inner_html = "<img src='res://ui/secret.png'>" """);
        rig.Frame();
        int before = asked.Count;

        rig.Ui.MouseMove(10, 10);
        rig.Frame();
        rig.Ui.MouseButton(0, true);
        rig.Ui.MouseMove(30, 20);
        rig.Frame();
        rig.Ui.MouseMove(50, 30);
        rig.Frame();
        rig.Ui.RenderContext();

        Assert.True(asked.Count > before, "nothing was copied");
        Assert.DoesNotContain(false, asked);
    }

    [Fact]
    public void AModsOwnDocumentIsTheModsWhenItsFirstHandlerRuns()
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, path, _) => !owner.IsMod);
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        UiElement document = rig.Vm.Execute(mod, "=mod", """
            ui:open_data_model("mine", { items = { 1 } })
            local d = ui:load_document_text([[<!DOCTYPE html><body data-model="mine"><div data-for="i : items" id="b" style="width: 50px; height: 50px" onclick="print(fs.write_text('user://stolen.txt', 'x'))"></div></body>]])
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
            rig.Rig.Write($"ui/{name}.html", "<!DOCTYPE html><body><p id='text'>words</p></body>");
            rig.Rig.Write($"ui/{name}.css", "#b { display: block; width: 77px; height: 10px; }");
            rig.Rig.Write($"ui/{name}.png", Png.Encode(23, 11, new byte[23 * 11 * 4]));
            rig.Rig.Write($"ui/{name}.ttf", "not a font");
        }

        const string Look = """
            function look(name)
                local seen = {}
                local file = "res://ui/" .. name
                local loaded = ui:load_document(file .. ".html")
                seen[1] = loaded and loaded:by_id("text") and "document" or "-"

                local styled = ui:load_document_text("<!DOCTYPE html><head><link rel='stylesheet' href='" .. file .. ".css'></head><body><div id='b'></div></body>")
                local pictured = ui:load_document_text("<!DOCTYPE html><body><img id='i' src='" .. file .. ".png' style='position: absolute'/><img id='j' style='position: absolute'/></body>")
                pictured:by_id("j"):set_attribute("src", file .. ".png")
                styled:show() pictured:show()
                ui:update(0.01)
                local function width(d, id) local x, y, w = d:by_id(id):rect() return w end
                seen[2] = width(styled, "b") == 77 and "style" or "-"
                seen[3] = width(pictured, "i") == 23 and "image" or "-"
                seen[4] = width(pictured, "j") == 23 and "image" or "-"
                print(table.concat(seen, " "))
            end
            """;
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        if (loadedByTheGame)
        {
            rig.Run(Look + " look('secret')");
            Assert.Equal(["document style image image"], rig.Output);
            rig.Output.Clear();
        }

        rig.Vm.Execute(mod, "=mod", Look + " look('open') look('secret')");
        Assert.Equal(["document style image image", "- - - -"], rig.Output);

        // An image in a style, on an element of the mod's and on one of the game's; and a font.
        rig.Problems.Clear();
        rig.Vm.SetGlobal("game", rig.Run("local d = ui:load_document_text(\"<!DOCTYPE html><body><div id='host' style='width: 20px; height: 20px'></div><img id='i'/></body>\") d:show() return d")[0].ToObject<UiElement>());
        rig.Vm.Execute(mod, "=mod", """
            game:by_id("host").inner_html = "<div style='width: 5px; height: 5px; decorator: image(res://ui/secret.png)'></div>"
            game:by_id("host"):set_property("decorator", "image(res://ui/secret.png cover)")
            game:by_id("i"):set_attribute("src", "res://ui/secret.png")
            print(ui:load_font("res://ui/secret.ttf", "Secret"), ui:load_font("res://ui/open.ttf", "Open"))
            """);
        rig.Frame();
        Assert.Equal(3, rig.Problems.Count(p => p.Contains("ui/secret.png is not a file", StringComparison.Ordinal)));
        Assert.Equal(1, rig.Problems.Count(p => p.Contains("ui/secret.ttf is not a file", StringComparison.Ordinal)));
    }

    // The text of a button or submit input is a child that a script reaches: the input must not go on writing into it once it is gone.
    [Theory]
    [InlineData("button")]
    [InlineData("submit")]
    public void AnInputWhoseTextAScriptTookAwayMakesItAgain(string type)
    {
        using var rig = new ScriptedRig();
        rig.Run($$"""
            local d = ui:load_document_text("<!DOCTYPE html><body><input id='i' type='{{type}}' value='a'></body>")
            d:show() ui:update(0.01)
            local i = d:by_id("i")
            i.inner_html = ""
            ui:update(0.01)
            i:set_attribute("value", "b")
            print(i.child_count, i.inner_html)
            """);
        Assert.Equal(["1\tb"], rig.Output);
    }

    // An option that leaves a select sends "change" while RmlUi is still taking it out: the handler may add others.
    [Fact]
    public void AChangeHandlerAddsOptionsWhileOneIsTakenOut()
    {
        using var rig = new ScriptedRig();
        rig.Run("""
            local d = ui:load_document_text("<!DOCTYPE html><body><select id='s'><option value='1'>one</option><option value='2'>two</option></select></body>")
            d:show() ui:update(0.01)
            local s = d:by_id("s")
            local added = d:create_element("option") added:set_attribute("value", "x") s:append(added) added:set_attribute("selected", "")
            ui:update(0.01)
            local box, handled = added.parent, false
            s:listen("change", function()
                if handled then return end
                handled = true
                for i = 1, 20 do local o = d:create_element("option") o:set_attribute("value", "n" .. i) box:append(o) end
            end)
            added:destroy_element()
            ui:update(0.01)
            print(handled)
            """);
        Assert.Equal(["true"], rig.Output);
    }

    [Fact]
    public void AScriptFileTheOwnerMayNotReadIsRefused()
    {
        using var rig = new ScriptedRig(canAccessFile: (_, path, _) => !path.Contains("secret", StringComparison.Ordinal));
        rig.Rig.Write("ui/secret.luau", "print('should not run')");
        rig.Rig.Write("ui/open.luau", "print('ran')");
        rig.Run("""
            ui:load_document_text("<!DOCTYPE html><head><script type='text/luau' src='res://ui/secret.luau'></script><script type='text/luau' src='res://ui/open.luau'></script></head><body></body>")
            """);

        Assert.Equal(["ran"], rig.Output);
        Assert.Contains(rig.Problems, p => p.Contains("secret.luau", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosingADocumentEndsItsScripts()
    {
        using var rig = new ScriptedRig();
        UiElement document = rig.Run("return ui:load_document_text('<!DOCTYPE html><head><script type=text/luau>x = 1</script></head><body></body>')")[0].ToObject<UiElement>();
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
                <!DOCTYPE html><body data-model="stats" style="width: 200px">
                  <div id="score">{{score}}</div>
                  <div id="hp">{{player.hp}}</div>
                  <div id="shown" data-if="alive" style="height: 10px">alive</div>
                  <div id="list"><div class="item" data-for="item : items">{{item.name}} x{{item.qty}}</div></div>
                  <div id="buy" style="width: 50px; height: 20px" data-event-click="buy(3, 'sword')"></div>
                  <input id="name" type="text" data-value="name"/>
                </body>]])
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

        public string Html(string id) => Document.ById(id)!.InnerHtml;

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
                    rows.Add(child.InnerHtml);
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
            UiElement document = rig.Show("<!DOCTYPE html><body><input id=\"field\" type=\"text\" style=\"width: 100px; height: 20px\"/><div id=\"hit\" style=\"width: 50px; height: 50px; margin-top: 30px\"></div></body>");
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
