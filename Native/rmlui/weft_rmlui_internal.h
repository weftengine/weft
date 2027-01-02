#pragma once

#include "weft_rmlui.h"
#include "weft_html.h"
#include "weft_js.h"
#include "weft_scripts.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <unordered_map>
#include <vector>

#include <RmlUi/Core.h>
#include <RmlUi/Core/ElementText.h>
#include <RmlUi/Core/Elements/ElementFormControl.h>
#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <RmlUi/Core/Elements/ElementFormControlSelect.h>
#include <RmlUi/Core/Elements/ElementFormControlTextArea.h>
#include <RmlUi/Core/DecorationTypes.h>
#include <RmlUi/Core/ElementInstancer.h>
#include <RmlUi/Core/EventListenerInstancer.h>
#include <RmlUi/Core/Factory.h>
#include <RmlUi/Debugger.h>
#include "Core/FontEngineDefault/FontProvider.h"

struct ArEvent
{
    Rml::Event* event;
};

namespace weft::rmlui_detail
{
    struct Sink
    {
        std::vector<uint8_t>* bytes;
    };

    struct Slot
    {
        uint32_t generation = 1;
        bool used = false;
        Rml::ObserverPtr<Rml::Element> observer;
        Rml::ElementPtr owned;
    };

    class Listener final : public Rml::EventListener
    {
    public:
        uint64_t token = 0;
        Rml::String type;
        bool capture = false;
        Rml::ObserverPtr<Rml::Element> element;
        bool pending = false;
        Rml::String pendingCode;
        uint32_t pendingWriter = 0;

        void ProcessEvent(Rml::Event& event) override;
        void OnDetach(Rml::Element*) override;
    };

    extern ArHost g_host;
    extern bool g_initialized;
    extern std::vector<std::unique_ptr<std::vector<uint8_t>>> g_fonts;
    extern std::vector<Slot> g_slots;
    extern std::vector<uint32_t> g_freeSlots;
    extern std::unordered_map<uint64_t, std::unique_ptr<Listener>> g_listeners;
    extern uint64_t g_nextToken;
    extern Rml::ObserverPtr<Rml::Element> g_lastSiblingParent;
    extern int g_lastSiblingIndex;
    extern int g_scriptsOnStack;

    struct ScriptCall
    {
        ScriptCall() { g_scriptsOnStack++; }
        ~ScriptCall() { g_scriptsOnStack--; }
    };

    void RunAfterScripts();
    Rml::SystemInterface* GetSystemInterface();
    Rml::RenderInterface* GetRenderInterface();
    Rml::FileInterface* GetFileInterface();
    uint64_t DocumentId(Rml::ElementDocument* document);
    int32_t CopyOut(const Rml::String& text, char* buffer, int32_t capacity);
    ArElement Allocate(Rml::Element* element, Rml::ElementPtr owned = {});
    Slot* SlotOf(ArElement handle);
    Rml::Element* Get(ArElement handle);
    void FreeSlot(Slot& slot);
    void FreeAllSlots();
    bool CanChangeChildren(Rml::Element* parent);
    bool IsPartOfControl(Rml::Element* element);
    bool CanAdopt(Rml::Element* parent, const Slot& child);
    Rml::ElementDocument* DocumentOf(ArElement handle);
}
