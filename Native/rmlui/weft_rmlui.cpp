#include "weft_rmlui_internal.h"

namespace weft::rmlui_detail
{
    // ---- Scripts in documents --------------------------------------------------------------------------------------------------------

    // The host's base stylesheet, put under the rules of every document loaded through this API (RmlUi has none of its own).
    Rml::SharedPtr<Rml::StyleSheetContainer> g_baseSheet;
    bool g_loadingDocument = false;

    // Every document is one of these, so that its <script>s reach the host and the host hears when it is gone.
    class ArDocument final : public Rml::ElementDocument
    {
    public:
        explicit ArDocument(const Rml::String& tag) : Rml::ElementDocument(tag), wantsBase(g_loadingDocument) {}

        // Under the document's own rules. Done before its body is made (the head has been read by then), so that text made while the body is read already has its font.
        void ApplyBase()
        {
            if (!wantsBase || baseApplied || !g_baseSheet)
                return;
            baseApplied = true;
            const Rml::StyleSheetContainer* current = GetStyleSheetContainer();
            SetStyleSheetContainer(current == nullptr ? g_baseSheet : g_baseSheet->CombineStyleSheetContainer(*current));
        }

        void OnChildAdd(Rml::Element* child) override
        {
            ApplyBase();
            Rml::ElementDocument::OnChildAdd(child);
        }

        ~ArDocument() override
        {
            if (page != nullptr)
                weft::js::Destroy(page);
            ScriptCall call;
            if (g_host.document_closed != nullptr)
                g_host.document_closed(g_host.user, DocumentId(this));
        }

        void LoadInlineScript(const Rml::String& content, const Rml::String& source, int line) override { Take({content, source, line, false, NextIsJavaScript()}); }

        void LoadExternalScript(const Rml::String& path) override { Take({"", path, 0, true, NextIsJavaScript()}); }

        // As in a browser, the scripts of the <head> run before the body is there. The others run when the whole page is built, before its load event.
        void RunDeferredScripts()
        {
            std::vector<Script> scripts = std::move(deferred);
            deferred.clear();
            built = true;
            for (const Script& script : scripts)
            {
                if (GetParentNode() == nullptr) // a script before this one closed the document
                    break;
                Execute(script);
            }
        }

        size_t early = 0;             // scripts that are yet to run at once
        std::vector<bool> javascript; // of the scripts that the header gives, in their order
        bool built = false;
        weft::js::Page* page = nullptr; // made when the first JavaScript runs

    private:
        struct Script
        {
            Rml::String content;
            Rml::String source;
            int line;
            bool external;
            bool javascript;
        };

        bool NextIsJavaScript() { return given < javascript.size() && javascript[given++]; }

        void Take(Script script)
        {
            if (!built)
            {
                if (early > 0)
                    early--;
                else
                {
                    deferred.push_back(std::move(script));
                    return;
                }
            }

            Execute(script);
        }

        void Execute(const Script& script)
        {
            if (script.javascript)
                ExecuteJavaScript(script);
            else if (script.external)
            {
                ScriptCall call;
                if (g_host.load_external_script != nullptr)
                    g_host.load_external_script(g_host.user, DocumentId(this), Allocate(this), script.source.c_str());
            }
            else
            {
                ScriptCall call;
                if (g_host.load_inline_script != nullptr)
                    g_host.load_inline_script(g_host.user, DocumentId(this), Allocate(this), script.source.c_str(), script.content.c_str(), (int32_t)script.line);
            }
        }

        // RmlUi writes the colon of a scheme as '|' in its paths.
        static Rml::String Readable(const Rml::String& path) { return Rml::StringUtilities::Replace(path, '|', ':'); }

        void ExecuteJavaScript(const Script& script)
        {
            if (page == nullptr)
                page = weft::js::Create(this, writers.code);
            if (page == nullptr)
                return;
            if (!script.external)
            {
                weft::js::Run(page, script.content, Readable(script.source), script.line);
                return;
            }

            // The file is read as a style sheet is: as the document's writer, who may not be allowed to.
            Rml::String code;
            {
                weft::WriterScope writer(writers.code);
                if (!weft::CanRead(Readable(script.source)))
                    return;
                if (!Rml::GetFileInterface()->LoadFile(Readable(script.source), code))
                {
                    Rml::Log::Message(Rml::Log::LT_ERROR, "the script %s cannot be read", Readable(script.source).c_str());
                    return;
                }
            }

            weft::js::Run(page, code, Readable(script.source), 1);
        }

