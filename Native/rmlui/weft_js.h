#pragma once

#include <cstddef>
#include <cstdint>
#include <string>

namespace Rml
{
    class Element;
    class ElementDocument;
}

// JavaScript in pages, run by QuickJS-NG (weft_js.cpp). One runtime per page, made when its first <script> runs and freed with the page, so that a page cannot see or starve another. Pages come from mods:
// each runtime has a memory and a time limit, and nothing but the page and `game` is in it (no files, processes or modules).
namespace weft
{
    // ---- What weft_rmlui.cpp gives the scripts ----

    constexpr size_t kMaxDomText = 1024 * 1024;
    constexpr size_t kMaxDomSelector = 512;
    constexpr size_t kMaxDomTreeDepth = 256;
    constexpr size_t kMaxDomNodes = 50000;
    constexpr int kMaxDomDispatchDepth = 16;

    // Whether the element is one a control or a scrollbar is made of, and whether its children may be changed.
    bool IsPartOfControl(const Rml::Element* element);
    bool CanChangeChildren(const Rml::Element* element);
    // Whether the element is the one a context keeps its documents in.
    bool IsContextRoot(const Rml::Element* element);

    // Pure DOM helpers shared by the C API (Luau) and JavaScript.
    std::string Lower(std::string text);
    bool IsText(Rml::Element* element);
    Rml::Element* SelectBox(const Rml::Element* element);
    Rml::Element* Container(Rml::Element* element);
    Rml::Element* ParentOf(Rml::Element* element);
    size_t DepthOf(Rml::Element* element);
    size_t HeightOf(Rml::Element* element);
    Rml::Element* FindById(Rml::Element* element, const std::string& id);
    void AppendText(Rml::Element* element, std::string& into, size_t maxBytes);
    std::string CssName(const std::string& name);
    void SetAttributeOf(Rml::Element* element, const std::string& name, const std::string& value);

    // Around whatever may run a script: what it removes is freed later (weft_scripts.h).
    void EnterScript();
    void LeaveScript();

    namespace js
    {
        struct Page;

        // The limits of pages whose runtime is made afterwards; 0 keeps the default (64 MiB, 512 KiB of stack, 50 ms). `frameMilliseconds`: the share of a
        // frame of each owner, for its pages together, from now on (8 ms).
        void SetLimits(uint64_t memoryBytes, uint32_t stackBytes, double milliseconds, double frameMilliseconds);

        // A frame starts: each owner gets its share of it again (see Update and Post).
        void BeginFrame();

        // Once, after Rml::Initialise: events get a number, so that every listener of one event sees the same object.
        void Initialise();

        // The runtime of a document. `writer`: who loaded it, whose rights its scripts have. Null when there is no memory for one.
        Page* Create(Rml::ElementDocument* document, uint32_t writer);

        // Runs a script of the page. `line`: where it starts in `file`, for errors.
        void Run(Page* page, const std::string& code, const std::string& file, int line);

        // The document is gone. Safe to call while the page runs.
        void Destroy(Page* page);

        // Messages that waited and timers and animation frames that are due, as far as the owner's share of the frame goes. Once a frame.
        void Update(Page* page);

        // A value the host posted to the page, as JSON text. It waits for a later frame when the owner's share of this one is used up. False when the
        // page has no handler for the name.
        bool Post(Page* page, const std::string& name, const std::string& json);

        // Bytes the page's runtime has allocated.
        size_t MemoryUsed(const Page* page);

        // Whether JavaScript of any page is on the stack.
        bool IsRunning();
    }
}
