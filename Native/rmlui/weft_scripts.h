#pragma once

#include <cstdint>
#include <functional>
#include <string>

// What our patches (patches/) of RmlUi know about the scripts of the host.
namespace Rml
{
    class Element;
}

namespace weft
{
    // ---- What a script removes ----
    // RmlUi goes on with an element, a data expression or a data model after the event that ran a script, and that script may remove any of them. RmlUi asks here before it frees one.

    // True while a script runs that RmlUi called: what the script removes is out of its tree at once and no observer pointer sees it any more, but its memory has to stay.
    bool IsScriptOnStack();

    // Runs `work` at the end of the next update of a context, when no function of RmlUi is on the stack.
    void AfterScripts(std::function<void()> work);

    // ---- Who writes ----
    // Scripts with different rights write into one document. A writer is a number the host gives: 0 is the game itself.

    // Nobody: what two scripts, neither of them the game's, wrote together. It has no rights.
    constexpr uint32_t kNoWriter = UINT32_MAX;

    // The script that is running, or for whom RmlUi makes something now (WriterScope).
    uint32_t CurrentWriter();

    // For what two of them had a part in: the one that is not the game.
    inline uint32_t BothWriters(uint32_t a, uint32_t b) { return a == b || b == 0 ? a : a == 0 ? b : kNoWriter; }

    // Whether the current writer may read the file; the host logs it when not.
    bool CanRead(const std::string& path);

    // Makes something for a writer while no script runs, or another one does.
    class WriterScope
    {
    public:
        explicit WriterScope(uint32_t writer);
        ~WriterScope();
        WriterScope(const WriterScope&) = delete;
        WriterScope& operator=(const WriterScope&) = delete;

    private:
        uint32_t previous;
    };

    // Of one element.
    struct Writers
    {
        // Whose rights the markup has that RmlUi makes from its data-* attributes.
        uint32_t code = CurrentWriter();
        // Whose rights the images have that its attributes and its style name.
        uint32_t files = code;

        void TouchCode() { code = BothWriters(code, CurrentWriter()); }

        // The last one, so that two mods that style an element of the game do not take its images away.
        void TouchFiles()
        {
            if (uint32_t writer = CurrentWriter())
                files = files == 0 ? writer : BothWriters(files, writer);
        }
    };

    // For markup that is written out from an element and read again: everybody who wrote in the element or in what is in it.
    uint32_t WriterOfAll(const Rml::Element& element);
}