        std::vector<Script> deferred;
        size_t given = 0;
        bool wantsBase;
        bool baseApplied = false;
    };

    // Timers and the like of the context's pages. A timer may open and close documents.
    void UpdatePages(Rml::Context* context)
    {
        std::vector<Rml::ObserverPtr<Rml::Element>> documents;
        for (int i = 0; i < context->GetNumDocuments(); i++)
            if (auto* mine = dynamic_cast<ArDocument*>(context->GetDocument(i)); mine != nullptr && mine->page != nullptr)
                documents.push_back(mine->GetObserverPtr());
        // Each frame starts with another one, so that the pages of one owner take turns when its share of the frame runs out.
        static size_t first = 0;
        weft::js::BeginFrame();
        first++;
        for (size_t i = 0; i < documents.size(); i++)
            if (auto* mine = dynamic_cast<ArDocument*>(documents[(first + i) % documents.size()].get()))
                weft::js::Update(mine->page);
    }

    class HtmlPlugin final : public Rml::Plugin
    {
        int GetEventClasses() override { return EVT_DOCUMENT; }

        void OnDocumentLoad(Rml::ElementDocument* document) override
        {
            if (auto* mine = dynamic_cast<ArDocument*>(document); mine != nullptr && !mine->built)
                mine->RunDeferredScripts();
        }
    };

    HtmlPlugin g_htmlPlugin;

    Rml::ElementInstancerGeneric<ArDocument> g_documentInstancer;

    // onclick="..." and the other on* attributes: the host compiles the code when the first event comes (the element is not in its document yet while its attributes are read), and its events
    // come back through on_event like any listener's.
    class ArEventListenerInstancer final : public Rml::EventListenerInstancer
    {
    public:
        Rml::EventListener* InstanceEventListener(const Rml::String& value, Rml::Element* element) override
        {
            if (g_host.compile_inline_handler == nullptr || element == nullptr)
                return nullptr;
            // An attribute's code is Luau, and JavaScript is not given Luau.
            if (weft::js::IsRunning())
            {
                Rml::Log::Message(Rml::Log::LT_WARNING, "an on* attribute that JavaScript writes is not run: use addEventListener");
                return nullptr;
            }
            auto listener = std::make_unique<Listener>();
            listener->token = g_nextToken++;
            listener->capture = false;
            listener->element = element->GetObserverPtr();
            listener->pendingCode = value;
            listener->pendingWriter = weft::CurrentWriter();
            listener->pending = true;
            Listener* raw = listener.get();
            g_listeners[raw->token] = std::move(listener);
            return raw;
        }
    };

    ArEventListenerInstancer g_listenerInstancer;

    // ---- Data models -----------------------------------------------------------------------------------------------------------------

    // The host holds the values; RmlUi's variables are refs the host gave out, and one definition per kind turns RmlUi's questions into host calls.
    void ToVariant(const ArVariant& from, Rml::Variant& to)
    {
        switch (from.type)
        {
        case AR_VARIANT_BOOL: to = from.integer != 0; break;
        case AR_VARIANT_INT: to = (int64_t)from.integer; break;
        case AR_VARIANT_DOUBLE: to = from.number; break;
        case AR_VARIANT_STRING: to = Rml::String(from.text != nullptr ? from.text : ""); break;
        default: to = Rml::String(); break;
        }
    }

    void FromVariant(const Rml::Variant& from, ArVariant& to, Rml::String& text)
    {
        to = {};
        switch (from.GetType())
        {
        case Rml::Variant::NONE: break;
        case Rml::Variant::BOOL: to.type = AR_VARIANT_BOOL; to.integer = from.Get<bool>() ? 1 : 0; break;
        case Rml::Variant::BYTE:
        case Rml::Variant::CHAR:
        case Rml::Variant::INT:
        case Rml::Variant::INT64:
        case Rml::Variant::UINT:
        case Rml::Variant::UINT64:
        {
            int64_t value = 0;
            from.GetInto(value);
            to.type = AR_VARIANT_INT;
            to.integer = value;
            break;
        }
        case Rml::Variant::FLOAT:
        case Rml::Variant::DOUBLE:
        {
            double value = 0;
            from.GetInto(value);
            to.type = AR_VARIANT_DOUBLE;
            to.number = value;
            break;
        }
        default:
            text = from.Get<Rml::String>();
            to.type = AR_VARIANT_STRING;
            to.text = text.c_str();
            break;
        }
    }

