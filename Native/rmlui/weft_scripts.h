#pragma once

#include <functional>

// RmlUi goes on with an element, a data expression or a data model after the event that ran a script, and that script may remove any of them.
// Our patches (patches/) ask here before they free one.
namespace weft
{
    // True while a script runs that RmlUi called: what the script removes is out of its tree at once and no observer pointer sees it any more, but its memory has to stay.
    bool IsScriptOnStack();

    // Runs `work` at the end of the next update of a context, when no function of RmlUi is on the stack.
    void AfterScripts(std::function<void()> work);
}
