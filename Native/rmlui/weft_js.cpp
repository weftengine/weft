#include "weft_js_internal.h"

namespace weft::js
{
namespace detail
{
    // ---- Setting up a runtime ----

    void Define(JSContext* context, JSValueConst object, const char* name, Function function, int length)
    {
        JS_DefinePropertyValueStr(context, object, name, JS_NewCFunction(context, function, name, length), JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
    }

    void DefineMagic(JSContext* context, JSValueConst object, const char* name, JSCFunctionMagic* function, int length, int magic)
    {
        JSValue made = JS_NewCFunctionMagic(context, function, name, length, JS_CFUNC_generic_magic, magic);
        JS_DefinePropertyValueStr(context, object, name, made, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
    }

    JSCFunctionListEntry CFuncEntry(const char* name, uint8_t length, JSCFunction* function)
    {
        JSCFunctionListEntry entry{};
        entry.name = name;
        entry.prop_flags = JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE;
        entry.def_type = JS_DEF_CFUNC;
        entry.u.func.length = length;
        entry.u.func.cproto = JS_CFUNC_generic;
        entry.u.func.cfunc.generic = function;
        return entry;
    }

    JSCFunctionListEntry CFuncMagicEntry(const char* name, uint8_t length, JSCFunctionMagic* function, int16_t magic)
    {
        JSCFunctionListEntry entry{};
        entry.name = name;
        entry.prop_flags = JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE;
        entry.def_type = JS_DEF_CFUNC;
        entry.magic = magic;
        entry.u.func.length = length;
        entry.u.func.cproto = JS_CFUNC_generic_magic;
        entry.u.func.cfunc.generic_magic = function;
        return entry;
    }

    JSCFunctionListEntry PropInt32Entry(const char* name, int32_t value, uint8_t flags = JS_PROP_ENUMERABLE)
    {
        JSCFunctionListEntry entry{};
        entry.name = name;
        entry.prop_flags = flags;
        entry.def_type = JS_DEF_PROP_INT32;
        entry.u.i32 = value;
        return entry;
    }

    using Getter = JSValue(JSContext*, JSValueConst, int);
    using Setter = JSValue(JSContext*, JSValueConst, JSValueConst, int);

    void DefineProperty(JSContext* context, JSValueConst object, const char* name, Getter* get, Setter* set, int magic)
    {
        JSCFunctionType type;
        type.getter_magic = get;
        JSValue getter = JS_NewCFunction2(context, type.generic, name, 0, JS_CFUNC_getter_magic, magic);
        JSValue setter = JS_UNDEFINED;
        if (set != nullptr)
        {
            type.setter_magic = set;
            setter = JS_NewCFunction2(context, type.generic, name, 1, JS_CFUNC_setter_magic, magic);
        }

        JSAtom atom = JS_NewAtom(context, name);
        JS_DefinePropertyGetSet(context, object, atom, getter, setter, JS_PROP_CONFIGURABLE | JS_PROP_ENUMERABLE);
        JS_FreeAtom(context, atom);
    }

    bool SetUpClasses(Page& page)
    {
        JSRuntime* runtime = page.runtime;
        static JSClassDef node = { "Node", NodeFinalizer, NodeMark, nullptr, nullptr };
        static JSClassDef group = { "NodeGroup", GroupFinalizer, GroupMark, nullptr, nullptr };
        static JSClassDef event = { "Event", EventFinalizer, nullptr, nullptr, nullptr };
        static JSClassDef style = { "CSSStyleDeclaration", HeldFinalizer, HeldMark, nullptr, &g_styleExotic };
        static JSClassDef computedStyle = { "CSSStyleDeclaration", HeldFinalizer, HeldMark, nullptr, &g_computedStyleExotic };
        static JSClassDef classList = { "DOMTokenList", HeldFinalizer, HeldMark, nullptr, nullptr };
        static JSClassDef dataset = { "DOMStringMap", HeldFinalizer, HeldMark, nullptr, &g_datasetExotic };
        static JSClassDef abortController = { "AbortController", AbortControllerFinalizer, AbortControllerMark, nullptr, nullptr };
        static JSClassDef abortSignal = { "AbortSignal", AbortSignalFinalizer, AbortSignalMark, nullptr, nullptr };
        const std::pair<JSClassID*, const JSClassDef*> classes[] = { { &g_nodeClass, &node }, { &g_groupClass, &group }, { &g_eventClass, &event },
            { &g_styleClass, &style }, { &g_computedStyleClass, &computedStyle }, { &g_classListClass, &classList }, { &g_datasetClass, &dataset },
            { &g_abortControllerClass, &abortController }, { &g_abortSignalClass, &abortSignal } };
        for (const auto& [id, definition] : classes)
        {
            JS_NewClassID(runtime, id);
            if (JS_NewClass(runtime, *id, definition) < 0)
                return false;
        }

        return true;
    }

    void SetUpGlobals(Page& page)
    {
        JSContext* context = page.context;

        // Node's prototype; that of elements, which inherits it, hangs on it as `element`.
        JSValue node = JS_NewObject(context);
        const std::pair<const char*, int> relatives[] = { { "parentNode", kParent }, { "parentElement", kParentElement },
            { "firstChild", kFirst }, { "lastChild", kLast }, { "nextSibling", kNext }, { "previousSibling", kPrevious } };
        for (const auto& [name, which] : relatives)
            DefineProperty(context, node, name, GetRelative, nullptr, which);
        DefineProperty(context, node, "childNodes", GetChildren, nullptr, 0);
        DefineProperty(context, node, "nodeType", GetNode, nullptr, kNodeType);
        DefineProperty(context, node, "nodeName", GetNode, nullptr, kNodeName);
        DefineProperty(context, node, "nodeValue", GetNode, SetNode, kNodeValue);
        DefineProperty(context, node, "data", GetNode, SetNode, kData);
        DefineProperty(context, node, "textContent", GetNode, SetNode, kTextContent);
        DefineProperty(context, node, "isConnected", GetNode, nullptr, kIsConnected);
        DefineProperty(context, node, "ownerDocument", GetNode, nullptr, kOwnerDocument);
        static const JSCFunctionListEntry kNodeMethods[] = {
            CFuncEntry("appendChild", 1, AppendChild),
            CFuncEntry("insertBefore", 2, InsertBefore),
            CFuncEntry("removeChild", 1, RemoveChild),
            CFuncEntry("replaceChild", 2, ReplaceChild),
            CFuncEntry("remove", 0, Remove),
            CFuncMagicEntry("before", 0, EditAtSelf, kBefore),
            CFuncMagicEntry("after", 0, EditAtSelf, kAfter),
            CFuncMagicEntry("replaceWith", 0, EditAtSelf, kReplaceWith),
            CFuncEntry("cloneNode", 1, CloneNode),
            CFuncEntry("contains", 1, Contains),
            CFuncEntry("addEventListener", 2, AddEventListener),
            CFuncEntry("removeEventListener", 2, RemoveEventListener),
            CFuncEntry("dispatchEvent", 1, DispatchEvent),
        };
        JS_SetPropertyFunctionList(context, node, kNodeMethods, sizeof(kNodeMethods) / sizeof(kNodeMethods[0]));

        JSValue fragment = JS_NewObjectProto(context, node);
        DefineProperty(context, fragment, "children", GetChildren, nullptr, 1);
        DefineProperty(context, fragment, "firstElementChild", GetRelative, nullptr, kFirstElement);
        DefineProperty(context, fragment, "lastElementChild", GetRelative, nullptr, kLastElement);
        DefineProperty(context, fragment, "childElementCount", GetChildElementCount, nullptr, 0);
        static const JSCFunctionListEntry kFragmentMethods[] = {
            CFuncEntry("append", 0, AppendNodes),
            CFuncEntry("prepend", 0, PrependNodes),
            CFuncEntry("replaceChildren", 0, ReplaceChildren),
            CFuncMagicEntry("querySelector", 1, ElementQuery, 0),
            CFuncMagicEntry("querySelectorAll", 1, ElementQuery, 1),
        };
        JS_SetPropertyFunctionList(context, fragment, kFragmentMethods, sizeof(kFragmentMethods) / sizeof(kFragmentMethods[0]));
        page.fragmentProto = fragment;

        JSValue element = JS_NewObjectProto(context, node);
        const std::pair<const char*, int> properties[] = { { "tagName", kTagName }, { "localName", kLocalName }, { "namespaceURI", kNamespace },
            { "attributes", kAttributes }, { "options", kOptions } };
        for (const auto& [name, which] : properties)
            DefineProperty(context, element, name, GetElement, nullptr, which);
        const std::pair<const char*, int> settable[] = { { "id", kId }, { "className", kClassName }, { "type", kType }, { "value", kValue }, { "checked", kChecked },
            { "disabled", kDisabled }, { "selected", kSelected }, { "selectedIndex", kSelectedIndex }, { "innerHTML", kInnerHtml } };
        for (const auto& [name, which] : settable)
            DefineProperty(context, element, name, GetElement, SetElement, which);
        DefineProperty(context, element, "children", GetChildren, nullptr, 1);
        DefineProperty(context, element, "firstElementChild", GetRelative, nullptr, kFirstElement);
        DefineProperty(context, element, "lastElementChild", GetRelative, nullptr, kLastElement);
        DefineProperty(context, element, "nextElementSibling", GetRelative, nullptr, kNextElement);
        DefineProperty(context, element, "previousElementSibling", GetRelative, nullptr, kPreviousElement);
        DefineProperty(context, element, "childElementCount", GetChildElementCount, nullptr, 0);
        DefineProperty(context, element, "style", GetStyleObject, SetStyleObject, 0);
        DefineProperty(context, element, "classList", GetStyleObject, nullptr, 1);
        DefineProperty(context, element, "dataset", GetStyleObject, nullptr, 2);
        for (int i = 0; i < kEventCount; i++)
            DefineProperty(context, element, (std::string("on") + kEventNames[i].dom).c_str(), GetHandler, SetHandler, i);
        static const JSCFunctionListEntry kElementMethods[] = {
            CFuncEntry("getAttribute", 1, GetAttribute),
            CFuncEntry("setAttribute", 2, SetAttribute),
            CFuncEntry("hasAttribute", 1, HasAttribute),
            CFuncEntry("removeAttribute", 1, RemoveAttribute),
            CFuncEntry("focus", 0, Focus),
            CFuncEntry("blur", 0, Blur),
            CFuncEntry("click", 0, Click),
            CFuncEntry("getBoundingClientRect", 0, GetRect),
            CFuncEntry("append", 0, AppendNodes),
            CFuncEntry("prepend", 0, PrependNodes),
            CFuncEntry("replaceChildren", 0, ReplaceChildren),
            CFuncEntry("matches", 1, MatchesSelector),
            CFuncEntry("closest", 1, ClosestSelector),
            CFuncMagicEntry("querySelector", 1, ElementQuery, 0),
            CFuncMagicEntry("querySelectorAll", 1, ElementQuery, 1),
        };
        JS_SetPropertyFunctionList(context, element, kElementMethods, sizeof(kElementMethods) / sizeof(kElementMethods[0]));
        JSValue global = JS_GetGlobalObject(context);
        auto defineInterface = [&](const char* name, JSValueConst proto) {
            JSValue ctor = JS_NewCFunction2(context, AbortSignalConstructor, name, 0, JS_CFUNC_constructor, 0);
            JS_SetConstructor(context, ctor, proto);
            JS_DefinePropertyValueStr(context, global, name, ctor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        };

        defineInterface("Node", node);
        static const JSCFunctionListEntry kNodeTypes[] = {
            PropInt32Entry("ELEMENT_NODE", 1),
            PropInt32Entry("TEXT_NODE", 3),
            PropInt32Entry("COMMENT_NODE", 8),
            PropInt32Entry("DOCUMENT_NODE", 9),
            PropInt32Entry("DOCUMENT_FRAGMENT_NODE", 11),
        };
        JSValue nodeCtor = JS_GetPropertyStr(context, global, "Node");
        JS_SetPropertyFunctionList(context, node, kNodeTypes, sizeof(kNodeTypes) / sizeof(kNodeTypes[0]));
        JS_SetPropertyFunctionList(context, nodeCtor, kNodeTypes, sizeof(kNodeTypes) / sizeof(kNodeTypes[0]));
        JS_FreeValue(context, nodeCtor);

        defineInterface("DocumentFragment", fragment);
        JSValue shadowRoot = JS_NewObjectProto(context, fragment);
        defineInterface("ShadowRoot", shadowRoot);
        JS_FreeValue(context, shadowRoot);

        JSValue characterData = JS_NewObjectProto(context, node);
        defineInterface("CharacterData", characterData);
        JSValue textProto = JS_NewObjectProto(context, characterData);
        defineInterface("Text", textProto);
        page.textProto = textProto;
        JSValue commentProto = JS_NewObjectProto(context, characterData);
        defineInterface("Comment", commentProto);
        page.commentProto = commentProto;
        JS_FreeValue(context, characterData);

        defineInterface("Element", element);
        JSValue htmlElement = JS_NewObjectProto(context, element);
        defineInterface("HTMLElement", htmlElement);
        page.htmlElementProto = htmlElement;
        constexpr std::pair<const char*, const char*> kHtmlElementInterfaces[] = {
            { "div", "HTMLDivElement" }, { "span", "HTMLSpanElement" }, { "p", "HTMLParagraphElement" },
            { "a", "HTMLAnchorElement" }, { "button", "HTMLButtonElement" }, { "input", "HTMLInputElement" },
            { "textarea", "HTMLTextAreaElement" }, { "select", "HTMLSelectElement" }, { "option", "HTMLOptionElement" },
            { "form", "HTMLFormElement" }, { "label", "HTMLLabelElement" }, { "ul", "HTMLUListElement" },
            { "ol", "HTMLOListElement" }, { "li", "HTMLLIElement" }, { "img", "HTMLImageElement" },
            { "iframe", "HTMLIFrameElement" }, { "frame", "HTMLFrameElement" }, { "script", "HTMLScriptElement" },
            { "style", "HTMLStyleElement" }, { "link", "HTMLLinkElement" }, { "template", "HTMLTemplateElement" },
            { "canvas", "HTMLCanvasElement" }, { "video", "HTMLVideoElement" }, { "audio", "HTMLAudioElement" },
            { "body", "HTMLBodyElement" }, { "head", "HTMLHeadElement" }, { "html", "HTMLHtmlElement" },
            { "table", "HTMLTableElement" }, { "tr", "HTMLTableRowElement" }, { "object", "HTMLObjectElement" },
        };
        for (const auto& [tag, iface] : kHtmlElementInterfaces)
        {
            JSValue tagProto = JS_NewObjectProto(context, htmlElement);
            defineInterface(iface, tagProto);
            page.tagProtos.emplace(tag, tagProto);
        }

        JSValue svgElement = JS_NewObjectProto(context, element);
        defineInterface("SVGElement", svgElement);
        JSValue svgSvgElement = JS_NewObjectProto(context, svgElement);
        defineInterface("SVGSVGElement", svgSvgElement);
        JS_FreeValue(context, svgSvgElement);
        JS_FreeValue(context, svgElement);

        JSValue mathmlElement = JS_NewObjectProto(context, element);
        defineInterface("MathMLElement", mathmlElement);
        JS_FreeValue(context, mathmlElement);

        JS_FreeValue(context, element);
        JS_SetClassProto(context, g_nodeClass, node);

        JSValue event = JS_NewObject(context);
        static const JSCFunctionListEntry kEventMethods[] = {
            CFuncMagicEntry("preventDefault", 0, CallEvent, kPreventDefault),
            CFuncMagicEntry("stopPropagation", 0, CallEvent, kStopPropagation),
            CFuncMagicEntry("stopImmediatePropagation", 0, CallEvent, kStopImmediate),
            CFuncMagicEntry("initEvent", 1, CallEvent, kInitEvent),
        };
        JS_SetPropertyFunctionList(context, event, kEventMethods, sizeof(kEventMethods) / sizeof(kEventMethods[0]));
        DefineProperty(context, event, "defaultPrevented", GetEventFlag, nullptr, 0);
        DefineProperty(context, event, "bubbles", GetEventFlag, nullptr, 1);
        DefineProperty(context, event, "cancelable", GetEventFlag, nullptr, 2);
        DefineProperty(context, event, "composed", GetEventFlag, nullptr, 3);
        DefineProperty(context, event, "isTrusted", GetEventFlag, nullptr, 4);
        static const JSCFunctionListEntry kEventPhases[] = {
            PropInt32Entry("NONE", 0),
            PropInt32Entry("CAPTURING_PHASE", 1),
            PropInt32Entry("AT_TARGET", 2),
            PropInt32Entry("BUBBLING_PHASE", 3),
        };
        JS_SetPropertyFunctionList(context, event, kEventPhases, sizeof(kEventPhases) / sizeof(kEventPhases[0]));
        JSValue eventCtor = JS_NewCFunction2(context, EventConstructor, "Event", 1, JS_CFUNC_constructor, 0);
        JS_SetPropertyFunctionList(context, eventCtor, kEventPhases, sizeof(kEventPhases) / sizeof(kEventPhases[0]));
        JS_SetConstructor(context, eventCtor, event);
        JSValue customEvent = JS_NewObjectProto(context, event);
        JSValue customEventCtor = JS_NewCFunction2(context, CustomEventConstructor, "CustomEvent", 1, JS_CFUNC_constructor, 0);
        JS_SetConstructor(context, customEventCtor, customEvent);
        page.customEventProto = customEvent;
        JS_SetClassProto(context, g_eventClass, event);

        JSValue style = JS_NewObject(context);
        static const JSCFunctionListEntry kStyleMethods[] = {
            CFuncMagicEntry("setProperty", 2, CallStyle, kSetProperty),
            CFuncMagicEntry("removeProperty", 1, CallStyle, kRemoveProperty),
            CFuncMagicEntry("getPropertyValue", 1, CallStyle, kGetPropertyValue),
        };
        JS_SetPropertyFunctionList(context, style, kStyleMethods, sizeof(kStyleMethods) / sizeof(kStyleMethods[0]));
        JS_SetClassProto(context, g_styleClass, style);

        JSValue computedStyle = JS_NewObject(context);
        static const JSCFunctionListEntry kComputedStyleMethods[] = {
            CFuncMagicEntry("setProperty", 2, CallComputedStyle, kSetProperty),
            CFuncMagicEntry("removeProperty", 1, CallComputedStyle, kRemoveProperty),
            CFuncMagicEntry("getPropertyValue", 1, CallComputedStyle, kGetPropertyValue),
        };
        JS_SetPropertyFunctionList(context, computedStyle, kComputedStyleMethods, sizeof(kComputedStyleMethods) / sizeof(kComputedStyleMethods[0]));
        JS_SetClassProto(context, g_computedStyleClass, computedStyle);

        JSValue classList = JS_NewObject(context);
        static const JSCFunctionListEntry kClassListMethods[] = {
            CFuncMagicEntry("add", 1, CallClassList, kAdd),
            CFuncMagicEntry("remove", 1, CallClassList, kRemoveClass),
            CFuncMagicEntry("toggle", 1, CallClassList, kToggle),
            CFuncMagicEntry("contains", 1, CallClassList, kHas),
        };
        JS_SetPropertyFunctionList(context, classList, kClassListMethods, sizeof(kClassListMethods) / sizeof(kClassListMethods[0]));
        JS_SetClassProto(context, g_classListClass, classList);

        JSValue dataset = JS_NewObject(context);
        JS_SetClassProto(context, g_datasetClass, dataset);

        JSValue abortSignal = JS_NewObject(context);
        DefineProperty(context, abortSignal, "aborted", AbortSignalGet, nullptr, 0);
        DefineProperty(context, abortSignal, "reason", AbortSignalGet, nullptr, 1);
        DefineProperty(context, abortSignal, "onabort", AbortSignalGet, AbortSignalSetOnAbort, 2);
        static const JSCFunctionListEntry kAbortSignalMethods[] = {
            CFuncEntry("throwIfAborted", 0, AbortSignalThrowIfAborted),
            CFuncMagicEntry("addEventListener", 2, AbortSignalListen, 1),
            CFuncMagicEntry("removeEventListener", 2, AbortSignalListen, 0),
        };
        JS_SetPropertyFunctionList(context, abortSignal, kAbortSignalMethods, sizeof(kAbortSignalMethods) / sizeof(kAbortSignalMethods[0]));
        JSValue abortSignalCtor = JS_NewCFunction2(context, AbortSignalConstructor, "AbortSignal", 0, JS_CFUNC_constructor, 0);
        Define(context, abortSignalCtor, "abort", AbortSignalStaticAbort, 0);
        JS_SetConstructor(context, abortSignalCtor, abortSignal);
        JS_SetClassProto(context, g_abortSignalClass, abortSignal);

        JSValue abortController = JS_NewObject(context);
        DefineProperty(context, abortController, "signal", AbortControllerGetSignal, nullptr, 0);
        Define(context, abortController, "abort", AbortControllerAbort, 0);
        JSValue abortControllerCtor = JS_NewCFunction2(context, AbortControllerConstructor, "AbortController", 0, JS_CFUNC_constructor, 0);
        JS_SetConstructor(context, abortControllerCtor, abortController);
        JS_SetClassProto(context, g_abortControllerClass, abortController);

        JSValue documentProto = JS_NewObjectProto(context, node);
        JSValue document = JS_NewObjectProto(context, documentProto);
        static const JSCFunctionListEntry kDocumentMethods[] = {
            CFuncMagicEntry("getElementById", 1, CallDocument, kById),
            CFuncMagicEntry("querySelector", 1, CallDocument, kQuery),
            CFuncMagicEntry("querySelectorAll", 1, CallDocument, kQueryAll),
            CFuncMagicEntry("createElement", 1, CallDocument, kCreateElement),
            CFuncMagicEntry("createElementNS", 1, CallDocument, kCreateElementNs),
            CFuncMagicEntry("createTextNode", 1, CallDocument, kCreateText),
            CFuncMagicEntry("createComment", 1, CallDocument, kCreateComment),
            CFuncMagicEntry("createDocumentFragment", 1, CallDocument, kCreateFragment),
            CFuncMagicEntry("createEvent", 1, CallDocument, kCreateEvent),
            CFuncMagicEntry("contains", 1, CallDocument, kContains),
            CFuncMagicEntry("addEventListener", 1, CallDocument, kListen),
            CFuncMagicEntry("removeEventListener", 1, CallDocument, kUnlisten),
            CFuncMagicEntry("dispatchEvent", 1, CallDocument, kDispatch),
        };
        JS_SetPropertyFunctionList(context, document, kDocumentMethods, sizeof(kDocumentMethods) / sizeof(kDocumentMethods[0]));
        DefineProperty(context, document, "body", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "documentElement", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "head", GetDocument, nullptr, kHead);
        DefineProperty(context, document, "nodeType", GetDocument, nullptr, kDocumentNodeType);
        DefineProperty(context, document, "nodeName", GetDocument, nullptr, kDocumentNodeName);
        DefineProperty(context, document, "childNodes", GetDocument, nullptr, kChildNodes);
        DefineProperty(context, document, "activeElement", GetDocument, nullptr, kActiveElement);
        DefineProperty(context, document, "parentNode", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "parentElement", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "ownerDocument", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "firstChild", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "lastChild", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "nextSibling", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "previousSibling", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "nodeValue", GetDocument, SetDocumentNoop, kDocumentNull);
        DefineProperty(context, document, "data", GetDocument, SetDocumentNoop, kDocumentUndefined);
        DefineProperty(context, document, "textContent", GetDocument, SetDocumentNoop, kDocumentNull);
        DefineProperty(context, document, "isConnected", GetDocument, nullptr, kDocumentConnected);
        for (int i = 0; i < kEventCount; i++)
            DefineProperty(context, document, (std::string("on") + kEventNames[i].dom).c_str(), GetDocumentHandler, SetDocumentHandler, i);
        page.documentObject = document;

        defineInterface("Document", documentProto);
        JS_FreeValue(context, documentProto);
        JS_DefinePropertyValueStr(context, global, "window", JS_DupValue(context, global), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, global, "self", JS_DupValue(context, global), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, global, "document", JS_DupValue(context, document), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, global, "Event", eventCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_DefinePropertyValueStr(context, global, "CustomEvent", customEventCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_DefinePropertyValueStr(context, global, "AbortController", abortControllerCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_DefinePropertyValueStr(context, global, "AbortSignal", abortSignalCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        static const JSCFunctionListEntry kGlobalMethods[] = {
            CFuncEntry("getComputedStyle", 1, GetComputedStyle),
            CFuncMagicEntry("addEventListener", 2, CallDocument, kListen),
            CFuncMagicEntry("removeEventListener", 2, CallDocument, kUnlisten),
            CFuncMagicEntry("dispatchEvent", 1, CallDocument, kDispatch),
            CFuncMagicEntry("setTimeout", 2, SetTimer, kTimeout),
            CFuncMagicEntry("setInterval", 2, SetTimer, kInterval),
            CFuncMagicEntry("requestAnimationFrame", 1, SetTimer, kFrame),
            CFuncEntry("clearTimeout", 1, ClearTimer),
            CFuncEntry("clearInterval", 1, ClearTimer),
            CFuncEntry("cancelAnimationFrame", 1, ClearTimer),
        };
        JS_SetPropertyFunctionList(context, global, kGlobalMethods, sizeof(kGlobalMethods) / sizeof(kGlobalMethods[0]));
        for (int i = 0; i < kEventCount; i++)
            DefineProperty(context, global, (std::string("on") + kEventNames[i].dom).c_str(), GetDocumentHandler, SetDocumentHandler, kEventCount + i);

        JSValue console = JS_NewObject(context);
        static const JSCFunctionListEntry kConsoleMethods[] = {
            CFuncMagicEntry("log", 1, Console, (int16_t)Rml::Log::LT_INFO),
            CFuncMagicEntry("info", 1, Console, (int16_t)Rml::Log::LT_INFO),
            CFuncMagicEntry("debug", 1, Console, (int16_t)Rml::Log::LT_DEBUG),
            CFuncMagicEntry("warn", 1, Console, (int16_t)Rml::Log::LT_WARNING),
            CFuncMagicEntry("error", 1, Console, (int16_t)Rml::Log::LT_ERROR),
        };
        JS_SetPropertyFunctionList(context, console, kConsoleMethods, sizeof(kConsoleMethods) / sizeof(kConsoleMethods[0]));
        JS_DefinePropertyValueStr(context, global, "console", console, JS_PROP_C_W_E);

        JSValue game = JS_NewObject(context);
        static const JSCFunctionListEntry kGameMethods[] = {
            CFuncEntry("post", 2, PostToHost),
            CFuncEntry("on", 2, OnPost),
        };
        JS_SetPropertyFunctionList(context, game, kGameMethods, sizeof(kGameMethods) / sizeof(kGameMethods[0]));
        JS_DefinePropertyValueStr(context, global, "game", game, JS_PROP_C_W_E);
        JS_FreeValue(context, global);
    }

    // Frees the runtime and everything in it; the page object stays.
    void Shutdown(Page& page)
    {
        if (page.context == nullptr)
            return;
        JSContext* context = page.context;
        page.deadline = Now() + 1e9;
        page.timedOut = false;
        std::vector<std::pair<std::string, SyntheticListener*>> synthetic = std::move(page.synthetic);
        page.synthetic.clear();
        Rml::Element* aliveDoc = page.alive.get();
        for (auto& [type, listener] : synthetic)
        {
            listener->page = nullptr;
            if (aliveDoc != nullptr)
                aliveDoc->RemoveEventListener(type, listener, true);
        }

        page.entered.clear();
        page.heldRange.reset();
        page.focusedControl.reset();
        page.focusedValue.clear();
        page.lastFocused.reset();
        g_clickToggles.erase(std::remove_if(g_clickToggles.begin(), g_clickToggles.end(),
            [&page](const PendingClick& c) { return c.page == &page; }), g_clickToggles.end());
        std::map<uint32_t, Timer> timers = std::move(page.timers);
        page.timers.clear();
        for (auto& [id, timer] : timers)
            FreeTimer(page, timer);
        for (auto& [name, function] : page.posted)
            JS_FreeValue(context, function);
        page.posted.clear();
        for (auto& [serial, event] : page.events)
            JS_FreeValue(context, event);
        page.events.clear();
        FreeRejections(page);
        JS_FreeValue(context, page.documentObject);
        JS_FreeValue(context, page.group);
        JS_FreeValue(context, page.fragmentProto);
        JS_FreeValue(context, page.textProto);
        JS_FreeValue(context, page.commentProto);
        JS_FreeValue(context, page.htmlElementProto);
        for (auto& [tag, proto] : page.tagProtos)
            JS_FreeValue(context, proto);
        page.tagProtos.clear();
        JS_FreeValue(context, page.customEventProto);
        page.documentObject = page.group = page.fragmentProto = page.textProto = page.commentProto = page.htmlElementProto = page.customEventProto = JS_UNDEFINED;
        page.context = nullptr;
        JS_FreeContext(context);
        JS_FreeRuntime(page.runtime); // finalizes what is left, which queues its elements
        page.runtime = nullptr;
        page.graveyard.clear();
    }

} // namespace detail

using namespace detail;

void SetLimits(uint64_t memoryBytes, uint32_t stackBytes, double milliseconds, double frameMilliseconds)
{
    g_frameTime = frameMilliseconds > 0 ? frameMilliseconds : 8.0;
    g_memoryLimit = memoryBytes != 0 ? memoryBytes : 64 * 1024 * 1024;
    g_stackLimit = stackBytes != 0 ? stackBytes : 512 * 1024;
    g_timeLimit = milliseconds > 0 ? milliseconds : 50.0;
}

// The language a page gets. Not WeakRef and FinalizationRegistry, whose callbacks would run when memory is freed, at no
// time of the game's choosing. SharedArrayBuffer and Atomics are patched out (quickjs-patches/).
static JSContext* NewContext(JSRuntime* runtime)
{
    JSContext* context = JS_NewContextRaw(runtime);
    if (context != nullptr &&
        (JS_AddIntrinsicBaseObjects(context) != 0 || JS_AddIntrinsicDate(context) != 0 || JS_AddIntrinsicEval(context) != 0 ||
            JS_AddIntrinsicRegExp(context) != 0 || JS_AddIntrinsicJSON(context) != 0 || JS_AddIntrinsicProxy(context) != 0 ||
            JS_AddIntrinsicMapSet(context) != 0 || JS_AddIntrinsicTypedArrays(context) != 0 ||
            JS_AddIntrinsicPromise(context) != 0 || JS_AddIntrinsicAToB(context) != 0 || JS_AddPerformance(context) != 0))
    {
        JS_FreeContext(context);
        return nullptr;
    }

    return context;
}

void Initialise()
{
    Rml::Factory::RegisterEventInstancer(&g_eventInstancer);
    g_owners.clear(); // the numbers of owners are the host's, and another one now
    g_userInputs.clear();
    g_clickToggles.clear();
}

Page* Create(Rml::ElementDocument* document, uint32_t writer)
{
    auto page = std::make_unique<Page>();
    page->document = document;
    page->alive = document->GetObserverPtr();
    page->writer = writer;
    page->url = Rml::StringUtilities::Replace(document->GetSourceURL(), '|', ':');
    page->timeLimit = g_timeLimit;
    page->memoryLimit = g_memoryLimit;
    page->group = page->documentObject = page->fragmentProto = page->textProto = page->commentProto = page->htmlElementProto = page->customEventProto = JS_UNDEFINED;
    page->runtime = JS_NewRuntime2(&g_allocator, page.get());
    if (page->runtime == nullptr)
        return nullptr;
    JS_SetMemoryLimit(page->runtime, (size_t)page->memoryLimit);
    JS_SetInterruptHandler(page->runtime, Interrupt, page.get());
    JS_SetHostPromiseRejectionTracker(page->runtime, RejectionTracker, page.get());
    page->context = NewContext(page->runtime);
    if (page->context == nullptr || !SetUpClasses(*page))
    {
        if (page->context != nullptr)
            JS_FreeContext(page->context);
        JS_FreeRuntime(page->runtime);
        Rml::Log::Message(Rml::Log::LT_ERROR, "%s: no memory for its scripts", page->url.c_str());
        return nullptr;
    }

    JS_SetContextOpaque(page->context, page.get());
    page->group = NewGroup(*page, nullptr);
    SetUpGlobals(*page);
    if (JS_IsException(page->group) || JS_HasException(page->context))
    {
        Rml::Log::Message(Rml::Log::LT_ERROR, "%s: no memory for its scripts", page->url.c_str());
        Shutdown(*page);
        return nullptr;
    }

    const char* sources[] = { "mouseover", "mouseout", "mousedown", "mouseup", "click", "drag", "keydown", "textinput", "focus", "blur", "change" };
    for (const char* type : sources)
    {
        auto* listener = new SyntheticListener();
        listener->page = page.get();
        page->synthetic.emplace_back(type, listener);
        document->AddEventListener(type, listener, true);
    }

    return page.release();
}

void Run(Page* page, const std::string& code, const std::string& file, int line)
{
    Entry entry(*page);
    if (!entry)
        return;
    if (code.size() > kMaxSource)
    {
        Error(*page, "a script larger than 4 MiB is not run: " + file);
        return;
    }

    // The lines before the script are blank, so that an error says the line of the document.
    std::string source = std::string((size_t)std::max(line - 1, 0), '\n') + code;
    JSValue result = JS_Eval(page->context, source.c_str(), source.size(), file.c_str(), JS_EVAL_TYPE_GLOBAL);
    if (JS_IsException(result))
        ReportException(*page);
    JS_FreeValue(page->context, result);
}

void Destroy(Page* page)
{
    if (page->depth > 0 || page->pins > 0)
    {
        page->destroyed = true; // the entry or loop that holds it deletes it
        return;
    }

    EnterScript();
    Shutdown(*page);
    LeaveScript();
    delete page;
}

static void Deliver(Page& page, const std::string& name, const std::string& json);

void BeginFrame()
{
    for (auto& [writer, owner] : g_owners)
    {
        owner.slow = owner.waited ? owner.slow + 1 : std::max(owner.slow - 1, 0);
        owner.waited = false;
        owner.used = std::max(0.0, owner.used - g_frameTime);
        // The game is only slowed: without its pages there may be no menu to leave it by.
        if (writer != 0 && owner.slow >= kMaxSlowFrames)
            owner.off = true;
    }
}

void Update(Page* page)
{
    if (page->off || page->destroyed || page->context == nullptr || page->depth > 0)
        return;
    if (g_owners[page->writer].off)
    {
        page->off = true;
        Error(*page, "its scripts are turned off: the pages of this mod took more than their time of the frame for too long");
        EnterScript();
        Shutdown(*page);
        LeaveScript();
        return;
    }
    for (auto& [serial, event] : page->events)
        JS_FreeValue(page->context, event);
    page->events.clear();

    // A handler may close the document, and the page with it: Pin keeps the page alive until Update returns.
    Pin pin(*page);
    Rml::ObserverPtr<Rml::Element> alive = page->document->GetObserverPtr();
    while (!page->waiting.empty() && HasTimeInFrame(*page))
    {
        auto [name, json] = std::move(page->waiting.front());
        page->waiting.pop_front();
        page->waitingBytes -= name.size() + json.size();
        Deliver(*page, name, json);
        if (!alive || page->off || page->destroyed || page->document->GetParentNode() == nullptr)
            return;
    }

    if (!page->timers.empty())
        RunTimers(*page);
}

bool Post(Page* page, const std::string& name, const std::string& json)
{
    if (page->off || page->destroyed || page->context == nullptr || page->posted.count(name) == 0 || json.size() > kMaxText || JsonDepth(json) > kMaxJsonDepth)
        return false;
    // In the order they were posted: what waits goes first.
    if (!page->waiting.empty() || (g_entries == 0 && !HasTimeInFrame(*page)))
    {
        if (page->waiting.size() >= kMaxWaiting || page->waitingBytes + name.size() + json.size() > kMaxWaitingBytes)
        {
            Error(*page, "messages posted to it are dropped: too many wait for its scripts");
            return false;
        }

        g_owners[page->writer].waited = true;
        page->waitingBytes += name.size() + json.size();
        page->waiting.emplace_back(name, json);
        return true;
    }

    Deliver(*page, name, json);
    return true;
}

static void Deliver(Page& page, const std::string& name, const std::string& json)
{
    Share share(page);
    Entry entry(page);
    auto found = page.posted.find(name);
    if (!entry || found == page.posted.end())
        return;
    JSContext* context = page.context;
    JSValue function = JS_DupValue(context, found->second);
    JSValue value = JS_ParseJSON(context, json.c_str(), json.size(), "[posted]");
    if (JS_IsException(value))
        ReportException(page);
    else
    {
        JSValueConst argument = value;
        JSValue result = JS_Call(context, function, JS_UNDEFINED, 1, &argument);
        if (JS_IsException(result))
            ReportException(page);
        JS_FreeValue(context, result);
    }

    JS_FreeValue(context, value);
    JS_FreeValue(context, function);
}

size_t MemoryUsed(const Page* page)
{
    if (page->runtime == nullptr)
        return 0;
    JSMemoryUsage usage;
    JS_ComputeMemoryUsage(page->runtime, &usage);
    return (size_t)usage.malloc_size;
}

bool IsRunning() { return g_entries > 0; }
}