    class ArVariableDefinition final : public Rml::VariableDefinition
    {
    public:
        explicit ArVariableDefinition(Rml::DataVariableType type) : Rml::VariableDefinition(type) {}

        bool Get(void* ptr, Rml::Variant& variant) override
        {
            if (g_host.data_get == nullptr)
                return false;
            ArVariant value = {};
            if (g_host.data_get(g_host.user, (uint64_t)(uintptr_t)ptr, &value) == 0)
                return false;
            ToVariant(value, variant);
            return true;
        }

        bool Set(void* ptr, const Rml::Variant& variant) override
        {
            if (g_host.data_set == nullptr)
                return false;
            ArVariant value;
            Rml::String text;
            FromVariant(variant, value, text);
            return g_host.data_set(g_host.user, (uint64_t)(uintptr_t)ptr, &value) != 0;
        }

        int Size(void* ptr) override { return g_host.data_size != nullptr ? g_host.data_size(g_host.user, (uint64_t)(uintptr_t)ptr) : 0; }

        Rml::DataVariable Child(void* ptr, const Rml::DataAddressEntry& address) override;
    };

    ArVariableDefinition g_scalarDefinition(Rml::DataVariableType::Scalar);
    ArVariableDefinition g_arrayDefinition(Rml::DataVariableType::Array);
    ArVariableDefinition g_structDefinition(Rml::DataVariableType::Struct);

    Rml::DataVariable MakeVariable(uint64_t ref, int32_t kind)
    {
        switch (kind)
        {
        case AR_DATA_SCALAR: return Rml::DataVariable(&g_scalarDefinition, (void*)(uintptr_t)ref);
        case AR_DATA_ARRAY: return Rml::DataVariable(&g_arrayDefinition, (void*)(uintptr_t)ref);
        case AR_DATA_STRUCT: return Rml::DataVariable(&g_structDefinition, (void*)(uintptr_t)ref);
        default: return Rml::DataVariable();
        }
    }

    Rml::DataVariable ArVariableDefinition::Child(void* ptr, const Rml::DataAddressEntry& address)
    {
        if (g_host.data_child == nullptr)
            return Rml::DataVariable();
        int32_t kind = AR_DATA_MISSING;
        uint64_t child = g_host.data_child(g_host.user, (uint64_t)(uintptr_t)ptr, address.index < 0 ? address.name.c_str() : nullptr, address.index, &kind);
        return child != 0 ? MakeVariable(child, kind) : Rml::DataVariable();
    }
}


// ---- Exports ---------------------------------------------------------------------------------------------------------------------------

namespace weft::rmlui_detail
{
    Rml::Context* ContextOf(ArContext* context) { return reinterpret_cast<Rml::Context*>(context); }

    struct ScopedLoadingDocument
    {
        bool previous;
        ScopedLoadingDocument() : previous(g_loadingDocument) { g_loadingDocument = true; }
        ~ScopedLoadingDocument() { g_loadingDocument = previous; }
    };

    // Loads a document that gets the host's base stylesheet (also when its body is empty, which never asks for it).
    template <typename Load>
    Rml::ElementDocument* LoadWithBase(Load load)
    {
        ScopedLoadingDocument loadingGuard;
        Rml::ElementDocument* document = load();
        if (document != nullptr)
            if (auto* mine = dynamic_cast<ArDocument*>(document))
                mine->ApplyBase();
        return document;
    }

    // The child is its handle's to give, and is not the parent or an element the parent is in: that would close the tree into a ring, and RmlUi walks up it to the end.
    bool CanAdopt(Rml::Element* parent, const Slot& child) { return child.owned && child.observer.get() != nullptr && !child.owned->Contains(parent) && CanChangeChildren(parent); }

    Rml::ElementDocument* DocumentOf(ArElement handle)
    {
        Rml::Element* element = Get(handle);
        return element != nullptr ? rmlui_dynamic_cast<Rml::ElementDocument*>(element) : nullptr;
    }

    // The modal document on top (the last one drawn), or null.
    Rml::ElementDocument* ModalOf(ArContext* context)
    {
        Rml::Context* c = ContextOf(context);
        for (int i = c->GetNumDocuments() - 1; i >= 0; i--)
        {
            Rml::ElementDocument* document = c->GetDocument(i);
            if (document->IsModal() && document->IsVisible())
                return document;
        }
        return nullptr;
    }
}

