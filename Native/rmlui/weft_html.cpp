#include "weft_html.h"

#include <algorithm>
#include <cstddef>
#include <string_view>
#include <unordered_map>
#include <vector>

#include <RmlUi/Core.h>
#include <RmlUi/Core/Elements/ElementFormControlSelect.h>
#include <RmlUi/Core/Elements/ElementFormControlTextArea.h>
#include <RmlUi/Core/Elements/ElementTabSet.h>
#include <RmlUi/Core/Stream.h>
#include <lexbor/dom/interfaces/text.h>
#include <lexbor/html/html.h>

// Of RmlUi's sources: a document's header is filled, and data brackets are read, as RmlUi does it.
#include "Core/DocumentHeader.h"
#include "Core/XMLParseTools.h"

namespace
{
    // Each of these stops a page that would otherwise take gigabytes or minutes: pages come from mods. No page a person or a tool writes comes near them.
    constexpr size_t kMaxBytes = 1024 * 1024;
    constexpr size_t kMaxOpenElements = 256;   // how deep elements nest
    constexpr size_t kMaxOpenFormatting = 128; // <b>, <a>...: those left open are made again inside every block that follows
    constexpr size_t kMaxAttributes = 512;     // of one element: each is compared with all the others
    constexpr size_t kMaxTreeBytes = 64 * 1024 * 1024;
    constexpr int kMaxDepth = 512;
    constexpr int kMaxWarnings = 16;

    char Lower(char c) { return c >= 'A' && c <= 'Z' ? (char)(c - 'A' + 'a') : c; }

    bool StartsWithNoCase(std::string_view text, std::string_view start)
    {
        return text.size() >= start.size() && std::equal(start.begin(), start.end(), text.begin(), [](char a, char b) { return Lower(a) == Lower(b); });
    }

    bool EqualsNoCase(std::string_view a, std::string_view b) { return a.size() == b.size() && StartsWithNoCase(a, b); }

