using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

internal enum DocumentDisplay
{
    Hidden,
    Shown,
    Modal,
}

/// <summary>
/// An element of a document (a <c>div</c>, a text node, a whole document) as scripts hold it. The object is a handle: it names the element without keeping it alive, so one whose element has been destroyed
/// (its document was closed, an ancestor was destroyed) is <see cref="IsAlive"/> false and every call on it does nothing or answers "none". An element made with <see cref="CreateElement"/> or
/// <see cref="CreateText"/> belongs to the object that holds it until it is put in a tree with <see cref="Append"/> or <see cref="InsertBefore"/>; an element nobody ever put in a tree is destroyed
/// when the script lets go of it, and one in a tree lives as long as the tree does. Elements are made, moved and changed here.
/// </summary>
[WeftClass]
public sealed unsafe partial class UiElement : EngineObject, IVariadicCalls
{
    private const int MaxSelectorBytes = 512;

    private readonly UiSystem _system;

    /// <summary>The document that made this element, as a handle of its own (0 for one that came out of a tree): an element in no tree has no document in RmlUi, but still has to be able to make more elements.</summary>
    private readonly ulong _origin;

    private UiClassList? _classList;
    private UiStyle? _style;

    internal UiElement(UiSystem system, ulong handle, ulong origin = 0, ulong identity = 0)
    {
        _system = system;
        Native = handle;
        _origin = origin;
        Identity = identity != 0 ? identity : Rml.ElementIdentity(handle);
    }

    /// <summary>The handle of the C API (<see cref="EngineObject.Handle"/> is the script's).</summary>
    internal ulong Native { get; private set; }

    /// <summary>The native element identity recorded for O(1) lookup and removal in <see cref="UiSystem"/>.</summary>
    internal ulong Identity { get; private set; }

    internal DocumentDisplay Display { get; private set; }

    internal void ReplaceNative(ulong handle)
    {
        ulong oldIdentity = Identity;
        Native = handle;
        Identity = Rml.ElementIdentity(handle);
        _system.ReindexElement(this, oldIdentity);
    }

    private UiElement? Wrap(ulong handle) => _system.WrapElement(handle);

    /// <summary>Whether the element still exists.</summary>
    [Property]
    public bool IsAlive => !IsDestroyed && Rml.ElementIsAlive(Native);

    /// <summary>The tag (<c>div</c>, <c>body</c>), or empty for a dead element.</summary>
    [Property]
    public string Tag => UiSystem.ElementText(Native, static (e, b, c) => Rml.ElementTag(e, b, c));

