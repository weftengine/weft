#include "weft_html.h"

#include <algorithm>
#include <cstddef>
#include <string_view>

#include <RmlUi/Core.h>
#include <RmlUi/Core/Elements/ElementFormControlSelect.h>
#include <RmlUi/Core/Elements/ElementFormControlTextArea.h>
#include <RmlUi/Core/Elements/ElementTabSet.h>
#include <RmlUi/Core/Stream.h>
#include <lexbor/dom/interfaces/text.h>
#include <lexbor/html/html.h>

#include "DocumentHeader.h"
#include "XMLParseTools.h"

namespace
{
    // Each of these stops a page that would otherwise take gigabytes or minutes: pages come from mods. No page a person or a tool writes comes near them.
    constexpr size_t kMaxBytes = 1024 * 1024;
    constexpr size_t kMaxOpenElements = 256;   // how deep elements nest
    constexpr size_t kMaxOpenFormatting = 128; // <b>, <a>...: those left open are made again inside every block that follows
    constexpr size_t kMaxAttributes = 512;     // of one tag: each is compared with all the others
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

    struct Watch
    {
        lxb_html_tokenizer_token_f next = nullptr;
        void* nextContext = nullptr;
        lxb_html_tree_t* tree = nullptr;
        const char* why = nullptr;
    };

    size_t BytesOf(const lexbor_mraw_t* memory) { return memory->mem->chunk_length * memory->mem->chunk_min_size; }