    bool IsSpace(char c) { return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\f'; }

    bool IsBlank(std::string_view text) { return std::all_of(text.begin(), text.end(), IsSpace); }

    // ---- lexbor ----

    std::string_view View(const lxb_char_t* text, size_t length)
    {
        return text == nullptr ? std::string_view() : std::string_view(reinterpret_cast<const char*>(text), length);
    }

    const lxb_char_t* Bytes(std::string_view text) { return reinterpret_cast<const lxb_char_t*>(text.data()); }

    std::string_view NameOf(lxb_dom_element_t* element)
    {
        size_t length = 0;
        const lxb_char_t* name = lxb_dom_element_qualified_name(element, &length);
        return View(name, length);
    }

    std::string_view AttributeOf(lxb_dom_element_t* element, std::string_view name)
    {
        size_t length = 0;
        const lxb_char_t* value = lxb_dom_element_get_attribute(element, Bytes(name), name.size(), &length);
        return View(value, length);
    }

    std::string_view DataOf(lxb_dom_node_t* text)
    {
        const lexbor_str_t& data = lxb_dom_interface_text(text)->char_data.data;
        return View(data.data, data.length);
    }

    std::string TextOf(lxb_dom_node_t* node)
    {
        std::string text;
        for (lxb_dom_node_t* child = node->first_child; child != nullptr; child = child->next)
            if (child->type == LXB_DOM_NODE_TYPE_TEXT)
                text += DataOf(child);
        return text;
    }

    // ---- Parsing, watched ----

    // How much an arena has taken. Its chunks are of any size (a long text has one of its own), are only ever added, and only the last one can still grow.
    class Arena
    {
    public:
        size_t Bytes(const lexbor_mraw_t* memory)
        {
            if (memory == nullptr || memory->mem == nullptr)
                return 0;
            if (last == nullptr)
                last = memory->mem->chunk_first;
            if (last == nullptr)
                return before;
            for (; last->next != nullptr; last = last->next)
                before += last->size;
            return before + last->size;
        }

    private:
        const lexbor_mem_chunk_t* last = nullptr;
        size_t before = 0; // of the chunks before `last`
    };

    struct Watch
    {
        lxb_html_tokenizer_token_f next = nullptr;
        void* nextContext = nullptr;
        lxb_html_tree_t* tree = nullptr;
        const char* why = nullptr;
        Arena nodes, text;
        size_t pageAttributes = 0; // of all <html> and <body> tags: each adds its own to the one element there is
        const lxb_char_t* counted = nullptr; // the page is read up to here, which is on `line`
        const lxb_char_t* inputEnd = nullptr;
        int line = 1;
        std::unordered_map<const lxb_dom_node_t*, int> lines; // where the content of each <style> and <script> begins
    };

    void RememberLine(Watch& watch, const lxb_html_token_t& token)
    {
        if ((token.type & LXB_HTML_TOKEN_TYPE_CLOSE) != 0 || (token.tag_id != LXB_TAG_STYLE && token.tag_id != LXB_TAG_SCRIPT))
            return;
        const lexbor_array_t* open = watch.tree->open_elements;
        auto* node = open->length > 0 ? static_cast<const lxb_dom_node_t*>(open->list[open->length - 1]) : nullptr;
        if (node == nullptr || node->local_name != token.tag_id || token.end < watch.counted || (watch.inputEnd != nullptr && token.end > watch.inputEnd))
            return;
        watch.line += (int)std::count(watch.counted, token.end, (lxb_char_t)'\n');
        watch.counted = token.end;
        watch.lines[node] = watch.line;
    }

    // Between the tokenizer and the tree: what a token may cost is bounded before it is paid, what it has left behind after.
    lxb_html_token_t* Watched(lxb_html_tokenizer_t* tokenizer, lxb_html_token_t* token, void* context)
    {
        auto* watch = static_cast<Watch*>(context);
        try
        {
            size_t own = 0;
            size_t& attributes = token->tag_id == LXB_TAG_HTML || token->tag_id == LXB_TAG_BODY ? watch->pageAttributes : own;
            for (lxb_html_token_attr_t* attribute = token->attr_first; attribute != nullptr && watch->why == nullptr; attribute = attribute->next)
                if (++attributes > kMaxAttributes)
                    watch->why = "a tag has too many attributes";

            lxb_html_token_t* result = nullptr;
            if (watch->why == nullptr)
            {
                // The tree changes the token.
                const lxb_html_token_t read = *token;
                result = watch->next(tokenizer, token, watch->nextContext);
                lxb_dom_document_t* document = &watch->tree->document->dom_document;
                if (watch->tree->open_elements->length > kMaxOpenElements)
                    watch->why = "its elements nest too deep";
                else if (watch->tree->active_formatting->length > kMaxOpenFormatting)
                    watch->why = "it leaves too many formatting tags open";
                else if (watch->nodes.Bytes(document->mraw) + watch->text.Bytes(document->text) > kMaxTreeBytes)
                    watch->why = "its tags make far more elements than it has";
                else
                    RememberLine(*watch, read);
            }

            if (watch->why != nullptr)
            {
                tokenizer->status = LXB_STATUS_ERROR;
                return nullptr;
            }

            return result;
        }
        catch (...)
        {
            watch->why = "out of memory";
            tokenizer->status = LXB_STATUS_ERROR_MEMORY_ALLOCATION;
            return nullptr;
        }
    }

    // A parser used once, and the tree it made: of a page, or of what goes inside an element.
    class Parsed
    {
    public:
        lxb_dom_node_t* root = nullptr; // the document, or the element that holds a fragment's nodes
        lxb_html_document_t* document = nullptr;
        const char* error = nullptr;

        Parsed(std::string_view html, const std::string* inside)
        {
            if (html.size() > kMaxBytes)
            {
                error = "it is larger than 1 MiB";
                return;
            }

            parser = lxb_html_parser_create();
            if (parser == nullptr || lxb_html_parser_init(parser) != LXB_STATUS_OK)
            {
                error = "out of memory";
                return;
            }

            watch.next = parser->tkz->callback_token_done;
            watch.nextContext = parser->tkz->callback_token_ctx;
            watch.tree = parser->tree;
            watch.counted = Bytes(html);
            watch.inputEnd = watch.counted + html.size();
            lxb_html_tokenizer_callback_token_done_set(parser->tkz, Watched, &watch);

            if (inside == nullptr)
                Document(html);
            else
                Fragment(html, *inside);
            if (watch.why != nullptr)
                error = watch.why;
            else if (error == nullptr && root == nullptr)
                error = "out of memory";
        }

        // The line of the page that the content of a style or a script begins on, so that an error in it says where it is.
        int LineOf(const lxb_dom_node_t* node) const
        {
            auto line = watch.lines.find(node);
            return line != watch.lines.end() ? line->second : 1;
        }

        ~Parsed()
        {
            if (document != nullptr)
                lxb_html_document_destroy(document);
            lxb_html_parser_destroy(parser);
        }

        Parsed(const Parsed&) = delete;
        Parsed& operator=(const Parsed&) = delete;

    private:
        lxb_html_parser_t* parser = nullptr;
        Watch watch;

        void Document(std::string_view html)
        {
            document = lxb_html_parse_chunk_begin(parser);
            if (document == nullptr)
                return;
            if (lxb_html_parse_chunk_process(parser, Bytes(html), html.size()) == LXB_STATUS_OK && lxb_html_parse_chunk_end(parser) == LXB_STATUS_OK)
                root = lxb_dom_interface_node(document);
        }

        // The rules for what may be in what (a <td> in a <tr>) need to know the element the nodes go into.
        void Fragment(std::string_view html, const std::string& inside)
        {
            static const std::unordered_map<std::string_view, lxb_tag_id_t> kTags = [] {
                std::unordered_map<std::string_view, lxb_tag_id_t> map;
                map.reserve(LXB_TAG__LAST_ENTRY);
                for (lxb_tag_id_t id = LXB_TAG__UNDEF + 1; id < LXB_TAG__LAST_ENTRY; id++)
                {
                    size_t length = 0;
                    const lxb_char_t* name = lxb_tag_name_by_id(id, &length);
                    if (name != nullptr && length > 0)
                        map.emplace(View(name, length), id);
                }
                return map;
            }();
            auto it = kTags.find(inside);
            lxb_tag_id_t tag = it != kTags.end() ? it->second : LXB_TAG_DIV;

            // The document that lexbor makes for the nodes is ours to destroy, however this ends.
            lxb_status_t status = lxb_html_parse_fragment_chunk_begin(parser, nullptr, tag, LXB_NS_HTML);
            document = parser->tree->document;
            if (status != LXB_STATUS_OK || lxb_html_parse_fragment_chunk_process(parser, Bytes(html), html.size()) != LXB_STATUS_OK)
                return;
            root = lxb_html_parse_fragment_chunk_end(parser);
        }
    };

    // ---- Elements ----

    thread_local int g_reading = 0;

    struct Reading
    {
        Reading() { g_reading++; }
        ~Reading() { g_reading--; }
        Reading(const Reading&) = delete;
        Reading& operator=(const Reading&) = delete;
    };

    class Builder
    {
    public:
        // `inside`: what is read goes into an element, not into a new document, so there is no header for its styles and scripts.
        explicit Builder(std::string source, bool inside = false) : url(std::move(source)), inside(inside) {}

        void Warn(const std::string& what)
        {
            if (warnings < kMaxWarnings && what != lastWarning)
            {
                warnings++;
                lastWarning = what;
                Rml::Log::Message(Rml::Log::LT_WARNING, "%s: %s", url.c_str(), what.c_str());
            }
        }

        static Rml::XMLAttributes AttributesOf(lxb_dom_element_t* element)
        {
            Rml::XMLAttributes attributes;
            for (lxb_dom_attr_t* attribute = lxb_dom_element_first_attribute(element); attribute != nullptr; attribute = lxb_dom_element_next_attribute(attribute))
            {
                size_t nameLength = 0, valueLength = 0;
                const lxb_char_t* name = lxb_dom_attr_qualified_name(attribute, &nameLength);
                const lxb_char_t* value = lxb_dom_attr_value(attribute, &valueLength);
                attributes[Rml::String(View(name, nameLength))] = Rml::Variant(Rml::String(View(value, valueLength)));
            }

            return attributes;
        }

        // What is in `node` goes into `parent`.
        void Fill(lxb_dom_node_t* node, Rml::Element& parent, int depth = 1)
        {
            Reading reading;
            if (auto* area = rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(&parent))
                area->SetValue(Translated(TextOf(node)));
            else
                Children(node, parent, depth);
        }

    private:
        std::string url;
        bool inside;
        std::string lastWarning;
        int warnings = 0;

        void Children(lxb_dom_node_t* node, Rml::Element& parent, int depth)
        {
            for (lxb_dom_node_t* child = node->first_child; child != nullptr; child = child->next)
                Node(child, parent, depth);
        }

        static std::string Translated(const std::string& text)
        {
            Rml::String translated;
            Rml::GetSystemInterface()->TranslateString(translated, text);
            return translated;
        }

        // A blank between two pieces of content is a space between words or boxes. One at the start or the end of its parent is left out,
        // as is one where it can mean nothing. Layout gives it no room between blocks, or in a flex or grid container.
        static bool Separates(lxb_dom_node_t* node, const Rml::Element& parent)
        {
            const Rml::String& tag = parent.GetTagName();
            for (const char* without : {"table", "thead", "tbody", "tfoot", "tr", "colgroup", "select", "optgroup", "tabset", "tabs", "head", "html"})
            {
                if (tag == without)
                    return false;
            }
            auto content = [node](bool forward) {
                lxb_dom_node_t* other = forward ? node->next : node->prev;
                // Not further than a few comments: a page of nothing but them would be searched once for each blank.
                for (int skipped = 0; other != nullptr && skipped < 16; other = forward ? other->next : other->prev, ++skipped)
                {
                    if (other->type == LXB_DOM_NODE_TYPE_ELEMENT || (other->type == LXB_DOM_NODE_TYPE_TEXT && !IsBlank(DataOf(other))))
                        return true;
                }
                return false;
            };
            return content(false) && content(true);
        }

        // Not Factory::InstanceElementText: what it is given is RML, and this is the text itself, a '<' in it included.
        void Text(std::string_view raw, Rml::Element& parent, bool separates)
        {
            if (IsBlank(raw) && !separates)
                return;
            std::string text = Translated(std::string(raw));

            bool expression = false, inBrackets = false, inString = false;
            char previous = 0;
            for (char c : text)
            {
                if (const char* why = Rml::XMLParseTools::ParseDataBrackets(inBrackets, inString, c, previous))
                {
                    Warn(why);
                    expression = false;
                    break;
                }

                expression = expression || inBrackets;
                previous = c;
            }

            Rml::XMLAttributes attributes;
            if (expression)
                attributes.emplace("data-text", Rml::Variant()); // makes the data view that writes the values in
            Rml::ElementPtr element = Rml::Factory::InstanceElement(&parent, "#text", "#text", attributes);
            if (auto* made = rmlui_dynamic_cast<Rml::ElementText*>(element.get()))
            {
                made->SetText(text);
                parent.AppendChild(std::move(element));
            }
        }

        // The content of an element that data makes copies of (data-for), written out as HTML for each copy to read.
        static std::string Inside(lxb_dom_node_t* node)
        {
            std::string html;
            lxb_html_serialize_deep_cb(
                node,
                [](const lxb_char_t* data, size_t length, void* into) -> lxb_status_t {
                    try
                    {
                        auto* out = static_cast<std::string*>(into);
                        if (out->size() + length > kMaxBytes)
                            return LXB_STATUS_STOP;
                        out->append(reinterpret_cast<const char*>(data), length);
                        return LXB_STATUS_OK;
                    }
                    catch (...)
                    {
                        return LXB_STATUS_ERROR_MEMORY_ALLOCATION;
                    }
                },
                &html);
            return html;
        }

        static std::string KeptContent(lxb_dom_node_t* node, const Rml::XMLAttributes& attributes, bool& keeps)
        {
            keeps = false;
            for (const Rml::String& name : Rml::Factory::GetStructuralDataViewAttributeNames())
                keeps = keeps || attributes.count(name) != 0;
            return keeps ? Inside(node) : std::string();
        }

        void Node(lxb_dom_node_t* node, Rml::Element& parent, int depth)
        {
            if (node->type == LXB_DOM_NODE_TYPE_TEXT)
            {
                Text(DataOf(node), parent, Separates(node, parent));
                return;
            }

            if (node->type != LXB_DOM_NODE_TYPE_ELEMENT)
                return;
            if (node->ns != LXB_NS_HTML)
            {
                Warn("<svg> and <math> are not read");
                return;
            }

            if (depth > kMaxDepth)
            {
                Warn("elements nested too deep are left out");
                return;
            }

            lxb_dom_element_t* source = lxb_dom_interface_element(node);
            Rml::String name(NameOf(source));
            // The document has these from its header, or has no use for them.
            if (name == "style" || name == "script" || name == "link" || name == "meta" || name == "title" || name == "base")
            {
                if (inside && (name == "style" || name == "script" || name == "link"))
                    Warn("a <" + std::string(name) + "> put into an element is left out: it belongs in the page");
                return;
            }
            if (name == "template")
            {
                Warn("a <template> is left out");
                return;
            }

            Rml::XMLAttributes attributes = AttributesOf(source);
            bool keeps = false;
            std::string content = KeptContent(node, attributes, keeps);

            if (auto* tabs = rmlui_dynamic_cast<Rml::ElementTabSet*>(&parent); tabs != nullptr && (name == "tab" || name == "panel"))
            {
                Rml::ElementPtr made = Rml::Factory::InstanceElement(&parent, "*", name, attributes);
                if (Rml::Element* element = made.get())
                {
                    if (name == "tab")
                        tabs->SetTab(-1, std::move(made));
                    else
                        tabs->SetPanel(-1, std::move(made));
                    if (keeps)
                        element->SetAttribute("rmlui-inner-rml", content);
                    else
                        Children(node, *element, depth + 1);
                }

                return;
            }

            auto* select = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(&parent);
            if (select != nullptr && name == "optgroup")
            {
                Children(node, parent, depth + 1);
                return;
            }

            if (select != nullptr && name != "option")
                return;

            Rml::ElementPtr made = Rml::Factory::InstanceElement(&parent, name, name, attributes);
            if (!made)
                return;
            Rml::Element* element = made.get();
            if (select != nullptr)
                select->Add(std::move(made));
            else
                parent.AppendChild(std::move(made));

            if (keeps)
                element->SetAttribute("rmlui-inner-rml", content);
            else if (auto* area = rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(element))
            {
                // Without a text the attribute `value` stays: the HTML of an element that is written out has it there.
                if (std::string text = TextOf(node); !text.empty())
                    area->SetValue(Translated(text));
            }
            else if (rmlui_dynamic_cast<Rml::ElementTabSet*>(element) != nullptr)
            {
                // <tabs> and <panels> are for style: what is in them belongs to the tab set.
                for (lxb_dom_node_t* child = node->first_child; child != nullptr; child = child->next)
                {
                    if (child->type == LXB_DOM_NODE_TYPE_TEXT && !IsBlank(DataOf(child)))
                        Warn("a text in a <tabset> that is in no <tab> or <panel> is left out");
                    if (child->type != LXB_DOM_NODE_TYPE_ELEMENT)
                        continue;
                    lxb_dom_element_t* group = lxb_dom_interface_element(child);
                    Rml::String tag(NameOf(group));
                    if (tag == "tabs" || tag == "panels")
                    {
                        if (Rml::ElementPtr holder = Rml::Factory::InstanceElement(element, tag, tag, AttributesOf(group)))
                            element->AppendChild(std::move(holder));
                        Children(child, *element, depth + 1);
                    }
                    else
                        Node(child, *element, depth + 1);
                }
            }
            else
                Children(node, *element, depth + 1);
        }
    };

    // ---- What goes in the document's header: styles, style sheets, scripts, the title ----

    class Header
    {
    public:
        Header(const Parsed& page, Rml::DocumentHeader& header, Builder& builder) : page(page), header(header), builder(builder) {}

        // The scripts that run before the body is built: those of the <head> without `defer`. The others are put after them, the deferred ones last. To be called once, after Read.
        size_t Finish()
        {
            size_t early = header.scripts.size() - late;
            header.scripts.insert(header.scripts.end(), deferred.begin(), deferred.end());
            javascript.insert(javascript.end(), deferredJavascript.begin(), deferredJavascript.end());
            return early;
        }

        // Which of the scripts are JavaScript, in the order of header.scripts.
        std::vector<bool> javascript;

        // Of the <head>, and what a browser takes from the body as well.
        void Read(lxb_dom_node_t* root, bool isHead)
        {
            for (lxb_dom_node_t* node = root->first_child; node != nullptr;)
            {
                bool into = node->type != LXB_DOM_NODE_TYPE_ELEMENT || node->ns == LXB_NS_HTML; // not into <svg> and <math>, which can hold HTML again
                if (into && node->type == LXB_DOM_NODE_TYPE_ELEMENT)
                {
                    lxb_dom_element_t* element = lxb_dom_interface_element(node);
                    std::string_view name = NameOf(element);
                    if (name == "style")
                        Style(node), into = false;
                    else if (name == "script")
                        Script(element, isHead), into = false;
                    else if (name == "link")
                        Link(element);
                    else if (name == "title" && isHead)
                    {
                        Rml::GetSystemInterface()->TranslateString(header.title, TextOf(node));
                        into = false;
                    }
                    else if (name == "template")
                        into = false;
                }

                // The next node in document order below `root`.
                if (into && node->first_child != nullptr)
                {
                    node = node->first_child;
                    continue;
                }

                while (node != root && node->next == nullptr)
                    node = node->parent;
                node = node == root ? nullptr : node->next;
            }
        }

    private:
        const Parsed& page;
        Rml::DocumentHeader& header;
        Builder& builder;
        Rml::DocumentHeader::ResourceList deferred; // <script defer src>
        std::vector<bool> deferredJavascript;
        size_t late = 0;                           // the scripts of the body

        void Inline(Rml::DocumentHeader::ResourceList& list, lxb_dom_node_t* node)
        {
            std::string content = TextOf(node);
            if (content.empty())
                return;
            Rml::DocumentHeader::Resource resource;
            resource.is_inline = true;
            resource.line = page.LineOf(node);
            resource.path = header.source;
            resource.content = std::move(content);
            list.push_back(std::move(resource));
        }

        void External(Rml::DocumentHeader::ResourceList& list, std::string_view path)
        {
            if (path.empty())
                return;
            Rml::String joined;
            Rml::GetSystemInterface()->JoinPath(joined, Rml::StringUtilities::Replace(header.source, '|', ':'), Rml::StringUtilities::Replace(Rml::String(path), '|', ':'));
            Rml::DocumentHeader::Resource resource;
            resource.is_inline = false;
            resource.path = Rml::StringUtilities::Replace(joined, ':', '|');
            list.push_back(std::move(resource));
        }

        void Style(lxb_dom_node_t* node) { Inline(header.rcss, node); }

        void Script(lxb_dom_element_t* element, bool isHead)
        {
            // Without a type it is JavaScript, as in a browser.
            std::string_view type = AttributeOf(element, "type");
            bool js = type.empty() || EqualsNoCase(type, "text/javascript");
            if (!js && !EqualsNoCase(type, "text/luau"))
            {
                builder.Warn(EqualsNoCase(type, "module") ? "a <script type=\"module\"> is not run: modules are not supported"
                                                          : "a <script> of type \"" + std::string(type.substr(0, 64)) + "\" is not run: pages run JavaScript and text/luau");
                return;
            }

            std::string_view path = AttributeOf(element, "src");
            const size_t before = header.scripts.size(), deferredBefore = deferred.size();
            if (path.empty())
                Inline(header.scripts, lxb_dom_interface_node(element));
            else if (lxb_dom_element_has_attribute(element, Bytes("defer"), 5))
                External(deferred, path);
            else
                External(header.scripts, path);
            if (header.scripts.size() != before)
                javascript.push_back(js);
            if (deferred.size() != deferredBefore)
                deferredJavascript.push_back(js);
            if (!isHead)
                late += header.scripts.size() - before;
        }

        void Link(lxb_dom_element_t* element)
        {
            if (EqualsNoCase(AttributeOf(element, "rel"), "stylesheet"))
                External(header.rcss, AttributeOf(element, "href"));
            else
                builder.Warn("a <link> that is no style sheet is left out");
        }
    };

    // Line ends as HTML has them after reading. Of a page that is too large only enough to be refused.
    std::string WithLineFeeds(std::string_view html)
    {
        if (html.size() > kMaxBytes)
            return std::string(html.substr(0, kMaxBytes + 1));
        if (StartsWithNoCase(html, "\xEF\xBB\xBF"))
            html.remove_prefix(3);
        std::string text;
        text.reserve(html.size());
        for (size_t i = 0; i < html.size(); i++)
        {
            if (html[i] != '\r')
                text += html[i];
            else if (i + 1 >= html.size() || html[i + 1] != '\n')
                text += '\n';
        }

        return text;
    }
}

namespace weft
{
    bool IsReadingHtml() { return g_reading > 0; }