    /// <summary>The element's id (the <c>id</c> attribute; ids are unique in a document).</summary>
    [Property]
    public string Id
    {
        get => UiSystem.ElementText(Native, static (e, b, c) => Rml.ElementGetId(e, b, c));
        set
        {
            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.ElementSetId(Native, p);
            }
        }
    }

    /// <summary>The classes, separated by spaces: what the style rules (<c>.card</c>) match.</summary>
    [Property]
    public string ClassName
    {
        get => UiSystem.ElementText(Native, static (e, b, c) => Rml.ElementGetClassNames(e, b, c));
        set
        {
            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.ElementSetClassNames(Native, p);
            }
        }
    }

    /// <summary>The HTML of what is inside the element; setting it replaces the children. The parts that a control is made of (the arrow of a select, the bar of a slider or of a scrollbar) are not elements to fill, move or destroy: that does nothing.</summary>
    [Property]
    public string InnerHtml
    {
        get => UiSystem.ElementText(Native, static (e, b, c) => Rml.ElementGetInnerHtml(e, b, c));
        set
        {
            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.ElementSetInnerHtml(Native, p);
            }
        }
    }

    /// <summary>The text of a text node (made with <see cref="CreateText"/>); empty for any other element.</summary>
    [Property]
    public string Text
    {
        get => UiSystem.ElementText(Native, static (e, b, c) => Rml.TextGet(e, b, c));
        set
        {
            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.TextSet(Native, p);
            }
        }
    }

    /// <summary>The concatenated text of this node and its descendants; setting replaces children with a single plain text node (no HTML parsing).</summary>
    [Property]
    public string TextContent
    {
        get => UiSystem.ElementText(Native, static (e, b, c) => Rml.ElementGetTextContent(e, b, c));
        set
        {
            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.ElementSetTextContent(Native, p);
            }
        }
    }

    /// <summary>The control's value (for <c>input</c>, <c>textarea</c>, <c>select</c>), option text when an <c>option</c> lacks <c>value</c>, or the <c>value</c> attribute otherwise.</summary>
    [Property]
    public string Value
    {
        get => UiSystem.ElementText(Native, static (e, b, c) => Rml.ElementGetValue(e, b, c));
        set
        {
            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.ElementSetValue(Native, p);
            }
        }
    }

    /// <summary>Whether the element has the <c>checked</c> attribute.</summary>
    [Property]
    public bool Checked
    {
        get => HasAttribute("checked");
        set => SetBooleanAttribute("checked", value);
    }

    /// <summary>Whether the element has the <c>disabled</c> attribute.</summary>
    [Property]
    public bool Disabled
    {
        get => HasAttribute("disabled");
        set => SetBooleanAttribute("disabled", value);
    }

    private void SetBooleanAttribute(string name, bool on)
    {
        if (on == HasAttribute(name))
        {
            return;
        }

        if (on)
        {
            SetAttribute(name, "");
        }
        else
        {
            RemoveAttribute(name);
        }
    }

    /// <summary>The element's class list (<c>add</c>, <c>remove</c>, <c>toggle</c>, <c>contains</c>), or nothing for a dead element.</summary>
    [Property]
    public UiClassList? ClassList => !IsAlive ? null : _classList ??= new UiClassList(this);

    /// <summary>The element's inline style (<c>css_text</c>, <c>get_property_value</c>, <c>set_property</c>, <c>remove_property</c>), or nothing for a dead element.</summary>
    [Property]
    public UiStyle? Style => !IsAlive ? null : _style ??= new UiStyle(this);

    /// <summary>Whether it can be seen: not <c>display: none</c> or <c>visibility: hidden</c>, itself or any element above it.</summary>
    [Property]
    public bool IsVisible => Rml.ElementIsVisible(Native);

    /// <summary>The element it is in, or nothing for a document or an element in no tree.</summary>
    [Property]
    public UiElement? Parent => Wrap(Rml.ElementParent(Native));

    /// <summary>The parent element, or nothing for a document, an element outside a tree, or a text parent.</summary>
    [Property]
    public UiElement? ParentElement => Wrap(Rml.ElementRelative(Native, 0));

    /// <summary>The number of elements and text nodes directly inside.</summary>
    [Property]
    public int ChildCount => Math.Max(Rml.ElementChildCount(Native), 0);

    /// <summary>The direct element children (skipping text nodes).</summary>
    [Property]
    public List<UiElement> Children => ElementList(static (e, handles, capacity) => Rml.ElementChildren(e, handles, capacity));

    /// <summary>The first direct element child (skipping text nodes), or nothing when there are none.</summary>
    [Property]
    public UiElement? FirstElementChild => Wrap(Rml.ElementRelative(Native, 1));

    /// <summary>The last direct element child (skipping text nodes), or nothing when there are none.</summary>
    [Property]
    public UiElement? LastElementChild => Wrap(Rml.ElementRelative(Native, 2));

    /// <summary>The next sibling element (skipping text nodes), or nothing when there is none.</summary>
    [Property]
    public UiElement? NextElementSibling => Wrap(Rml.ElementRelative(Native, 3));

    /// <summary>The previous sibling element (skipping text nodes), or nothing when there is none.</summary>
    [Property]
    public UiElement? PreviousElementSibling => Wrap(Rml.ElementRelative(Native, 4));

    /// <summary>The document the element is in (a document is its own).</summary>
    [Property]
    public UiElement? Document => Wrap(DocumentHandle());

    /// <summary>A new handle to the document the element is in, or, for one in no tree, the one that made it; the caller owns it.</summary>
    private ulong DocumentHandle()
    {
        ulong document = Rml.ElementDocument(Native);
        return document != 0 || _origin == 0 ? document : Rml.ElementDocument(_origin);
    }

    // ---- Documents ----

    /// <summary>Makes the document visible (and it starts to be drawn and to take input).</summary>
    [Method]
    public void Show()
    {
        Display = DocumentDisplay.Shown;
        Rml.DocumentShow(Native);
    }

    /// <summary>Shows the document as a modal menu: it takes and keeps the focus, arrows and Tab move between its controls, and other documents do not react to input. Focus is shown visibly unless the mouse was used last.</summary>
    [Method]
    public void ShowModal()
    {
        Display = DocumentDisplay.Modal;
        _system.ShowModal(Native);
    }

    [Method]
    public void Hide()
    {
        Display = DocumentDisplay.Hidden;
        Rml.DocumentHide(Native);
    }

    /// <summary>Unloads the document: everything in it is destroyed. Call it on the document.</summary>
    [Method]
    public void Close() => _system.CloseDocument(this);

    /// <summary>Adds style rules (CSS) to the document this element is in, on top of its own.</summary>
    [Method]
    public bool AddStyle(string css)
    {
        ulong document = DocumentHandle();
        try
        {
            fixed (byte* p = Utf8.ToZeroTerminated(css))
            {
                return Rml.DocumentAddStyle(document, p, false);
            }
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    // ---- Making and moving elements ----

    /// <summary>A new element with the tag (<c>div</c>, <c>span</c>, <c>input</c>...) in this element's document, in no tree yet.</summary>
    [Method]
    public UiElement? CreateElement(string tag)
    {
        ulong document = DocumentHandle();
        ulong made;
        fixed (byte* p = Utf8.ToZeroTerminated(tag))
        {
            made = Rml.DocumentCreateElement(document, p);
        }

        return Made(made, document);
    }

    /// <summary>The new element's object, which keeps <paramref name="document"/> (a handle it now owns) to make more elements with while it is in no tree.</summary>
    private UiElement? Made(ulong made, ulong document)
    {
        if (made == 0)
        {
            Rml.ElementRelease(document);
            return null;
        }

        return _system.RegisterElement(new UiElement(_system, made, document));
    }

    /// <summary>A new text node in this element's document, in no tree yet.</summary>
    [Method]
    public UiElement? CreateText(string text)
    {
        ulong document = DocumentHandle();
        ulong made;
        fixed (byte* p = Utf8.ToZeroTerminated(text))
        {
            made = Rml.DocumentCreateText(document, p);
        }

        return Made(made, document);
    }

    /// <summary>The DOM spelling of <see cref="CreateText"/>.</summary>
    [Method]
    public UiElement? CreateTextNode(string text) => CreateText(text);

    /// <summary>Puts <paramref name="child"/>, made by <see cref="CreateElement"/> or taken out by <see cref="Remove"/>, last in this element, which owns it from then on. False if it is already in a tree, or if this element is <paramref name="child"/> itself or inside it.</summary>
    [Method]
    public bool Append(UiElement child) => Rml.ElementAppendChild(Native, child.Native);

    /// <summary>Moves <paramref name="child"/> (detached or already in a tree) to the end of this element and returns it, or nothing when the move is invalid (such as a loop or document).</summary>
    [Method]
    public UiElement? AppendChild(UiElement child) => Rml.ElementMoveChild(Native, child.Native, 0) ? child : null;

    /// <summary>The same, before <paramref name="before"/>, a child of this element (or last, when it is nothing).</summary>
    [Method]
    public bool InsertBefore(UiElement child, UiElement? before = null) => Rml.ElementInsertBefore(Native, child.Native, before?.Native ?? 0);

    /// <summary>When <paramref name="child"/> is given, takes it out of this element (it becomes the script's again). When omitted, detaches this element from its parent.</summary>
    [Method]
    public bool Remove(UiElement? child = null) => child is null ? RemoveFromParent() is not null : Rml.ElementRemoveChild(Native, child.Native);

    /// <summary>Takes a direct child out of this element and returns it, or nothing when it is not a child.</summary>
    [Method]
    public UiElement? RemoveChild(UiElement child) => Rml.ElementRemoveChild(Native, child.Native) ? child : null;

    /// <summary>Removes this element from its parent and returns it, or nothing when it has no parent.</summary>
    [Method]
    public UiElement? RemoveFromParent()
    {
        UiElement? parent = ParentElement;
        return parent is not null && Rml.ElementRemoveChild(parent.Native, Native) ? this : null;
    }

    /// <summary>Replaces direct child <paramref name="oldChild"/> with <paramref name="newChild"/> and returns the old child, or nothing if <paramref name="oldChild"/> is not a direct child or the move is invalid.</summary>
    [Method]
    public UiElement? ReplaceChild(UiElement newChild, UiElement oldChild) =>
        Rml.ElementReplaceChild(Native, newChild.Native, oldChild.Native) ? oldChild : null;

    /// <summary>Returns a detached copy of this element or text node (including descendants when <paramref name="deep"/> is true), or nothing for a document or dead element.</summary>
    [Method]
    public UiElement? CloneNode(bool deep = false) => Made(Rml.ElementClone(Native, deep), DocumentHandle());

    /// <summary>Destroys the element with everything inside it, out of its tree. Every object that names it is dead afterwards.</summary>
    [Method]
    public void DestroyElement() => Rml.ElementDestroy(Native);

    [Method]
    public UiElement? Child(int index) => Wrap(Rml.ElementChild(Native, index));

    // ---- Finding ----

    /// <summary>The element with this id in or below this one.</summary>
    [Method]
    public UiElement? ById(string id)
    {
        fixed (byte* p = Utf8.ToZeroTerminated(id))
        {
            return Wrap(Rml.ElementById(Native, p));
        }
    }

    /// <summary>The DOM spelling of <see cref="ById"/>.</summary>
    [Method]
    public UiElement? GetElementById(string id) => ById(id);

    private delegate int ElementListGetter(ulong element, ulong* handles, int capacity);

    private List<UiElement> ElementList(ElementListGetter getter)
    {
        int count = getter(Native, null, 0);
        if (count <= 0)
        {
            return [];
        }

        ulong[] handles = new ulong[count];
        int filled;
        fixed (ulong* p = handles)
        {
            filled = getter(Native, p, handles.Length);
        }

        int take = Math.Clamp(filled, 0, handles.Length);
        var result = new List<UiElement>(take);
        for (int i = 0; i < take; i++)
        {
            if (_system.WrapElement(handles[i]) is { } element)
            {
                result.Add(element);
            }
        }

        return result;
    }

    private bool EnsureValidSelector(string selector)
    {
        if (!IsAlive)
        {
            return false;
        }

        if (Encoding.UTF8.GetByteCount(selector) > MaxSelectorBytes)
        {
            throw new ValueException($"selector is longer than {MaxSelectorBytes} bytes");
        }

        return true;
    }

    /// <summary>The first element matching <paramref name="selector"/> below this one (this element too when called on a document), or nothing.</summary>
    [Method]
    public UiElement? QuerySelector(string selector)
    {
        if (!EnsureValidSelector(selector))
        {
            return null;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(selector))
        {
            return Wrap(Rml.ElementQuerySelector(Native, p));
        }
    }

    /// <summary>All elements matching <paramref name="selector"/> below this one (this element too when called on a document), skipping internal control parts.</summary>
    [Method]
    public List<UiElement> QuerySelectorAll(string selector)
    {
        if (!EnsureValidSelector(selector))
        {
            return [];
        }

        fixed (byte* p = Utf8.ToZeroTerminated(selector))
        {
            byte* pin = p;
            return ElementList((e, handles, capacity) => Rml.ElementQuerySelectorAll(e, pin, handles, capacity));
        }
    }

    /// <summary>The nearest element, this one included and going up, that a selector (<c>.card</c>, <c>#menu</c>, <c>div.row</c>) matches.</summary>
    [Method]
    public UiElement? Closest(string selector)
    {
        if (!EnsureValidSelector(selector))
        {
            return null;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(selector))
        {
            return Wrap(Rml.ElementClosest(Native, p));
        }
    }

    /// <summary>Whether this element matches a selector.</summary>
    [Method]
    public bool Matches(string selector)
    {
        if (!EnsureValidSelector(selector))
        {
            return false;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(selector))
        {
            return Rml.ElementMatches(Native, p);
        }
    }

    /// <summary>Whether <paramref name="other"/> is this element or inside it.</summary>
    [Method]
    public bool Contains(UiElement? other) => other is not null && Rml.ElementContains(Native, other.Native);

    // ---- Attributes and style ----

    [Method]
    public string? GetAttribute(string name)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            byte* pin = n;
            return UiSystem.ElementTextOrNull(Native, (e, b, c) => Rml.ElementGetAttribute(e, pin, b, c));
        }
    }

    [Method]
    public bool HasAttribute(string name)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            return Rml.ElementHasAttribute(Native, n);
        }
    }

    [Method]
    public void SetAttribute(string name, string value)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        fixed (byte* v = Utf8.ToZeroTerminated(value))
        {
            Rml.ElementSetAttribute(Native, n, v);
        }
    }

    [Method]
    public void RemoveAttribute(string name)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            Rml.ElementRemoveAttribute(Native, n);
        }
    }

    /// <summary>Sets an inline style (<c>set_property("width", "120px")</c>); false when the name or the value is not valid CSS.</summary>
    [Method]
    public bool SetProperty(string name, string value)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        fixed (byte* v = Utf8.ToZeroTerminated(value))
        {
            return Rml.ElementSetProperty(Native, n, v);
        }
    }

    [Method]
    public void RemoveProperty(string name)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            Rml.ElementRemoveProperty(Native, n);
        }
    }

    [Method]
    public void SetPseudoClass(string name, bool on)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            Rml.ElementSetPseudoClass(Native, n, on);
        }
    }

    [Method]
    public bool HasPseudoClass(string name)
    {
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            return Rml.ElementIsPseudoClassSet(Native, n);
        }
    }

    // ---- State ----

    [Method]
    public bool Focus() => Rml.ElementFocus(Native);

    [Method]
    public void Blur() => Rml.ElementBlur(Native);

    /// <summary>Clicks the element as if the pointer had.</summary>
    [Method]
    public void Click() => Rml.ElementClick(Native);

    [Method]
    public void ScrollIntoView(bool alignWithTop = true) => Rml.ElementScrollIntoView(Native, alignWithTop);

    /// <summary>The element's border box on the screen in pixels, as the last update laid it out: <c>x, y, width, height</c>.</summary>
    [Method]
    public (float X, float Y, float Width, float Height) Rect()
    {
        ArRect rect;
        return Rml.ElementGetRect(Native, &rect) ? (rect.X, rect.Y, rect.Width, rect.Height) : default;
    }

    /// <summary>The element's border box as a table with <c>x</c>, <c>y</c>, <c>left</c>, <c>top</c>, <c>width</c>, <c>height</c>, <c>right</c> and <c>bottom</c> (all 0 for a dead element).</summary>
    [Method]
    public ScriptTable GetBoundingClientRect()
    {
        ArRect rect = default;
        _ = Rml.ElementGetRect(Native, &rect);
        return new ScriptRecord()
            .With("x", Weft.Reflection.Value.Float(rect.X))
            .With("y", Weft.Reflection.Value.Float(rect.Y))
            .With("left", Weft.Reflection.Value.Float(rect.X))
            .With("top", Weft.Reflection.Value.Float(rect.Y))
            .With("width", Weft.Reflection.Value.Float(rect.Width))
            .With("height", Weft.Reflection.Value.Float(rect.Height))
            .With("right", Weft.Reflection.Value.Float(rect.X + rect.Width))
            .With("bottom", Weft.Reflection.Value.Float(rect.Y + rect.Height));
    }

    // ---- Events ----

    /// <summary>
    /// Calls <paramref name="handler"/> with a <see cref="UiEvent"/> whenever an event of this type (<c>click</c>, <c>mousedown</c>, <c>keydown</c>, <c>change</c>, <c>focus</c>...) reaches the element on its way up from
    /// what was hit, or, with <paramref name="capture"/>, on its way down. Returns a number for <see cref="UiSystem.Unlisten"/>. The listener goes when the element does.
    /// </summary>
    [Method]
    public long Listen(string type, ScriptFunction handler, bool capture = false)
    {
        ulong token = _system.Listen(this, type, capture, handler);
        if (token != 0)
        {
            ScriptScope.OnReload(() => _system.Unlisten((long)token)); // a module that is reloaded listens again
        }

        return (long)token;
    }

    /// <summary>The DOM spelling of <see cref="Listen"/>. Returns the listener token.</summary>
    [Method(Name = "add_event_listener")]
    public long AddEventListener(string type, ScriptFunction handler, bool capture = false) => Listen(type, handler, capture);

    /// <summary>Takes back a listener of this element (the number <see cref="Listen"/> returned); the same as <see cref="UiSystem.Unlisten"/>.</summary>
    [Method]
    public bool Unlisten(long token) => _system.Unlisten(token);

    /// <summary>The DOM spelling of <see cref="Unlisten"/>.</summary>
    [Method(Name = "remove_event_listener")]
    public bool RemoveEventListener(long token) => Unlisten(token);

    /// <summary>Dispatches an event of <paramref name="type"/> on this element. Returns true if it was not canceled, false if canceled or the element is dead.</summary>
    [Method]
    public bool DispatchEvent(string type, bool bubbles = false, bool cancelable = false)
    {
        fixed (byte* p = Utf8.ToZeroTerminated(type))
        {
            return Rml.ElementDispatchEvent(Native, p, bubbles, cancelable);
        }
    }

    // ---- JavaScript of the page ----

    /// <summary>The bytes that the JavaScript of this document has allocated: -1 when it has none (or this is not a document), 0 when its scripts have been turned off.</summary>
    public long JavaScriptMemory => Rml.DocumentJavascriptMemory(Native);

    /// <summary>
    /// Gives a value (a number, string, boolean, nil, list or table of named fields, at most 1 MiB and 64 levels) to the handler that the document's JavaScript set with <c>game.on(name, …)</c>. False when there is
    /// none. In Luau: <c>document:post(name, value)</c>.
    /// </summary>
    public bool Post(string name, Weft.Reflection.Value value) => UiSystem.PostToPage(this, name, value);

    void IVariadicCalls.CallVariadic(string method, ReadOnlySpan<Weft.Reflection.Value> arguments)
    {
        if (arguments.Length is < 1 or > 2 || arguments[0].Kind != ValueKind.String)
        {
            throw new ValueException("expected post(name, value)");
        }

        Post(arguments[0].ToStringValue(), arguments.Length > 1 ? arguments[1] : default);
    }

    /// <summary>
    /// Calls <paramref name="handler"/> with the value each time the document's JavaScript calls <c>game.post(name, value)</c>. The value is a copy, and data from the page: a page of a mod may send anything. Returns a
    /// number for <see cref="UiSystem.Unlisten"/>.
    /// </summary>
    [Method]
    public long OnPost(string name, ScriptFunction handler)
    {
        ulong document = DocumentHandle();
        try
        {
            ulong token = _system.ListenForPost(this, document, name, handler);
            if (token != 0)
            {
                ScriptScope.OnReload(() => _system.Unlisten((long)token));
            }

            return (long)token;
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    protected override void OnDestroyed()
    {
        _classList?.Destroy();
        _classList = null;
        _style?.Destroy();
        _style = null;
        _system.UntrackElement(this);
        // An element that was only ever the script's is destroyed with its last handle; one in a tree stays.
        Rml.ElementRelease(Native);
        if (_origin != 0)
        {
            Rml.ElementRelease(_origin);
        }
    }
}

/// <summary>The class list of a <see cref="UiElement"/> (<c>el.class_list</c>), supporting <c>add</c>, <c>remove</c>, <c>toggle</c> and <c>contains</c>.</summary>
[WeftClass]
public sealed unsafe partial class UiClassList : EngineObject, IVariadicCalls
{
    private readonly UiElement _element;

    internal UiClassList(UiElement element) => _element = element;

    /// <summary>Adds a class name to the element.</summary>
    public void Add(string name)
    {
        if (!_element.IsAlive || name.Length == 0)
        {
            return;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(name))
        {
            Rml.ElementSetClass(_element.Native, p, true);
        }
    }

    /// <summary>Removes a class name from the element.</summary>
    public void Remove(string name)
    {
        if (!_element.IsAlive || name.Length == 0)
        {
            return;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(name))
        {
            Rml.ElementSetClass(_element.Native, p, false);
        }
    }

    /// <summary>Toggles a class name on the element (or forces it on/off when <paramref name="force"/> is given). Returns whether the class is now set.</summary>
    [Method]
    public bool Toggle(string name, bool? force = null)
    {
        if (!_element.IsAlive || name.Length == 0)
        {
            return false;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(name))
        {
            bool has = Rml.ElementHasClass(_element.Native, p);
            bool on = force ?? !has;
            Rml.ElementSetClass(_element.Native, p, on);
            return on;
        }
    }

    /// <summary>Whether the element has the given class name.</summary>
    [Method]
    public bool Contains(string name)
    {
        if (!_element.IsAlive || name.Length == 0)
        {
            return false;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(name))
        {
            return Rml.ElementHasClass(_element.Native, p);
        }
    }

    void IVariadicCalls.CallVariadic(string method, ReadOnlySpan<Value> arguments)
    {
        switch (method)
        {
            case "add":
                foreach (Value argument in arguments)
                {
                    Add(argument.ToStringValue());
                }

                break;
            case "remove":
                foreach (Value argument in arguments)
                {
                    Remove(argument.ToStringValue());
                }

                break;
            default:
                throw new ValueException($"unknown class_list method '{method}'");
        }
    }
}

/// <summary>The inline style object of a <see cref="UiElement"/> (<c>el.style</c>), supporting <c>css_text</c>, <c>get_property_value</c>, <c>set_property</c> and <c>remove_property</c>.</summary>
[WeftClass]
public sealed unsafe partial class UiStyle : EngineObject
{
    private readonly UiElement _element;

    internal UiStyle(UiElement element) => _element = element;

    /// <summary>The element's inline CSS declarations.</summary>
    [Property]
    public string CssText
    {
        get => !_element.IsAlive ? "" : UiSystem.ElementText(_element.Native, static (e, b, c) => Rml.ElementGetCssText(e, b, c));
        set
        {
            if (!_element.IsAlive)
            {
                return;
            }

            fixed (byte* p = Utf8.ToZeroTerminated(value))
            {
                Rml.ElementSetCssText(_element.Native, p);
            }
        }
    }

    /// <summary>Returns the inline value of a CSS property (camelCase or kebab-case), or empty string when unset.</summary>
    [Method]
    public string GetPropertyValue(string name)
    {
        if (!_element.IsAlive)
        {
            return "";
        }

        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            byte* pin = n;
            return UiSystem.ElementText(_element.Native, (e, b, c) => Rml.ElementGetProperty(e, pin, b, c));
        }
    }

    /// <summary>Sets an inline CSS property (camelCase or kebab-case). False when the name or value is not valid CSS or the element is dead.</summary>
    [Method]
    public bool SetProperty(string name, string value) => _element.IsAlive && _element.SetProperty(name, value);

    /// <summary>Removes an inline CSS property (camelCase or kebab-case).</summary>
    [Method]
    public void RemoveProperty(string name)
    {
        if (_element.IsAlive)
        {
            _element.RemoveProperty(name);
        }
    }
}