    // Between the tokenizer and the tree: what a token may cost is bounded before it is paid, what it has left behind after.
    lxb_html_token_t* Watched(lxb_html_tokenizer_t* tokenizer, lxb_html_token_t* token, void* context)
    {
        auto* watch = static_cast<Watch*>(context);
        size_t attributes = 0;
        for (lxb_html_token_attr_t* attribute = token->attr_first; attribute != nullptr && watch->why == nullptr; attribute = attribute->next)
            if (++attributes > kMaxAttributes)
                watch->why = "a tag has too many attributes";

        lxb_html_token_t* result = nullptr;
        if (watch->why == nullptr)
        {
            result = watch->next(tokenizer, token, watch->nextContext);
            lxb_dom_document_t* document = &watch->tree->document->dom_document;
            if (watch->tree->open_elements->length > kMaxOpenElements)
                watch->why = "its elements nest too deep";
            else if (watch->tree->active_formatting->length > kMaxOpenFormatting)
                watch->why = "it leaves too many formatting tags open";
            else if (BytesOf(document->mraw) + BytesOf(document->text) > kMaxTreeBytes)
                watch->why = "its tags make far more elements than it has";
        }

        if (watch->why != nullptr)
        {
            tokenizer->status = LXB_STATUS_ERROR;
            return nullptr;
        }

        return result;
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
            lxb_tag_id_t tag = LXB_TAG_DIV;
            for (lxb_tag_id_t id = LXB_TAG__UNDEF + 1; id < LXB_TAG__LAST_ENTRY; id++)
            {
                size_t length = 0;
                const lxb_char_t* name = lxb_tag_name_by_id(id, &length);
                if (View(name, length) == inside)
                {
                    tag = id;
                    break;
                }
            }

            if (lxb_html_parse_fragment_chunk_begin(parser, nullptr, tag, LXB_NS_HTML) != LXB_STATUS_OK)
                return;
            if (lxb_html_parse_fragment_chunk_process(parser, Bytes(html), html.size()) != LXB_STATUS_OK)
            {
                if (parser->tree->document != nullptr)
                    document = parser->tree->document;
                return;
            }

            root = lxb_html_parse_fragment_chunk_end(parser);
            if (root != nullptr)
                document = lxb_html_interface_document(root->owner_document);
        }
    };

    // ---- Elements ----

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

        void Children(lxb_dom_node_t* node, Rml::Element& parent, int depth)
        {
            for (lxb_dom_node_t* child = node->first_child; child != nullptr; child = child->next)
                Node(child, parent, depth);
        }

    private:
        std::string url;
        bool inside;
        std::string lastWarning;
        int warnings = 0;

        static std::string Translated(const std::string& text)
        {
            Rml::String translated;
            Rml::GetSystemInterface()->TranslateString(translated, text);
            return translated;
        }

        // Not Factory::InstanceElementText: what it is given is RML, and this is the text itself, a '<' in it included.
        void Text(std::string_view raw, Rml::Element& parent)
        {
            if (std::all_of(raw.begin(), raw.end(), IsSpace))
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
                [](const lxb_char_t* data, size_t length, void* into) {
                    static_cast<std::string*>(into)->append(reinterpret_cast<const char*>(data), length);
                    return (lxb_status_t)LXB_STATUS_OK;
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
                Text(DataOf(node), parent);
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
                area->SetValue(Translated(TextOf(node)));
            else if (rmlui_dynamic_cast<Rml::ElementTabSet*>(element) != nullptr)
            {
                // <tabs> and <panels> are for style: what is in them belongs to the tab set.
                for (lxb_dom_node_t* child = node->first_child; child != nullptr; child = child->next)
                {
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
        Header(std::string_view source, Rml::DocumentHeader& header, Builder& builder) : source(source), header(header), builder(builder) {}

        // The scripts that run before the body is built: those of the <head> without `defer`. The others are put after them, the deferred ones last. To be called once, after Read.
        size_t Finish()
        {
            size_t early = header.scripts.size() - late;
            header.scripts.insert(header.scripts.end(), deferred.begin(), deferred.end());
            return early;
        }

        // Of the <head>, and what a browser takes from the body as well.
        void Read(lxb_dom_node_t* root, bool isHead)
        {
            for (lxb_dom_node_t* node = root->first_child; node != nullptr;)
            {
                bool into = true;
                if (node->type == LXB_DOM_NODE_TYPE_ELEMENT && node->ns == LXB_NS_HTML)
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
        std::string_view source;
        Rml::DocumentHeader& header;
        Builder& builder;
        Rml::DocumentHeader::ResourceList deferred; // <script defer src>
        size_t late = 0;                             // the scripts of the body
        size_t found = 0; // where in `source` the last style or script was
        int line = 1;     // its line

        // The line of the file that a style or a script begins on, so that an error in it says where it is.
        int LineOf(const std::string& content)
        {
            size_t at = source.find(content, found);
            if (at != std::string_view::npos)
            {
                line += (int)std::count(source.begin() + (std::ptrdiff_t)found, source.begin() + (std::ptrdiff_t)at, '\n');
                found = at;
            }

            return line;
        }

        void Inline(Rml::DocumentHeader::ResourceList& list, std::string content)
        {
            if (content.empty())
                return;
            Rml::DocumentHeader::Resource resource;
            resource.is_inline = true;
            resource.line = LineOf(content);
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

        void Style(lxb_dom_node_t* node) { Inline(header.rcss, TextOf(node)); }

        void Script(lxb_dom_element_t* element, bool isHead)
        {
            if (!EqualsNoCase(AttributeOf(element, "type"), "text/luau"))
            {
                builder.Warn("a <script> is not run: only type=\"text/luau\" is Luau (without a type it is JavaScript)");
                return;
            }

            std::string_view path = AttributeOf(element, "src");
            const size_t before = header.scripts.size();
            if (path.empty())
                Inline(header.scripts, TextOf(lxb_dom_interface_node(element)));
            else if (lxb_dom_element_has_attribute(element, Bytes("defer"), 5))
                External(deferred, path);
            else
                External(header.scripts, path);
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

    // Line ends as HTML has them after reading: what is found in the tree is found in this.
    std::string WithLineFeeds(std::string_view html)
    {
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
    bool ReadHtmlDocument(Rml::ElementDocument& document, Rml::Stream& stream)
    {
        Rml::String content;
        stream.Read(content, stream.Length());

        std::string url = stream.GetSourceURL().GetURL();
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
        Header reader(source, header, builder);
        if (head != nullptr)
            reader.Read(lxb_dom_interface_node(head), true);
        if (body != nullptr)
            reader.Read(lxb_dom_interface_node(body), false);
        SetEarlyScripts(document, reader.Finish());
        document.ProcessHeader(&header);

        if (body != nullptr)
        {
            document.SetAttributes(Builder::AttributesOf(lxb_dom_interface_element(body)));
            builder.Children(lxb_dom_interface_node(body), document, 1);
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

        Rml::ElementDocument* document = parent.GetOwnerDocument(); // none for an element that is in no tree
        Builder(document != nullptr ? document->GetSourceURL() : Rml::String("[element]"), true).Children(parsed.root, parent, 1);
    }
}