    bool ReadHtmlDocument(Rml::ElementDocument& document, Rml::Stream& stream)
    {
        std::string url = stream.GetSourceURL().GetURL();
        if (stream.Length() > kMaxBytes)
        {
            Rml::Log::Message(Rml::Log::LT_ERROR, "%s is not read: the document is larger than 1 MiB", url.c_str());
            return false;
        }
        Rml::String content;
        stream.Read(content, stream.Length());
        std::string source = WithLineFeeds(content);
        Parsed parsed(source, nullptr);
        if (parsed.error != nullptr)
        {
            Rml::Log::Message(Rml::Log::LT_ERROR, "%s is not read: %s", url.c_str(), parsed.error);
            return false;
        }

        Builder builder(url);
        lxb_html_head_element_t* head = lxb_html_document_head_element(parsed.document);
        lxb_html_body_element_t* body = lxb_html_document_body_element(parsed.document);

        // The header first: the styles are there before the elements are.
        Rml::DocumentHeader header;
        header.source = url;
        Header reader(parsed, header, builder);
        if (head != nullptr)
            reader.Read(lxb_dom_interface_node(head), true);
        if (body != nullptr)
            reader.Read(lxb_dom_interface_node(body), false);
        size_t early = reader.Finish();
        SetScripts(document, early, std::move(reader.javascript));
        document.ProcessHeader(&header);

        if (body != nullptr)
        {
            Rml::XMLAttributes attributes = Builder::AttributesOf(lxb_dom_interface_element(body));
            if (attributes.count("template") != 0)
                builder.Warn("the attribute template of <body> does nothing");
            document.SetAttributes(attributes);
            builder.Fill(lxb_dom_interface_node(body), document);
        }

        return true;
    }

    void ReadHtmlInside(Rml::Element& parent, const std::string& html)
    {
        std::string source = WithLineFeeds(html);
        std::string name = parent.GetTagName();
        Parsed parsed(source, &name);
        if (parsed.error != nullptr)
        {
            Rml::Log::Message(Rml::Log::LT_ERROR, "HTML for <%s> is not read: %s", name.c_str(), parsed.error);
            return;
        }

        int startDepth = 1;
        for (Rml::Element* cur = parent.GetParentNode(); cur != nullptr; cur = cur->GetParentNode())
            startDepth++;
        Rml::ElementDocument* document = parent.GetOwnerDocument(); // none for an element that is in no tree
        Builder(document != nullptr ? document->GetSourceURL() : Rml::String("[element]"), true).Fill(parsed.root, parent, startDepth);
    }
}