namespace weft
{
    void SetScripts(Rml::ElementDocument& document, size_t early, std::vector<bool> javascript)
    {
        if (auto* mine = dynamic_cast<weft::rmlui_detail::ArDocument*>(&document))
        {
            mine->early = early;
            mine->javascript = std::move(javascript);
        }
    }
}

template <class T, class Fn>
static T Guard(T fallback, Fn&& fn) noexcept
{
    try
    {
        return fn();
    }
    catch (...)
    {
        return fallback;
    }
}

template <class Fn>
static void GuardVoid(Fn&& fn) noexcept
{
    try
    {
        fn();
    }
    catch (...)
    {
    }
}

static std::chrono::steady_clock::time_point g_lastFontRelease;

using namespace weft::rmlui_detail;

extern "C"
{
    WEFT_RMLUI_API void ar_sink_write(void* sink, const void* data, size_t size)
    {
        GuardVoid([&]() {
            constexpr size_t kMaxSinkBytes = 16u * 1024u * 1024u;
            if (sink == nullptr || data == nullptr || size == 0)
                return;
            std::vector<uint8_t>* bytes = static_cast<Sink*>(sink)->bytes;
            if (size > kMaxSinkBytes || bytes->size() > kMaxSinkBytes - size)
                return;
            const uint8_t* source = static_cast<const uint8_t*>(data);
            bytes->insert(bytes->end(), source, source + size);
        });
    }

    WEFT_RMLUI_API bool ar_initialize(const ArHost* host)
    {
        if (g_initialized)
            return false;
        g_host = {};
        if (host != nullptr)
            std::memcpy(&g_host, host, std::min<size_t>(host->size, sizeof(ArHost)));
        Rml::SetSystemInterface(GetSystemInterface());
        Rml::SetRenderInterface(GetRenderInterface());
        Rml::SetFileInterface(GetFileInterface());
        g_initialized = Rml::Initialise();
        if (g_initialized)
            Rml::RegisterPlugin(&g_htmlPlugin);
        if (g_initialized)
        {
            // Documents and on* attributes reach the host's scripts.
            Rml::Factory::RegisterElementInstancer("body", &g_documentInstancer);
            Rml::Factory::RegisterEventListenerInstancer(&g_listenerInstancer);
            weft::js::Initialise();
        }
        return g_initialized;
    }

    WEFT_RMLUI_API void ar_shutdown(void)
    {
        if (!g_initialized)
            return;
        // Listeners die with their elements (OnDetach); the slots hold no element alive that a context still owns.
        while (Rml::GetNumContexts() > 0)
            Rml::RemoveContext(Rml::GetContext(0)->GetName());
        FreeAllSlots();
        g_lastSiblingParent.reset();
        g_lastSiblingIndex = -1;
        RunAfterScripts();
        g_baseSheet = nullptr;
        g_lastFontRelease = {};
        Rml::Shutdown();
        g_listeners.clear();
        g_fonts.clear();
        g_initialized = false;
        g_host = {};
    }

    WEFT_RMLUI_API bool ar_set_base_style(const char* css)
    {
        if (!g_initialized)
            return false;
        g_baseSheet = css != nullptr && css[0] != 0 ? Rml::Factory::InstanceStyleSheetString(css) : nullptr;
        return css == nullptr || css[0] == 0 || (bool)g_baseSheet;
    }

    WEFT_RMLUI_API const char* ar_version(void)
    {
        static Rml::String version;
        version = Rml::GetVersion();
        return version.c_str();
    }

    WEFT_RMLUI_API bool ar_load_font(const uint8_t* data, size_t size, const char* family, bool italic, bool bold, bool fallback)
    {
        if (!g_initialized || data == nullptr || size == 0)
            return false;
        g_fonts.push_back(std::make_unique<std::vector<uint8_t>>(data, data + size));
        const std::vector<uint8_t>& copy = *g_fonts.back();
        bool loaded = Rml::LoadFontFace(Rml::Span<const Rml::byte>(copy.data(), copy.size()), family != nullptr ? family : "",
            italic ? Rml::Style::FontStyle::Italic : Rml::Style::FontStyle::Normal, bold ? Rml::Style::FontWeight::Bold : Rml::Style::FontWeight::Auto, fallback);
        if (!loaded)
            g_fonts.pop_back();
        return loaded;
    }

    // ---- Contexts ----

    WEFT_RMLUI_API ArContext* ar_context_create(const char* name, int32_t width, int32_t height)
    {
        if (!g_initialized || name == nullptr)
            return nullptr;
        return reinterpret_cast<ArContext*>(Rml::CreateContext(name, Rml::Vector2i(width, height)));
    }

    WEFT_RMLUI_API void ar_context_destroy(ArContext* context)
    {
        if (context != nullptr)
            Rml::RemoveContext(ContextOf(context)->GetName());
        if (g_scriptsOnStack == 0)
            RunAfterScripts();
    }

    WEFT_RMLUI_API void ar_context_set_size(ArContext* context, int32_t width, int32_t height)
    {
        if (context != nullptr)
            ContextOf(context)->SetDimensions(Rml::Vector2i(width, height));
    }

    WEFT_RMLUI_API void ar_context_set_density(ArContext* context, float pixelsPerDp)
    {
        if (context != nullptr)
            ContextOf(context)->SetDensityIndependentPixelRatio(pixelsPerDp);
    }

    // Text sizes that were drawn once (a title that grows, a window that is resized) are kept, up to a limit (patches/0011): past it they are released, and what is on screen is drawn again.
    // Not more often than every few seconds: a page that shows more than the limit all the time lacks some letters instead of being drawn again every frame.
    static void ReleaseFontsWhenFull()
    {
        const auto now = std::chrono::steady_clock::now();
        if (!Rml::FontProvider::IsFull() || now - g_lastFontRelease < std::chrono::seconds(5))
            return;
        g_lastFontRelease = now;
        Rml::ReleaseFontResources();
    }

    WEFT_RMLUI_API bool ar_context_update(ArContext* context)
    {
        if (g_scriptsOnStack > 0)
            return false;
        ReleaseFontsWhenFull();
        UpdatePages(ContextOf(context));
        bool changed = ContextOf(context)->Update();
        RunAfterScripts();
        return changed;
    }

    WEFT_RMLUI_API bool ar_is_script_running(void) { return g_scriptsOnStack > 0; }

    WEFT_RMLUI_API bool ar_context_render(ArContext* context) { return ContextOf(context)->Render(); }

    WEFT_RMLUI_API void ar_release_drawn(void)
    {
        if (!g_initialized)
            return;
        Rml::ReleaseCompiledGeometry();
        Rml::ReleaseTextures();
    }

    WEFT_RMLUI_API ArElement ar_context_load_document_text(ArContext* context, const char* html, const char* sourceUrl)
    {
        if (context == nullptr || html == nullptr)
            return 0;
        return Allocate(LoadWithBase([&] { return ContextOf(context)->LoadDocumentFromMemory(html, sourceUrl != nullptr ? sourceUrl : "[document from memory]"); }));
    }

    WEFT_RMLUI_API ArElement ar_context_load_document(ArContext* context, const char* path)
    {
        if (context == nullptr || path == nullptr)
            return 0;
        return Allocate(LoadWithBase([&] { return ContextOf(context)->LoadDocument(path); }));
    }

    WEFT_RMLUI_API void ar_context_unload_document(ArContext* context, ArElement document)
    {
        // The document's own context: a handle does not say which of the host's contexts it is in.
        if (Rml::ElementDocument* doc = DocumentOf(document); doc != nullptr && context != nullptr && doc->GetContext() != nullptr)
            doc->GetContext()->UnloadDocument(doc);
    }

    WEFT_RMLUI_API void ar_document_show(ArElement document)
    {
        if (Rml::ElementDocument* doc = DocumentOf(document))
        {
            doc->SetPseudoClass("modal", false);
            doc->Show();
        }
    }

    WEFT_RMLUI_API void ar_document_hide(ArElement document)
    {
        if (Rml::ElementDocument* doc = DocumentOf(document))
        {
            doc->Hide();
            doc->SetPseudoClass("modal", false);
        }
    }

    WEFT_RMLUI_API void ar_document_show_modal(ArElement document, bool focus_visible)
    {
        Rml::ElementDocument* doc = DocumentOf(document);
        if (doc == nullptr)
            return;

        // The pseudo-class first: what can have the focus depends on the style it brings.
        doc->SetPseudoClass("modal", true);
        doc->Show(Rml::ModalFlag::Modal, Rml::FocusFlag::Auto);

        // Without an autofocus element the focus is on the document: go on to its first control. A handler of the focus may have hidden the document by now.
        Rml::Element* leaf = doc->GetFocusLeafNode();
        if (leaf == doc)
            leaf = doc->FindNextTabElement(doc, true);
        if (leaf != nullptr && doc->IsVisible())
            leaf->Focus(focus_visible);
    }

    WEFT_RMLUI_API ArElement ar_element_document(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? Allocate(e->GetOwnerDocument()) : 0;
    }

    WEFT_RMLUI_API bool ar_document_add_style(ArElement document, const char* css, bool underneath)
    {
        Rml::ElementDocument* doc = DocumentOf(document);
        if (doc == nullptr || css == nullptr)
            return false;
        doc->writers.TouchFiles();
        Rml::SharedPtr<Rml::StyleSheetContainer> sheet = Rml::Factory::InstanceStyleSheetString(css);
        if (!sheet)
            return false;
        const Rml::StyleSheetContainer* current = doc->GetStyleSheetContainer();
        if (current == nullptr)
            doc->SetStyleSheetContainer(sheet);
        else
            doc->SetStyleSheetContainer(underneath ? sheet->CombineStyleSheetContainer(*current) : current->CombineStyleSheetContainer(*sheet));
        return true;
    }

    WEFT_RMLUI_API ArElement ar_document_create_element(ArElement document, const char* tag)
    {
        Rml::ElementDocument* doc = DocumentOf(document);
        if (doc == nullptr || tag == nullptr)
            return 0;
        Rml::ElementPtr element = doc->CreateElement(tag);
        Rml::Element* raw = element.get();
        // A document (a "body") is a child of its context and of nothing else.
        if (raw == nullptr || rmlui_dynamic_cast<Rml::ElementDocument*>(raw) != nullptr)
            return 0;
        return Allocate(raw, std::move(element));
    }

    WEFT_RMLUI_API ArElement ar_document_create_text(ArElement document, const char* text)
    {
        Rml::ElementDocument* doc = DocumentOf(document);
        if (doc == nullptr || text == nullptr)
            return 0;
        Rml::ElementPtr element = doc->CreateTextNode(text);
        Rml::Element* raw = element.get();
        return Allocate(raw, std::move(element));
    }

    WEFT_RMLUI_API ArElement ar_context_element_at(ArContext* context, float x, float y)
    {
        return context != nullptr ? Allocate(ContextOf(context)->GetElementAtPoint(Rml::Vector2f(x, y))) : 0;
    }

    WEFT_RMLUI_API bool ar_context_is_mouse_over_ui(ArContext* context) { return context != nullptr && ContextOf(context)->IsMouseInteracting(); }

    WEFT_RMLUI_API ArElement ar_context_focused_element(ArContext* context) { return context != nullptr ? Allocate(ContextOf(context)->GetFocusElement()) : 0; }

    WEFT_RMLUI_API ArElement ar_context_modal_document(ArContext* context) { return context != nullptr ? Allocate(ModalOf(context)) : 0; }

    WEFT_RMLUI_API bool ar_context_cancel(ArContext* context)
    {
        Rml::ElementDocument* modal = context != nullptr ? ModalOf(context) : nullptr;
        if (modal == nullptr)
            return false;

        if (auto* select = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(modal->GetFocusLeafNode()); select != nullptr && select->IsSelectBoxVisible())
            select->HideSelectBox();
        else
            modal->DispatchEvent("cancel", Rml::Dictionary());
        return true;
    }

    WEFT_RMLUI_API bool ar_context_page(ArContext* context, int32_t direction)
    {
        Rml::ElementDocument* modal = context != nullptr ? ModalOf(context) : nullptr;
        if (modal == nullptr)
            return false;

        Rml::Dictionary parameters;
        parameters["direction"] = direction < 0 ? -1 : 1;
        modal->DispatchEvent("page", parameters);
        return true;
    }

    WEFT_RMLUI_API bool ar_context_scroll_focused(ArContext* context, float x, float y)
    {
        Rml::ElementDocument* modal = context != nullptr ? ModalOf(context) : nullptr;
        if (modal == nullptr)
            return false;

        for (Rml::Element* e = modal->GetFocusLeafNode(); e != nullptr; e = e->GetParentNode())
        {
            const float left = e->GetScrollLeft(), top = e->GetScrollTop();
            const bool across = x != 0 && e->GetComputedValues().overflow_x() >= Rml::Style::Overflow::Auto && e->GetScrollWidth() > e->GetClientWidth();
            const bool down = y != 0 && e->GetComputedValues().overflow_y() >= Rml::Style::Overflow::Auto && e->GetScrollHeight() > e->GetClientHeight();
            if (across)
                e->SetScrollLeft(left + x);
            if (down)
                e->SetScrollTop(top + y);
            if (across || down)
                return e->GetScrollLeft() != left || e->GetScrollTop() != top;
        }
        return false;
    }

    // ---- Input ----

    WEFT_RMLUI_API bool ar_context_mouse_move(ArContext* context, int32_t x, int32_t y, int32_t modifiers) { return ContextOf(context)->ProcessMouseMove(x, y, modifiers); }

    WEFT_RMLUI_API bool ar_context_mouse_button(ArContext* context, int32_t button, bool down, int32_t modifiers)
    {
        return down ? ContextOf(context)->ProcessMouseButtonDown(button, modifiers) : ContextOf(context)->ProcessMouseButtonUp(button, modifiers);
    }

    WEFT_RMLUI_API bool ar_context_mouse_wheel(ArContext* context, float x, float y, int32_t modifiers) { return ContextOf(context)->ProcessMouseWheel(Rml::Vector2f(x, y), modifiers); }

    WEFT_RMLUI_API bool ar_context_mouse_leave(ArContext* context) { return ContextOf(context)->ProcessMouseLeave(); }

    WEFT_RMLUI_API bool ar_context_key(ArContext* context, int32_t key, bool down, int32_t modifiers)
    {
        auto identifier = (Rml::Input::KeyIdentifier)key;
        return down ? ContextOf(context)->ProcessKeyDown(identifier, modifiers) : ContextOf(context)->ProcessKeyUp(identifier, modifiers);
    }

    WEFT_RMLUI_API bool ar_context_text(ArContext* context, const char* text) { return text != nullptr && ContextOf(context)->ProcessTextInput(Rml::String(text)); }


    // ---- Events ----

    WEFT_RMLUI_API uint64_t ar_element_add_listener(ArElement element, const char* type, bool capture)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || type == nullptr)
            return 0;
        auto listener = std::make_unique<Listener>();
        listener->token = g_nextToken++;
        listener->type = type;
        listener->capture = capture;
        listener->element = e->GetObserverPtr();
        Listener* raw = listener.get();
        g_listeners[raw->token] = std::move(listener);
        e->AddEventListener(raw->type, raw, capture);
        return raw->token;
    }

    WEFT_RMLUI_API bool ar_element_remove_listener(uint64_t token)
    {
        auto found = g_listeners.find(token);
        if (found == g_listeners.end())
            return false;
        Listener* listener = found->second.get();
        if (Rml::Element* e = listener->element.get())
            e->RemoveEventListener(listener->type, listener, listener->capture); // calls OnDetach, which erases (and so deletes) it
        else
            g_listeners.erase(found);
        return true;
    }

    WEFT_RMLUI_API bool ar_listener_exists(uint64_t token) { return g_listeners.find(token) != g_listeners.end(); }

    WEFT_RMLUI_API int32_t ar_event_type(const ArEvent* event, char* buffer, int32_t capacity) { return CopyOut(event->event->GetType(), buffer, capacity); }

    WEFT_RMLUI_API ArElement ar_event_target(ArEvent* event) { return Allocate(event->event->GetTargetElement()); }

    WEFT_RMLUI_API ArElement ar_event_current(ArEvent* event) { return Allocate(event->event->GetCurrentElement()); }

    WEFT_RMLUI_API int32_t ar_event_phase(const ArEvent* event) { return (int32_t)event->event->GetPhase(); }

    WEFT_RMLUI_API void ar_event_stop_propagation(ArEvent* event) { event->event->StopPropagation(); }

    WEFT_RMLUI_API bool ar_event_has_parameter(const ArEvent* event, const char* key)
    {
        return key != nullptr && event->event->GetParameters().find(key) != event->event->GetParameters().end();
    }

    WEFT_RMLUI_API int32_t ar_event_get_string(const ArEvent* event, const char* key, char* buffer, int32_t capacity)
    {
        if (key == nullptr)
            return -1;
        auto found = event->event->GetParameters().find(key);
        if (found == event->event->GetParameters().end())
            return -1;
        return CopyOut(found->second.Get<Rml::String>(), buffer, capacity);
    }

    WEFT_RMLUI_API double ar_event_get_number(const ArEvent* event, const char* key, double fallback)
    {
        if (key == nullptr)
            return fallback;
        auto found = event->event->GetParameters().find(key);
        return found != event->event->GetParameters().end() ? found->second.Get<double>(fallback) : fallback;
    }

    // ---- Data models ----

    WEFT_RMLUI_API bool ar_data_model_create(ArContext* context, const char* model)
    {
        if (context == nullptr || model == nullptr || ContextOf(context)->GetDataModels().count(model) != 0)
            return false;
        Rml::DataModelConstructor constructor = ContextOf(context)->CreateDataModel(model);
        return (bool)constructor;
    }

    WEFT_RMLUI_API bool ar_data_model_bind(ArContext* context, const char* model, const char* name, uint64_t ref, int32_t kind)
    {
        if (context == nullptr || model == nullptr || name == nullptr || ref == 0)
            return false;
        Rml::DataModelConstructor constructor = ContextOf(context)->GetDataModel(model);
        Rml::DataVariable variable = MakeVariable(ref, kind);
        return constructor && variable && constructor.BindCustomDataVariable(name, variable);
    }

    WEFT_RMLUI_API bool ar_data_model_bind_event(ArContext* context, const char* model, const char* name, uint64_t token)
    {
        if (context == nullptr || model == nullptr || name == nullptr)
            return false;
        Rml::DataModelConstructor constructor = ContextOf(context)->GetDataModel(model);
        if (!constructor)
            return false;
        return constructor.BindEventCallback(name, [token](Rml::DataModelHandle, Rml::Event& event, const Rml::VariantList& arguments) {
            if (g_host.data_event == nullptr)
                return;
            std::vector<ArVariant> values(arguments.size());
            std::vector<Rml::String> texts(arguments.size());
            for (size_t i = 0; i < arguments.size(); i++)
                FromVariant(arguments[i], values[i], texts[i]);
            ArEvent wrapper{ &event };
            ScriptCall call;
            g_host.data_event(g_host.user, token, &wrapper, values.data(), (int32_t)values.size());
        });
    }

    WEFT_RMLUI_API bool ar_data_model_dirty(ArContext* context, const char* model, const char* name)
    {
        if (context == nullptr || model == nullptr)
            return false;
        Rml::DataModelConstructor constructor = ContextOf(context)->GetDataModel(model);
        if (!constructor)
            return false;
        Rml::DataModelHandle handle = constructor.GetModelHandle();
        if (name != nullptr)
            handle.DirtyVariable(name);
        else
            handle.DirtyAllVariables();
        return true;
    }

    WEFT_RMLUI_API bool ar_data_model_is_dirty(ArContext* context, const char* model, const char* name)
    {
        if (context == nullptr || model == nullptr || name == nullptr)
            return false;
        Rml::DataModelConstructor constructor = ContextOf(context)->GetDataModel(model);
        if (!constructor)
            return false;
        Rml::DataModelHandle handle = constructor.GetModelHandle();
        return handle.IsVariableDirty(name);
    }

    WEFT_RMLUI_API bool ar_data_model_remove(ArContext* context, const char* model)
    {
        return context != nullptr && model != nullptr && ContextOf(context)->RemoveDataModel(model);
    }

    // ---- JavaScript ----

    WEFT_RMLUI_API void ar_set_javascript_limits(uint64_t memoryBytes, uint32_t stackBytes, double milliseconds, double frameMilliseconds)
    {
        weft::js::SetLimits(memoryBytes, stackBytes, milliseconds, frameMilliseconds);
    }

    WEFT_RMLUI_API bool ar_document_post(ArElement document, const char* name, const char* json)
    {
        auto* mine = dynamic_cast<ArDocument*>(DocumentOf(document));
        return mine != nullptr && mine->page != nullptr && name != nullptr && json != nullptr && weft::js::Post(mine->page, name, json);
    }

    WEFT_RMLUI_API int64_t ar_document_javascript_memory(ArElement document)
    {
        auto* mine = dynamic_cast<ArDocument*>(DocumentOf(document));
        return mine != nullptr && mine->page != nullptr ? (int64_t)weft::js::MemoryUsed(mine->page) : -1;
    }

    // ---- The debugger ----

    WEFT_RMLUI_API bool ar_debugger_initialize(ArContext* context) { return context != nullptr && Rml::Debugger::Initialise(ContextOf(context)); }

    WEFT_RMLUI_API void ar_debugger_set_visible(bool visible) { Rml::Debugger::SetVisible(visible); }

    WEFT_RMLUI_API bool ar_debugger_is_visible(void) { return Rml::Debugger::IsVisible(); }
}
