// Our C API over RmlUi: see weft_rmlui.h.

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

// The values the header promises are the ones RmlUi has.
static_assert(sizeof(ArVertex) == sizeof(Rml::Vertex), "Rml::Vertex is 20 bytes");
static_assert(offsetof(ArVertex, a) == 11 && offsetof(ArVertex, u) == 12, "the layout of Rml::Vertex");
static_assert((int)Rml::Log::LT_ALWAYS == AR_LOG_ALWAYS && (int)Rml::Log::LT_ERROR == AR_LOG_ERROR && (int)Rml::Log::LT_ASSERT == AR_LOG_ASSERT
    && (int)Rml::Log::LT_WARNING == AR_LOG_WARNING && (int)Rml::Log::LT_INFO == AR_LOG_INFO && (int)Rml::Log::LT_DEBUG == AR_LOG_DEBUG, "Rml::Log::Type");
static_assert((int)Rml::Input::KM_CTRL == AR_KM_CTRL && (int)Rml::Input::KM_SHIFT == AR_KM_SHIFT && (int)Rml::Input::KM_ALT == AR_KM_ALT && (int)Rml::Input::KM_META == AR_KM_META
    && (int)Rml::Input::KM_CAPSLOCK == AR_KM_CAPSLOCK && (int)Rml::Input::KM_NUMLOCK == AR_KM_NUMLOCK && (int)Rml::Input::KM_SCROLLLOCK == AR_KM_SCROLLLOCK, "Rml::Input::KeyModifier");
static_assert((int)Rml::EventPhase::None == AR_PHASE_NONE && (int)Rml::EventPhase::Capture == AR_PHASE_CAPTURE
    && (int)Rml::EventPhase::Target == AR_PHASE_TARGET && (int)Rml::EventPhase::Bubble == AR_PHASE_BUBBLE, "Rml::Event::EventPhase");
static_assert((int)Rml::Input::KI_UNKNOWN == AR_KEY_UNKNOWN, "KI_UNKNOWN");
static_assert((int)Rml::Input::KI_SPACE == AR_KEY_SPACE, "KI_SPACE");
static_assert((int)Rml::Input::KI_0 == AR_KEY_0, "KI_0");
static_assert((int)Rml::Input::KI_1 == AR_KEY_1, "KI_1");
static_assert((int)Rml::Input::KI_2 == AR_KEY_2, "KI_2");
static_assert((int)Rml::Input::KI_3 == AR_KEY_3, "KI_3");
static_assert((int)Rml::Input::KI_4 == AR_KEY_4, "KI_4");
static_assert((int)Rml::Input::KI_5 == AR_KEY_5, "KI_5");
static_assert((int)Rml::Input::KI_6 == AR_KEY_6, "KI_6");
static_assert((int)Rml::Input::KI_7 == AR_KEY_7, "KI_7");
static_assert((int)Rml::Input::KI_8 == AR_KEY_8, "KI_8");
static_assert((int)Rml::Input::KI_9 == AR_KEY_9, "KI_9");
static_assert((int)Rml::Input::KI_A == AR_KEY_A, "KI_A");
static_assert((int)Rml::Input::KI_B == AR_KEY_B, "KI_B");
static_assert((int)Rml::Input::KI_C == AR_KEY_C, "KI_C");
static_assert((int)Rml::Input::KI_D == AR_KEY_D, "KI_D");
static_assert((int)Rml::Input::KI_E == AR_KEY_E, "KI_E");
static_assert((int)Rml::Input::KI_F == AR_KEY_F, "KI_F");
static_assert((int)Rml::Input::KI_G == AR_KEY_G, "KI_G");
static_assert((int)Rml::Input::KI_H == AR_KEY_H, "KI_H");
static_assert((int)Rml::Input::KI_I == AR_KEY_I, "KI_I");
static_assert((int)Rml::Input::KI_J == AR_KEY_J, "KI_J");
static_assert((int)Rml::Input::KI_K == AR_KEY_K, "KI_K");
static_assert((int)Rml::Input::KI_L == AR_KEY_L, "KI_L");
static_assert((int)Rml::Input::KI_M == AR_KEY_M, "KI_M");
static_assert((int)Rml::Input::KI_N == AR_KEY_N, "KI_N");
static_assert((int)Rml::Input::KI_O == AR_KEY_O, "KI_O");
static_assert((int)Rml::Input::KI_P == AR_KEY_P, "KI_P");
static_assert((int)Rml::Input::KI_Q == AR_KEY_Q, "KI_Q");
static_assert((int)Rml::Input::KI_R == AR_KEY_R, "KI_R");
static_assert((int)Rml::Input::KI_S == AR_KEY_S, "KI_S");
static_assert((int)Rml::Input::KI_T == AR_KEY_T, "KI_T");
static_assert((int)Rml::Input::KI_U == AR_KEY_U, "KI_U");
static_assert((int)Rml::Input::KI_V == AR_KEY_V, "KI_V");
static_assert((int)Rml::Input::KI_W == AR_KEY_W, "KI_W");
static_assert((int)Rml::Input::KI_X == AR_KEY_X, "KI_X");
static_assert((int)Rml::Input::KI_Y == AR_KEY_Y, "KI_Y");
static_assert((int)Rml::Input::KI_Z == AR_KEY_Z, "KI_Z");
static_assert((int)Rml::Input::KI_OEM_1 == AR_KEY_OEM_1, "KI_OEM_1");
static_assert((int)Rml::Input::KI_OEM_PLUS == AR_KEY_OEM_PLUS, "KI_OEM_PLUS");
static_assert((int)Rml::Input::KI_OEM_COMMA == AR_KEY_OEM_COMMA, "KI_OEM_COMMA");
static_assert((int)Rml::Input::KI_OEM_MINUS == AR_KEY_OEM_MINUS, "KI_OEM_MINUS");
static_assert((int)Rml::Input::KI_OEM_PERIOD == AR_KEY_OEM_PERIOD, "KI_OEM_PERIOD");
static_assert((int)Rml::Input::KI_OEM_2 == AR_KEY_OEM_2, "KI_OEM_2");
static_assert((int)Rml::Input::KI_OEM_3 == AR_KEY_OEM_3, "KI_OEM_3");
static_assert((int)Rml::Input::KI_OEM_4 == AR_KEY_OEM_4, "KI_OEM_4");
static_assert((int)Rml::Input::KI_OEM_5 == AR_KEY_OEM_5, "KI_OEM_5");
static_assert((int)Rml::Input::KI_OEM_6 == AR_KEY_OEM_6, "KI_OEM_6");
static_assert((int)Rml::Input::KI_OEM_7 == AR_KEY_OEM_7, "KI_OEM_7");
static_assert((int)Rml::Input::KI_OEM_8 == AR_KEY_OEM_8, "KI_OEM_8");
static_assert((int)Rml::Input::KI_OEM_102 == AR_KEY_OEM_102, "KI_OEM_102");
static_assert((int)Rml::Input::KI_NUMPAD0 == AR_KEY_NUMPAD0, "KI_NUMPAD0");
static_assert((int)Rml::Input::KI_NUMPAD1 == AR_KEY_NUMPAD1, "KI_NUMPAD1");
static_assert((int)Rml::Input::KI_NUMPAD2 == AR_KEY_NUMPAD2, "KI_NUMPAD2");
static_assert((int)Rml::Input::KI_NUMPAD3 == AR_KEY_NUMPAD3, "KI_NUMPAD3");
static_assert((int)Rml::Input::KI_NUMPAD4 == AR_KEY_NUMPAD4, "KI_NUMPAD4");
static_assert((int)Rml::Input::KI_NUMPAD5 == AR_KEY_NUMPAD5, "KI_NUMPAD5");
static_assert((int)Rml::Input::KI_NUMPAD6 == AR_KEY_NUMPAD6, "KI_NUMPAD6");
static_assert((int)Rml::Input::KI_NUMPAD7 == AR_KEY_NUMPAD7, "KI_NUMPAD7");
static_assert((int)Rml::Input::KI_NUMPAD8 == AR_KEY_NUMPAD8, "KI_NUMPAD8");
static_assert((int)Rml::Input::KI_NUMPAD9 == AR_KEY_NUMPAD9, "KI_NUMPAD9");
static_assert((int)Rml::Input::KI_NUMPADENTER == AR_KEY_NUMPADENTER, "KI_NUMPADENTER");
static_assert((int)Rml::Input::KI_MULTIPLY == AR_KEY_MULTIPLY, "KI_MULTIPLY");
static_assert((int)Rml::Input::KI_ADD == AR_KEY_ADD, "KI_ADD");
static_assert((int)Rml::Input::KI_SEPARATOR == AR_KEY_SEPARATOR, "KI_SEPARATOR");
static_assert((int)Rml::Input::KI_SUBTRACT == AR_KEY_SUBTRACT, "KI_SUBTRACT");
static_assert((int)Rml::Input::KI_DECIMAL == AR_KEY_DECIMAL, "KI_DECIMAL");
static_assert((int)Rml::Input::KI_DIVIDE == AR_KEY_DIVIDE, "KI_DIVIDE");
static_assert((int)Rml::Input::KI_OEM_NEC_EQUAL == AR_KEY_OEM_NEC_EQUAL, "KI_OEM_NEC_EQUAL");
static_assert((int)Rml::Input::KI_BACK == AR_KEY_BACK, "KI_BACK");
static_assert((int)Rml::Input::KI_TAB == AR_KEY_TAB, "KI_TAB");
static_assert((int)Rml::Input::KI_CLEAR == AR_KEY_CLEAR, "KI_CLEAR");
static_assert((int)Rml::Input::KI_RETURN == AR_KEY_RETURN, "KI_RETURN");
static_assert((int)Rml::Input::KI_PAUSE == AR_KEY_PAUSE, "KI_PAUSE");
static_assert((int)Rml::Input::KI_CAPITAL == AR_KEY_CAPITAL, "KI_CAPITAL");
static_assert((int)Rml::Input::KI_KANA == AR_KEY_KANA, "KI_KANA");
static_assert((int)Rml::Input::KI_HANGUL == AR_KEY_HANGUL, "KI_HANGUL");
static_assert((int)Rml::Input::KI_JUNJA == AR_KEY_JUNJA, "KI_JUNJA");
static_assert((int)Rml::Input::KI_FINAL == AR_KEY_FINAL, "KI_FINAL");
static_assert((int)Rml::Input::KI_HANJA == AR_KEY_HANJA, "KI_HANJA");
static_assert((int)Rml::Input::KI_KANJI == AR_KEY_KANJI, "KI_KANJI");
static_assert((int)Rml::Input::KI_ESCAPE == AR_KEY_ESCAPE, "KI_ESCAPE");
static_assert((int)Rml::Input::KI_CONVERT == AR_KEY_CONVERT, "KI_CONVERT");
static_assert((int)Rml::Input::KI_NONCONVERT == AR_KEY_NONCONVERT, "KI_NONCONVERT");
static_assert((int)Rml::Input::KI_ACCEPT == AR_KEY_ACCEPT, "KI_ACCEPT");
static_assert((int)Rml::Input::KI_MODECHANGE == AR_KEY_MODECHANGE, "KI_MODECHANGE");
static_assert((int)Rml::Input::KI_PRIOR == AR_KEY_PRIOR, "KI_PRIOR");
static_assert((int)Rml::Input::KI_NEXT == AR_KEY_NEXT, "KI_NEXT");
static_assert((int)Rml::Input::KI_END == AR_KEY_END, "KI_END");
static_assert((int)Rml::Input::KI_HOME == AR_KEY_HOME, "KI_HOME");
static_assert((int)Rml::Input::KI_LEFT == AR_KEY_LEFT, "KI_LEFT");
static_assert((int)Rml::Input::KI_UP == AR_KEY_UP, "KI_UP");
static_assert((int)Rml::Input::KI_RIGHT == AR_KEY_RIGHT, "KI_RIGHT");
static_assert((int)Rml::Input::KI_DOWN == AR_KEY_DOWN, "KI_DOWN");
static_assert((int)Rml::Input::KI_SELECT == AR_KEY_SELECT, "KI_SELECT");
static_assert((int)Rml::Input::KI_PRINT == AR_KEY_PRINT, "KI_PRINT");
static_assert((int)Rml::Input::KI_EXECUTE == AR_KEY_EXECUTE, "KI_EXECUTE");
static_assert((int)Rml::Input::KI_SNAPSHOT == AR_KEY_SNAPSHOT, "KI_SNAPSHOT");
static_assert((int)Rml::Input::KI_INSERT == AR_KEY_INSERT, "KI_INSERT");
static_assert((int)Rml::Input::KI_DELETE == AR_KEY_DELETE, "KI_DELETE");
static_assert((int)Rml::Input::KI_HELP == AR_KEY_HELP, "KI_HELP");
static_assert((int)Rml::Input::KI_LWIN == AR_KEY_LWIN, "KI_LWIN");
static_assert((int)Rml::Input::KI_RWIN == AR_KEY_RWIN, "KI_RWIN");
static_assert((int)Rml::Input::KI_APPS == AR_KEY_APPS, "KI_APPS");
static_assert((int)Rml::Input::KI_POWER == AR_KEY_POWER, "KI_POWER");
static_assert((int)Rml::Input::KI_SLEEP == AR_KEY_SLEEP, "KI_SLEEP");
static_assert((int)Rml::Input::KI_WAKE == AR_KEY_WAKE, "KI_WAKE");
static_assert((int)Rml::Input::KI_F1 == AR_KEY_F1, "KI_F1");
static_assert((int)Rml::Input::KI_F2 == AR_KEY_F2, "KI_F2");
static_assert((int)Rml::Input::KI_F3 == AR_KEY_F3, "KI_F3");
static_assert((int)Rml::Input::KI_F4 == AR_KEY_F4, "KI_F4");
static_assert((int)Rml::Input::KI_F5 == AR_KEY_F5, "KI_F5");
static_assert((int)Rml::Input::KI_F6 == AR_KEY_F6, "KI_F6");
static_assert((int)Rml::Input::KI_F7 == AR_KEY_F7, "KI_F7");
static_assert((int)Rml::Input::KI_F8 == AR_KEY_F8, "KI_F8");
static_assert((int)Rml::Input::KI_F9 == AR_KEY_F9, "KI_F9");
static_assert((int)Rml::Input::KI_F10 == AR_KEY_F10, "KI_F10");
static_assert((int)Rml::Input::KI_F11 == AR_KEY_F11, "KI_F11");
static_assert((int)Rml::Input::KI_F12 == AR_KEY_F12, "KI_F12");
static_assert((int)Rml::Input::KI_F13 == AR_KEY_F13, "KI_F13");
static_assert((int)Rml::Input::KI_F14 == AR_KEY_F14, "KI_F14");
static_assert((int)Rml::Input::KI_F15 == AR_KEY_F15, "KI_F15");
static_assert((int)Rml::Input::KI_F16 == AR_KEY_F16, "KI_F16");
static_assert((int)Rml::Input::KI_F17 == AR_KEY_F17, "KI_F17");
static_assert((int)Rml::Input::KI_F18 == AR_KEY_F18, "KI_F18");
static_assert((int)Rml::Input::KI_F19 == AR_KEY_F19, "KI_F19");
static_assert((int)Rml::Input::KI_F20 == AR_KEY_F20, "KI_F20");
static_assert((int)Rml::Input::KI_F21 == AR_KEY_F21, "KI_F21");
static_assert((int)Rml::Input::KI_F22 == AR_KEY_F22, "KI_F22");
static_assert((int)Rml::Input::KI_F23 == AR_KEY_F23, "KI_F23");
static_assert((int)Rml::Input::KI_F24 == AR_KEY_F24, "KI_F24");
static_assert((int)Rml::Input::KI_NUMLOCK == AR_KEY_NUMLOCK, "KI_NUMLOCK");
static_assert((int)Rml::Input::KI_SCROLL == AR_KEY_SCROLL, "KI_SCROLL");
static_assert((int)Rml::Input::KI_OEM_FJ_JISHO == AR_KEY_OEM_FJ_JISHO, "KI_OEM_FJ_JISHO");
static_assert((int)Rml::Input::KI_OEM_FJ_MASSHOU == AR_KEY_OEM_FJ_MASSHOU, "KI_OEM_FJ_MASSHOU");
static_assert((int)Rml::Input::KI_OEM_FJ_TOUROKU == AR_KEY_OEM_FJ_TOUROKU, "KI_OEM_FJ_TOUROKU");
static_assert((int)Rml::Input::KI_OEM_FJ_LOYA == AR_KEY_OEM_FJ_LOYA, "KI_OEM_FJ_LOYA");
static_assert((int)Rml::Input::KI_OEM_FJ_ROYA == AR_KEY_OEM_FJ_ROYA, "KI_OEM_FJ_ROYA");
static_assert((int)Rml::Input::KI_LSHIFT == AR_KEY_LSHIFT, "KI_LSHIFT");
static_assert((int)Rml::Input::KI_RSHIFT == AR_KEY_RSHIFT, "KI_RSHIFT");
static_assert((int)Rml::Input::KI_LCONTROL == AR_KEY_LCONTROL, "KI_LCONTROL");
static_assert((int)Rml::Input::KI_RCONTROL == AR_KEY_RCONTROL, "KI_RCONTROL");
static_assert((int)Rml::Input::KI_LMENU == AR_KEY_LMENU, "KI_LMENU");
static_assert((int)Rml::Input::KI_RMENU == AR_KEY_RMENU, "KI_RMENU");
static_assert((int)Rml::Input::KI_BROWSER_BACK == AR_KEY_BROWSER_BACK, "KI_BROWSER_BACK");
static_assert((int)Rml::Input::KI_BROWSER_FORWARD == AR_KEY_BROWSER_FORWARD, "KI_BROWSER_FORWARD");
static_assert((int)Rml::Input::KI_BROWSER_REFRESH == AR_KEY_BROWSER_REFRESH, "KI_BROWSER_REFRESH");
static_assert((int)Rml::Input::KI_BROWSER_STOP == AR_KEY_BROWSER_STOP, "KI_BROWSER_STOP");
static_assert((int)Rml::Input::KI_BROWSER_SEARCH == AR_KEY_BROWSER_SEARCH, "KI_BROWSER_SEARCH");
static_assert((int)Rml::Input::KI_BROWSER_FAVORITES == AR_KEY_BROWSER_FAVORITES, "KI_BROWSER_FAVORITES");
static_assert((int)Rml::Input::KI_BROWSER_HOME == AR_KEY_BROWSER_HOME, "KI_BROWSER_HOME");
static_assert((int)Rml::Input::KI_VOLUME_MUTE == AR_KEY_VOLUME_MUTE, "KI_VOLUME_MUTE");
static_assert((int)Rml::Input::KI_VOLUME_DOWN == AR_KEY_VOLUME_DOWN, "KI_VOLUME_DOWN");
static_assert((int)Rml::Input::KI_VOLUME_UP == AR_KEY_VOLUME_UP, "KI_VOLUME_UP");
static_assert((int)Rml::Input::KI_MEDIA_NEXT_TRACK == AR_KEY_MEDIA_NEXT_TRACK, "KI_MEDIA_NEXT_TRACK");
static_assert((int)Rml::Input::KI_MEDIA_PREV_TRACK == AR_KEY_MEDIA_PREV_TRACK, "KI_MEDIA_PREV_TRACK");
static_assert((int)Rml::Input::KI_MEDIA_STOP == AR_KEY_MEDIA_STOP, "KI_MEDIA_STOP");
static_assert((int)Rml::Input::KI_MEDIA_PLAY_PAUSE == AR_KEY_MEDIA_PLAY_PAUSE, "KI_MEDIA_PLAY_PAUSE");
static_assert((int)Rml::Input::KI_LAUNCH_MAIL == AR_KEY_LAUNCH_MAIL, "KI_LAUNCH_MAIL");
static_assert((int)Rml::Input::KI_LAUNCH_MEDIA_SELECT == AR_KEY_LAUNCH_MEDIA_SELECT, "KI_LAUNCH_MEDIA_SELECT");
static_assert((int)Rml::Input::KI_LAUNCH_APP1 == AR_KEY_LAUNCH_APP1, "KI_LAUNCH_APP1");
static_assert((int)Rml::Input::KI_LAUNCH_APP2 == AR_KEY_LAUNCH_APP2, "KI_LAUNCH_APP2");
static_assert((int)Rml::Input::KI_OEM_AX == AR_KEY_OEM_AX, "KI_OEM_AX");
static_assert((int)Rml::Input::KI_ICO_HELP == AR_KEY_ICO_HELP, "KI_ICO_HELP");
static_assert((int)Rml::Input::KI_ICO_00 == AR_KEY_ICO_00, "KI_ICO_00");
static_assert((int)Rml::Input::KI_PROCESSKEY == AR_KEY_PROCESSKEY, "KI_PROCESSKEY");
static_assert((int)Rml::Input::KI_ICO_CLEAR == AR_KEY_ICO_CLEAR, "KI_ICO_CLEAR");
static_assert((int)Rml::Input::KI_ATTN == AR_KEY_ATTN, "KI_ATTN");
static_assert((int)Rml::Input::KI_CRSEL == AR_KEY_CRSEL, "KI_CRSEL");
static_assert((int)Rml::Input::KI_EXSEL == AR_KEY_EXSEL, "KI_EXSEL");
static_assert((int)Rml::Input::KI_EREOF == AR_KEY_EREOF, "KI_EREOF");
static_assert((int)Rml::Input::KI_PLAY == AR_KEY_PLAY, "KI_PLAY");
static_assert((int)Rml::Input::KI_ZOOM == AR_KEY_ZOOM, "KI_ZOOM");
static_assert((int)Rml::Input::KI_PA1 == AR_KEY_PA1, "KI_PA1");
static_assert((int)Rml::Input::KI_OEM_CLEAR == AR_KEY_OEM_CLEAR, "KI_OEM_CLEAR");
static_assert((int)Rml::Input::KI_LMETA == AR_KEY_LMETA, "KI_LMETA");
static_assert((int)Rml::Input::KI_RMETA == AR_KEY_RMETA, "KI_RMETA");
static_assert((int)Rml::Input::KI_FIRST_CUSTOM_KEY == AR_KEY_FIRST_CUSTOM_KEY, "KI_FIRST_CUSTOM_KEY");
static_assert((int)Rml::Input::KI_LAST_CUSTOM_KEY == AR_KEY_LAST_CUSTOM_KEY, "KI_LAST_CUSTOM_KEY");

struct ArEvent
{
    Rml::Event* event;
};

namespace
{
    // ---- What scripts remove ---------------------------------------------------------------------------------------------------------

    int g_scriptsOnStack = 0;
    std::vector<std::function<void()>> g_later;

    // Around every call of the host that may run a script.
    struct ScriptCall
    {
        ScriptCall() { g_scriptsOnStack++; }
        ~ScriptCall() { g_scriptsOnStack--; }
    };

    // Freeing an element can run a script again (its document is gone), which removes more.
    void RunAfterScripts()
    {
        while (!g_later.empty())
        {
            std::vector<std::function<void()>> now = std::move(g_later);
            g_later.clear();
            for (std::function<void()>& free : now)
                free();
        }
    }
}

bool weft::IsScriptOnStack() { return g_scriptsOnStack > 0; }

void weft::EnterScript() { g_scriptsOnStack++; }

void weft::LeaveScript() { g_scriptsOnStack--; }

void weft::AfterScripts(std::function<void()> free) { g_later.push_back(std::move(free)); }

// The element of a context that its documents are in. It is RmlUi's own: a context counts on documents, and nothing else, being in it.
bool weft::IsContextRoot(const Rml::Element* element)
{
    for (int i = 0; i < Rml::GetNumContexts(); i++)
    {
        Rml::Context* context = Rml::GetContext(i); // null while it is being destroyed, and its elements are still sending their last events
        if (context != nullptr && context->GetRootElement() == element)
            return true;
    }
    return false;
}

// Whether an element is one that a control or a scrollbar is made of (the arrow of a select, the bar of a slider): the control keeps pointers to them, so
// they are not to be removed, nor given other content. The options of a select, in its selectbox, are the document's own.
bool weft::IsPartOfControl(const Rml::Element* element)
{
    for (const Rml::Element* parent; (parent = element->GetParentNode()) != nullptr; element = parent)
    {
        if (parent->GetTagName() == "selectbox")
            return false;
        for (int i = parent->GetNumChildren(); i < parent->GetNumChildren(true); i++)
            if (parent->GetChild(i) == element)
                return true;
    }
    return false;
}

bool weft::CanChangeChildren(const Rml::Element* element) { return element->GetTagName() == "selectbox" || !IsPartOfControl(element); }

std::string weft::Lower(std::string text)
{
    for (char& c : text)
        if (c >= 'A' && c <= 'Z')
            c = (char)(c - 'A' + 'a');
    return text;
}

bool weft::IsText(Rml::Element* element) { return rmlui_dynamic_cast<Rml::ElementText*>(element) != nullptr; }

Rml::Element* weft::SelectBox(const Rml::Element* element)
{
    if (rmlui_dynamic_cast<const Rml::ElementFormControlSelect*>(element) != nullptr)
        for (int i = element->GetNumChildren(); i < element->GetNumChildren(true); i++)
            if (element->GetChild(i)->GetTagName() == "selectbox")
                return element->GetChild(i);
    return nullptr;
}

Rml::Element* weft::Container(Rml::Element* element)
{
    Rml::Element* box = SelectBox(element);
    return box != nullptr ? box : element;
}

Rml::Element* weft::ParentOf(Rml::Element* element)
{
    Rml::Element* parent = element->GetParentNode();
    if (parent == nullptr || IsContextRoot(parent))
        return nullptr;
    if (parent->GetTagName() == "selectbox" && parent->GetParentNode() != nullptr && SelectBox(parent->GetParentNode()) == parent)
        return parent->GetParentNode();
    return parent;
}

size_t weft::DepthOf(Rml::Element* element)
{
    size_t depth = 0;
    for (Rml::Element* e = element; e != nullptr; e = e->GetParentNode())
        depth++;
    return depth;
}

static size_t HeightOfImpl(Rml::Element* element, size_t depth)
{
    if (element == nullptr || depth >= weft::kMaxDomTreeDepth)
        return 1;
    size_t height = 0;
    for (int i = 0; i < element->GetNumChildren(true); i++)
        height = std::max(height, HeightOfImpl(element->GetChild(i), depth + 1));
    return height + 1;
}

size_t weft::HeightOf(Rml::Element* element) { return HeightOfImpl(element, 0); }

static Rml::Element* FindByIdImpl(Rml::Element* element, const std::string& id, size_t depth)
{
    if (element == nullptr || depth > weft::kMaxDomTreeDepth)
        return nullptr;
    if (element->GetId() == id)
        return element;
    Rml::Element* container = weft::Container(element);
    for (int i = 0; i < container->GetNumChildren(); i++)
        if (Rml::Element* found = FindByIdImpl(container->GetChild(i), id, depth + 1))
            return found;
    return nullptr;
}

Rml::Element* weft::FindById(Rml::Element* element, const std::string& id) { return FindByIdImpl(element, id, 0); }

static void AppendTextImpl(Rml::Element* element, std::string& into, size_t maxBytes, size_t depth)
{
    if (element == nullptr || into.size() >= maxBytes || depth > weft::kMaxDomTreeDepth)
        return;
    if (auto* text = rmlui_dynamic_cast<Rml::ElementText*>(element))
    {
        const Rml::String& value = text->GetText();
        size_t take = std::min(value.size(), maxBytes - into.size());
        into.append(value.data(), take);
        return;
    }
    for (int i = 0; i < element->GetNumChildren() && into.size() < maxBytes; i++)
        AppendTextImpl(element->GetChild(i), into, maxBytes, depth + 1);
}

void weft::AppendText(Rml::Element* element, std::string& into, size_t maxBytes) { AppendTextImpl(element, into, maxBytes, 0); }

std::string weft::CssName(const std::string& name)
{
    if (name.compare(0, 2, "--") == 0)
        return name;
    std::string css;
    css.reserve(name.size());
    for (char c : name)
    {
        if (c >= 'A' && c <= 'Z')
        {
            css += '-';
            css += (char)(c - 'A' + 'a');
        }
        else
            css += c;
    }
    return css == "css-float" ? "float" : css;
}

void weft::SetAttributeOf(Rml::Element* element, const std::string& name, const std::string& value)
{
    bool made = name.compare(0, 5, "data-") == 0 || name.compare(0, 6, "rmlui-") == 0 || name.compare(0, 2, "on") == 0;
    if (made)
        element->writers.TouchCode();
    if (made || name == "src" || name == "sprite" || name == "style")
        element->writers.TouchFiles();
    element->SetAttribute(name, Rml::String(value));
}

namespace
{
    using weft::CanChangeChildren;
    using weft::IsContextRoot;
    using weft::IsPartOfControl;

    // ---- The host --------------------------------------------------------------------------------------------------------------------

    ArHost g_host = {};
    bool g_initialized = false;

    uint32_t SetWriter(uint32_t writer) { return g_host.set_writer != nullptr ? g_host.set_writer(g_host.user, writer) : 0; }
}

uint32_t weft::CurrentWriter() { return g_host.current_writer != nullptr ? g_host.current_writer(g_host.user) : 0; }

bool weft::CanRead(const std::string& path) { return g_host.can_read == nullptr || g_host.can_read(g_host.user, path.c_str()) != 0; }

weft::WriterScope::WriterScope(uint32_t writer) : previous(SetWriter(writer)) {}

weft::WriterScope::~WriterScope() { SetWriter(previous); }

static uint32_t WriterOfAllImpl(const Rml::Element& element, size_t depth)
{
    uint32_t writer = weft::BothWriters(element.writers.code, element.writers.files);
    if (depth >= weft::kMaxDomTreeDepth)
        return writer;
    for (int i = 0; i < element.GetNumChildren(true); i++)
        writer = weft::BothWriters(writer, WriterOfAllImpl(*element.GetChild(i), depth + 1));
    return writer;
}

uint32_t weft::WriterOfAll(const Rml::Element& element)
{
    return WriterOfAllImpl(element, 0);
}

namespace
{

    struct Sink
    {
        std::vector<uint8_t>* bytes;
    };

    class HostRenderInterface final : public Rml::RenderInterface
    {
    public:
        Rml::CompiledGeometryHandle CompileGeometry(Rml::Span<const Rml::Vertex> vertices, Rml::Span<const int> indices) override
        {
            if (g_host.compile_geometry == nullptr)
                return 0;
            return g_host.compile_geometry(g_host.user, reinterpret_cast<const ArVertex*>(vertices.data()), (int32_t)vertices.size(), indices.data(), (int32_t)indices.size());
        }

        void RenderGeometry(Rml::CompiledGeometryHandle geometry, Rml::Vector2f translation, Rml::TextureHandle texture) override
        {
            if (g_host.render_geometry != nullptr)
                g_host.render_geometry(g_host.user, geometry, translation.x, translation.y, texture);
        }

        void ReleaseGeometry(Rml::CompiledGeometryHandle geometry) override
        {
            if (g_host.release_geometry != nullptr)
                g_host.release_geometry(g_host.user, geometry);
        }

        Rml::TextureHandle LoadTexture(Rml::Vector2i& dimensions, const Rml::String& source) override
        {
            if (g_host.load_texture == nullptr)
                return 0;
            int32_t width = 0, height = 0;
            Rml::TextureHandle texture = g_host.load_texture(g_host.user, source.c_str(), &width, &height);
            dimensions = Rml::Vector2i(width, height);
            return texture;
        }

        Rml::TextureHandle GenerateTexture(Rml::Span<const Rml::byte> source, Rml::Vector2i dimensions) override
        {
            if (g_host.generate_texture == nullptr)
                return 0;
            return g_host.generate_texture(g_host.user, source.data(), dimensions.x, dimensions.y);
        }

        void ReleaseTexture(Rml::TextureHandle texture) override
        {
            if (g_host.release_texture != nullptr)
                g_host.release_texture(g_host.user, texture);
        }

        void EnableScissorRegion(bool enable) override
        {
            if (g_host.enable_scissor != nullptr)
                g_host.enable_scissor(g_host.user, enable ? 1 : 0);
        }

        void SetScissorRegion(Rml::Rectanglei region) override
        {
            if (g_host.set_scissor != nullptr)
                g_host.set_scissor(g_host.user, region.Left(), region.Top(), region.Width(), region.Height());
        }

        void SetTransform(const Rml::Matrix4f* transform) override
        {
            if (g_host.set_transform != nullptr)
                g_host.set_transform(g_host.user, transform != nullptr ? transform->data() : nullptr);
        }

        // ---- Effects: the base class does nothing and RmlUi then draws without them ----

        void EnableClipMask(bool enable) override
        {
            if (g_host.enable_clip_mask != nullptr)
                g_host.enable_clip_mask(g_host.user, enable ? 1 : 0);
        }

        void RenderToClipMask(Rml::ClipMaskOperation operation, Rml::CompiledGeometryHandle geometry, Rml::Vector2f translation) override
        {
            if (g_host.render_to_clip_mask != nullptr)
                g_host.render_to_clip_mask(g_host.user, (int32_t)operation, geometry, translation.x, translation.y);
        }

        Rml::LayerHandle PushLayer() override { return g_host.push_layer != nullptr ? (Rml::LayerHandle)g_host.push_layer(g_host.user) : 0; }

        void CompositeLayers(Rml::LayerHandle source, Rml::LayerHandle destination, Rml::BlendMode blendMode, Rml::Span<const Rml::CompiledFilterHandle> filters) override
        {
            if (g_host.composite_layers == nullptr)
                return;
            std::vector<ArHandle> handles(filters.begin(), filters.end());
            g_host.composite_layers(g_host.user, source, destination, blendMode == Rml::BlendMode::Replace ? 1 : 0, handles.data(), (int32_t)handles.size());
        }

        void PopLayer() override
        {
            if (g_host.pop_layer != nullptr)
                g_host.pop_layer(g_host.user);
        }

        Rml::TextureHandle SaveLayerAsTexture() override { return g_host.save_layer_as_texture != nullptr ? (Rml::TextureHandle)g_host.save_layer_as_texture(g_host.user) : 0; }

        Rml::CompiledFilterHandle SaveLayerAsMaskImage() override { return g_host.save_layer_as_mask_image != nullptr ? (Rml::CompiledFilterHandle)g_host.save_layer_as_mask_image(g_host.user) : 0; }

        Rml::CompiledFilterHandle CompileFilter(const Rml::String& name, const Rml::Dictionary& parameters) override;

        void ReleaseFilter(Rml::CompiledFilterHandle filter) override
        {
            if (g_host.release_filter != nullptr)
                g_host.release_filter(g_host.user, filter);
        }

        Rml::CompiledShaderHandle CompileShader(const Rml::String& name, const Rml::Dictionary& parameters) override;

        void RenderShader(Rml::CompiledShaderHandle shader, Rml::CompiledGeometryHandle geometry, Rml::Vector2f translation, Rml::TextureHandle texture) override
        {
            if (g_host.render_shader != nullptr)
                g_host.render_shader(g_host.user, shader, geometry, translation.x, translation.y, texture);
        }

        void ReleaseShader(Rml::CompiledShaderHandle shader) override
        {
            if (g_host.release_shader != nullptr)
                g_host.release_shader(g_host.user, shader);
        }
    };

    // The CSS filter functions as 4x5 color matrices (r, g, b, a rows; r, g, b, a, offset columns), on a color whose alpha is not multiplied in (the host does that before and after).
    void IdentityMatrix(float (&m)[20])
    {
        std::memset(m, 0, sizeof(m));
        m[0] = m[6] = m[12] = m[18] = 1.f;
    }

    bool ColorMatrixFor(const Rml::String& name, float value, float (&m)[20])
    {
        IdentityMatrix(m);
        auto rgb = [&](int row, float r, float g, float b) { m[(row * 5) + 0] = r; m[(row * 5) + 1] = g; m[(row * 5) + 2] = b; };
        const float v = value;
        if (name == "opacity")
        {
            m[18] = v;
        }
        else if (name == "brightness")
        {
            m[0] = m[6] = m[12] = v;
        }
        else if (name == "contrast")
        {
            m[0] = m[6] = m[12] = v;
            m[4] = m[9] = m[14] = 0.5f - (0.5f * v);
        }
        else if (name == "invert")
        {
            const float s = 1.f - (2.f * v);
            m[0] = m[6] = m[12] = s;
            m[4] = m[9] = m[14] = v;
        }
        else if (name == "grayscale")
        {
            const float a = 1.f - v;
            rgb(0, 0.2126f + (0.7874f * a), 0.7152f - (0.7152f * a), 0.0722f - (0.0722f * a));
            rgb(1, 0.2126f - (0.2126f * a), 0.7152f + (0.2848f * a), 0.0722f - (0.0722f * a));
            rgb(2, 0.2126f - (0.2126f * a), 0.7152f - (0.7152f * a), 0.0722f + (0.9278f * a));
        }
        else if (name == "sepia")
        {
            const float a = 1.f - v;
            rgb(0, 0.393f + (0.607f * a), 0.769f - (0.769f * a), 0.189f - (0.189f * a));
            rgb(1, 0.349f - (0.349f * a), 0.686f + (0.314f * a), 0.168f - (0.168f * a));
            rgb(2, 0.272f - (0.272f * a), 0.534f - (0.534f * a), 0.131f + (0.869f * a));
        }
        else if (name == "saturate")
        {
            rgb(0, 0.213f + (0.787f * v), 0.715f - (0.715f * v), 0.072f - (0.072f * v));
            rgb(1, 0.213f - (0.213f * v), 0.715f + (0.285f * v), 0.072f - (0.072f * v));
            rgb(2, 0.213f - (0.213f * v), 0.715f - (0.715f * v), 0.072f + (0.928f * v));
        }
        else if (name == "hue-rotate")
        {
            const float c = std::cos(v), s = std::sin(v);
            rgb(0, 0.213f + (c * 0.787f) - (s * 0.213f), 0.715f - (c * 0.715f) - (s * 0.715f), 0.072f - (c * 0.072f) + (s * 0.928f));
            rgb(1, 0.213f - (c * 0.213f) + (s * 0.143f), 0.715f + (c * 0.285f) + (s * 0.140f), 0.072f - (c * 0.072f) - (s * 0.283f));
            rgb(2, 0.213f - (c * 0.213f) - (s * 0.787f), 0.715f - (c * 0.715f) + (s * 0.715f), 0.072f + (c * 0.928f) + (s * 0.072f));
        }
        else
        {
            return false;
        }

        return true;
    }

    template <typename T>
    T ParameterOr(const Rml::Dictionary& parameters, const char* key, T fallback)
    {
        if (const Rml::Variant* variant = Rml::GetIf(parameters, key))
        {
            T value = fallback;
            if (variant->GetInto(value))
                return value;
        }
        return fallback;
    }

    Rml::CompiledFilterHandle HostRenderInterface::CompileFilter(const Rml::String& name, const Rml::Dictionary& parameters)
    {
        if (g_host.compile_filter == nullptr)
            return 0;
        ArFilterDesc desc = {};
        if (name == "blur")
        {
            desc.kind = AR_FILTER_BLUR;
            desc.sigma = ParameterOr<float>(parameters, "sigma", 0.f);
        }
        else if (name == "drop-shadow")
        {
            desc.kind = AR_FILTER_DROP_SHADOW;
            desc.sigma = ParameterOr<float>(parameters, "sigma", 0.f);
            Rml::Vector2f offset = ParameterOr<Rml::Vector2f>(parameters, "offset", Rml::Vector2f(0.f, 0.f));
            desc.offsetX = offset.x;
            desc.offsetY = offset.y;
            Rml::Colourb color = ParameterOr<Rml::Colourb>(parameters, "color", Rml::Colourb(0, 0, 0, 255));
            desc.color[0] = color.red;
            desc.color[1] = color.green;
            desc.color[2] = color.blue;
            desc.color[3] = color.alpha;
        }
        else if (ColorMatrixFor(name, ParameterOr<float>(parameters, "value", 1.f), desc.matrix))
        {
            desc.kind = AR_FILTER_COLOR_MATRIX;
        }
        else
        {
            return 0;
        }
        return (Rml::CompiledFilterHandle)g_host.compile_filter(g_host.user, &desc);
    }

    Rml::CompiledShaderHandle HostRenderInterface::CompileShader(const Rml::String& name, const Rml::Dictionary& parameters)
    {
        if (g_host.compile_shader == nullptr)
            return 0;
        ArShaderDesc desc = {};
        if (name == "linear-gradient")
        {
            desc.kind = AR_SHADER_LINEAR_GRADIENT;
            Rml::Vector2f p0 = ParameterOr<Rml::Vector2f>(parameters, "p0", Rml::Vector2f(0.f, 0.f));
            Rml::Vector2f p1 = ParameterOr<Rml::Vector2f>(parameters, "p1", Rml::Vector2f(0.f, 0.f));
            desc.p0x = p0.x; desc.p0y = p0.y; desc.p1x = p1.x; desc.p1y = p1.y;
            desc.length = ParameterOr<float>(parameters, "length", 1.f);
        }
        else if (name == "radial-gradient")
        {
            desc.kind = AR_SHADER_RADIAL_GRADIENT;
            Rml::Vector2f center = ParameterOr<Rml::Vector2f>(parameters, "center", Rml::Vector2f(0.f, 0.f));
            Rml::Vector2f radius = ParameterOr<Rml::Vector2f>(parameters, "radius", Rml::Vector2f(1.f, 1.f));
            desc.centerX = center.x; desc.centerY = center.y; desc.radiusX = radius.x; desc.radiusY = radius.y;
        }
        else if (name == "conic-gradient")
        {
            desc.kind = AR_SHADER_CONIC_GRADIENT;
            Rml::Vector2f center = ParameterOr<Rml::Vector2f>(parameters, "center", Rml::Vector2f(0.f, 0.f));
            desc.centerX = center.x; desc.centerY = center.y;
            desc.angle = ParameterOr<float>(parameters, "angle", 0.f);
        }
        else
        {
            return 0;
        }
        desc.repeating = ParameterOr<bool>(parameters, "repeating", false) ? 1 : 0;

        std::vector<ArColorStop> stops;
        if (const Rml::Variant* variant = Rml::GetIf(parameters, "color_stop_list"))
        {
            if (variant->GetType() == Rml::Variant::COLORSTOPLIST)
            {
                const Rml::ColorStopList list = variant->Get<Rml::ColorStopList>();
                for (const Rml::ColorStop& stop : list)
                    stops.push_back(ArColorStop{ stop.color.red, stop.color.green, stop.color.blue, stop.color.alpha, stop.position.number });
            }
        }
        if (stops.empty())
            return 0;
        desc.stopCount = (int32_t)stops.size();
        desc.stops = stops.data();
        return (Rml::CompiledShaderHandle)g_host.compile_shader(g_host.user, &desc);
    }

    class HostSystemInterface final : public Rml::SystemInterface
    {
    public:
        double GetElapsedTime() override
        {
            if (g_host.get_elapsed_time != nullptr)
                return g_host.get_elapsed_time(g_host.user);
            static const auto start = std::chrono::steady_clock::now();
            return std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
        }

        bool LogMessage(Rml::Log::Type type, const Rml::String& message) override
        {
            if (g_host.log != nullptr)
                g_host.log(g_host.user, (int32_t)type, message.c_str());
            return true;
        }

        void SetMouseCursor(const Rml::String& cursorName) override
        {
            if (g_host.set_mouse_cursor != nullptr)
                g_host.set_mouse_cursor(g_host.user, cursorName.c_str());
        }

        void SetClipboardText(const Rml::String& text) override
        {
            if (g_host.set_clipboard_text != nullptr)
                g_host.set_clipboard_text(g_host.user, text.c_str());
        }

        void GetClipboardText(Rml::String& text) override
        {
            if (g_host.get_clipboard_text == nullptr)
                return;
            std::vector<uint8_t> bytes;
            Sink sink{ &bytes };
            g_host.get_clipboard_text(g_host.user, &sink);
            text.assign(reinterpret_cast<const char*>(bytes.data()), bytes.size());
        }
    };

    // A file is read whole by the host and served from memory: RmlUi reads, seeks and measures it.
    class HostFileInterface final : public Rml::FileInterface
    {
        struct File
        {
            std::vector<uint8_t> bytes;
            size_t position = 0;
        };

    public:
        Rml::FileHandle Open(const Rml::String& path) override
        {
            if (g_host.read_file == nullptr)
                return 0;
            auto file = std::make_unique<File>();
            Sink sink{ &file->bytes };
            if (g_host.read_file(g_host.user, path.c_str(), &sink) == 0)
                return 0;
            return reinterpret_cast<Rml::FileHandle>(file.release());
        }

        void Close(Rml::FileHandle file) override { delete reinterpret_cast<File*>(file); }

        size_t Read(void* buffer, size_t size, Rml::FileHandle handle) override
        {
            File* file = reinterpret_cast<File*>(handle);
            size_t count = std::min(size, file->bytes.size() - file->position);
            if (count > 0)
                std::memcpy(buffer, file->bytes.data() + file->position, count);
            file->position += count;
            return count;
        }

        bool Seek(Rml::FileHandle handle, long offset, int origin) override
        {
            File* file = reinterpret_cast<File*>(handle);
            long base = origin == SEEK_CUR ? (long)file->position : origin == SEEK_END ? (long)file->bytes.size() : 0;
            long target = base + offset;
            if (target < 0 || (size_t)target > file->bytes.size())
                return false;
            file->position = (size_t)target;
            return true;
        }

        size_t Tell(Rml::FileHandle handle) override { return reinterpret_cast<File*>(handle)->position; }

        size_t Length(Rml::FileHandle handle) override { return reinterpret_cast<File*>(handle)->bytes.size(); }
    };

    HostRenderInterface g_render;
    HostSystemInterface g_system;
    HostFileInterface g_files;

    // Fonts are read from memory that has to stay until after Rml::Shutdown.
    std::vector<std::unique_ptr<std::vector<uint8_t>>> g_fonts;

    // ---- Element handles -------------------------------------------------------------------------------------------------------------

    // A slot watches an element (an observer pointer becomes null when the element is destroyed) and owns it while no tree does. A handle is the slot's index plus one in
    // the low half and its generation in the high half, so a released slot that is used again does not answer to the old handle.
    struct Slot
    {
        Rml::ObserverPtr<Rml::Element> observer;
        Rml::ElementPtr owned;
        uint32_t generation = 1;
        bool used = false;
    };

    std::vector<Slot> g_slots;
    std::vector<uint32_t> g_freeSlots;
    Rml::ObserverPtr<Rml::Element> g_lastSiblingParent;
    int g_lastSiblingIndex = -1;

    ArElement Allocate(Rml::Element* element, Rml::ElementPtr owned = nullptr)
    {
        if (element == nullptr || IsContextRoot(element))
            return 0;
        uint32_t index;
        if (!g_freeSlots.empty())
        {
            index = g_freeSlots.back();
            g_freeSlots.pop_back();
        }
        else
        {
            index = (uint32_t)g_slots.size();
            g_slots.emplace_back();
        }
        Slot& slot = g_slots[index];
        slot.observer = element->GetObserverPtr();
        slot.owned = std::move(owned);
        slot.used = true;
        return ((uint64_t)slot.generation << 32) | (uint64_t)(index + 1);
    }

    Slot* SlotOf(ArElement handle)
    {
        uint32_t index = (uint32_t)(handle & 0xFFFFFFFFu);
        if (index == 0 || index > g_slots.size())
            return nullptr;
        Slot& slot = g_slots[index - 1];
        return slot.used && slot.generation == (uint32_t)(handle >> 32) ? &slot : nullptr;
    }

    Rml::Element* Get(ArElement handle)
    {
        Slot* slot = SlotOf(handle);
        return slot != nullptr ? slot->observer.get() : nullptr;
    }

    void FreeSlot(Slot& slot)
    {
        uint32_t index = (uint32_t)(&slot - g_slots.data());
        Rml::ElementPtr owned = std::move(slot.owned);
        slot.observer.reset();
        slot.used = false;
        slot.generation++;
        if (slot.generation == 0)
            slot.generation = 1;
        g_freeSlots.push_back(index);
        // Last: destroying a document runs a script, and then g_slots may have grown.
        owned.reset();
    }

    void FreeAllSlots()
    {
        std::vector<Slot> slots = std::move(g_slots);
        g_slots.clear();
        g_freeSlots.clear();
    }

    int32_t CopyOut(const Rml::String& text, char* buffer, int32_t capacity)
    {
        if (buffer != nullptr && capacity > 0)
        {
            size_t count = std::min(text.size(), (size_t)(capacity - 1));
            std::memcpy(buffer, text.data(), count);
            buffer[count] = 0;
        }
        return (int32_t)text.size();
    }

    // ---- Events ----------------------------------------------------------------------------------------------------------------------

    struct Listener;
    std::unordered_map<uint64_t, std::unique_ptr<Listener>> g_listeners;
    uint64_t g_nextToken = 1;

    struct Listener final : public Rml::EventListener
    {
        uint64_t token;
        Rml::String type;
        bool capture;
        Rml::ObserverPtr<Rml::Element> element;
        // The code of an on* attribute that the host has not compiled yet (see ArEventListenerInstancer).
        Rml::String pendingCode;
        uint32_t pendingWriter = 0;
        bool pending = false;

        void ProcessEvent(Rml::Event& event) override;

        // The element let go of us (it was destroyed, or we were removed): this is the one place a listener dies.
        void OnDetach(Rml::Element*) override
        {
            const uint64_t id = token;
            if (weft::IsScriptOnStack())
                weft::AfterScripts([id] { g_listeners.erase(id); });
            else
                g_listeners.erase(id);
        }
    };

    uint64_t DocumentId(Rml::ElementDocument* document) { return (uint64_t)(uintptr_t)document; }

    void Listener::ProcessEvent(Rml::Event& event)
    {
        if (weft::IsReadingHtml())
            return;
        const uint64_t listenerToken = token;
        ScriptCall call;
        if (pending)
        {
            // The attribute is set while the element is being parsed, before it is in the document: the host compiles the code now, with the document it is in.
            pending = false;
            Rml::Element* current = event.GetCurrentElement();
            Rml::ElementDocument* document = current != nullptr ? current->GetOwnerDocument() : nullptr;
            if (document == nullptr || g_host.compile_inline_handler == nullptr
                || g_host.compile_inline_handler(g_host.user, DocumentId(document), Allocate(document), listenerToken, pendingCode.c_str(), pendingWriter) == 0)
                return;
        }
        if (g_host.on_event == nullptr)
            return;
        ArEvent wrapper{ &event };
        g_host.on_event(g_host.user, listenerToken, &wrapper);
    }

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

namespace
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
        if (auto* mine = dynamic_cast<ArDocument*>(&document))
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
        Rml::SetSystemInterface(&g_system);
        Rml::SetRenderInterface(&g_render);
        Rml::SetFileInterface(&g_files);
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

    // ---- Elements ----

    WEFT_RMLUI_API void ar_element_release(ArElement element)
    {
        if (Slot* slot = SlotOf(element))
            FreeSlot(*slot);
    }

    WEFT_RMLUI_API uint32_t ar_element_writer(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? e->writers.code : 0;
    }

    WEFT_RMLUI_API bool ar_element_is_alive(ArElement element) { return Get(element) != nullptr; }

    WEFT_RMLUI_API uint64_t ar_element_identity(ArElement element) { return (uint64_t)(uintptr_t)Get(element); }

    WEFT_RMLUI_API bool ar_element_append_child(ArElement parent, ArElement child)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        if (parentElement == nullptr || weft::IsText(parentElement) || childSlot == nullptr)
            return false;
        if (weft::DepthOf(parentElement) + weft::HeightOf(childSlot->owned.get()) > weft::kMaxDomTreeDepth || !CanAdopt(parentElement, *childSlot))
            return false;
        parentElement->AppendChild(std::move(childSlot->owned));
        return true;
    }

    WEFT_RMLUI_API bool ar_element_insert_before(ArElement parent, ArElement child, ArElement before)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        if (parentElement == nullptr || weft::IsText(parentElement) || childSlot == nullptr)
            return false;
        if (weft::DepthOf(parentElement) + weft::HeightOf(childSlot->owned.get()) > weft::kMaxDomTreeDepth || !CanAdopt(parentElement, *childSlot))
            return false;
        if (parentElement == nullptr || childSlot == nullptr || !CanAdopt(parentElement, *childSlot))
            return false;
        Rml::Element* anchor = before != 0 ? Get(before) : nullptr;
        if (before != 0 && (anchor == nullptr || anchor->GetParentNode() != parentElement))
            return false;
        if (anchor == nullptr)
            parentElement->AppendChild(std::move(childSlot->owned));
        else
            parentElement->InsertBefore(std::move(childSlot->owned), anchor);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_remove_child(ArElement parent, ArElement child)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        Rml::Element* childElement = childSlot != nullptr ? childSlot->observer.get() : nullptr;
        Rml::Element* container = parentElement != nullptr ? weft::Container(parentElement) : nullptr;
        if (container == nullptr || childElement == nullptr || childElement->GetParentNode() != container || IsPartOfControl(childElement))
            return false;
        Rml::ElementPtr taken = container->RemoveChild(childElement);
        if (!taken)
            return false;
        // The handlers of the events that this sent may have taken or freed slots: find the child's again. Without one, the element goes now.
        if (childSlot = SlotOf(child); childSlot != nullptr)
            childSlot->owned = std::move(taken);
        return childSlot != nullptr;
    }

    WEFT_RMLUI_API bool ar_element_move_child(ArElement parent, ArElement child, ArElement before)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        Rml::Element* childElement = childSlot != nullptr ? childSlot->observer.get() : nullptr;
        if (parentElement == nullptr || childElement == nullptr)
            return false;
        if (weft::IsText(parentElement) || !CanChangeChildren(weft::Container(parentElement)))
            return false;
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(childElement) != nullptr || childElement->Contains(parentElement) || IsPartOfControl(childElement))
            return false;
        Rml::Element* container = weft::Container(parentElement);
        Rml::Element* anchor = before != 0 ? Get(before) : nullptr;
        if (before != 0 && (anchor == nullptr || anchor->GetParentNode() != container))
            return false;
        if (weft::DepthOf(container) + weft::HeightOf(childElement) > weft::kMaxDomTreeDepth)
            return false;
        if (childElement == anchor)
            return true;

        Rml::ObserverPtr<Rml::Element> parentObs = parentElement->GetObserverPtr();
        Rml::ObserverPtr<Rml::Element> anchorObs = anchor != nullptr ? anchor->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
        Rml::ElementPtr taken;
        if (Rml::Element* old = childElement->GetParentNode())
            taken = old->RemoveChild(childElement);
        else
            taken = std::move(childSlot->owned);
        if (!taken)
            return false;

        parentElement = parentObs.get();
        if (parentElement == nullptr || taken->Contains(parentElement) || weft::DepthOf(weft::Container(parentElement)) + weft::HeightOf(taken.get()) > weft::kMaxDomTreeDepth)
        {
            if (Slot* liveSlot = SlotOf(child); liveSlot != nullptr)
                liveSlot->owned = std::move(taken);
            return false;
        }

        container = weft::Container(parentElement);
        Rml::Element* liveAnchor = anchorObs.get();
        if (liveAnchor != nullptr && liveAnchor->GetParentNode() == container)
            container->InsertBefore(std::move(taken), liveAnchor);
        else
            container->AppendChild(std::move(taken));
        return true;
    }

    WEFT_RMLUI_API bool ar_element_replace_child(ArElement parent, ArElement newChild, ArElement oldChild)
    {
        Rml::Element* parentElement = Get(parent);
        Rml::Element* oldElement = Get(oldChild);
        Rml::Element* newElement = Get(newChild);
        if (parentElement == nullptr || oldElement == nullptr || newElement == nullptr)
            return false;
        Rml::Element* container = weft::Container(parentElement);
        if (oldElement->GetParentNode() != container || IsPartOfControl(oldElement))
            return false;
        if (newElement == oldElement)
            return true;
        if (!ar_element_move_child(parent, newChild, oldChild))
            return false;
        parentElement = Get(parent);
        oldElement = Get(oldChild);
        if (parentElement != nullptr && oldElement != nullptr && oldElement->GetParentNode() == weft::Container(parentElement))
            return ar_element_remove_child(parent, oldChild);
        return true;
    }

    static Rml::ElementPtr CloneElementTree(Rml::ElementDocument* doc, Rml::Element* src, bool deep, size_t depth, uint32_t caller, size_t& remaining)
    {
        if (doc == nullptr || src == nullptr || depth > weft::kMaxDomTreeDepth || remaining == 0)
            return nullptr;
        remaining--;
        uint32_t outCode = weft::BothWriters(src->writers.code, caller);
        uint32_t outFiles = weft::BothWriters(src->writers.files, caller);
        if (auto* text = rmlui_dynamic_cast<Rml::ElementText*>(src))
        {
            weft::WriterScope scope(weft::BothWriters(outCode, outFiles));
            Rml::ElementPtr made = doc->CreateTextNode("");
            if (auto* t = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
                t->SetText(text->GetText());
            if (made)
            {
                made->writers.code = outCode;
                made->writers.files = outFiles;
            }
            return made;
        }
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(src) != nullptr)
            return nullptr;

        Rml::ElementPtr made;
        {
            weft::WriterScope scope(weft::BothWriters(outCode, outFiles));
            made = doc->CreateElement(src->GetTagName());
            if (!made)
                return nullptr;
            Rml::Element* dst = made.get();
            dst->writers.code = outCode;
            dst->writers.files = outFiles;
            for (const auto& [name, value] : src->GetAttributes())
            {
                if (name == "style")
                    continue;
                Rml::String str = value.Get<Rml::String>();
                if (name == "id")
                    dst->SetId(str);
                else if (name == "class")
                    dst->SetClassNames(str);
                else
                    dst->SetAttribute(name, str);
            }
            for (const auto& [id, prop] : src->GetLocalStyleProperties())
                dst->SetProperty(id, prop);
            if (rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(src) == nullptr)
                if (auto* srcControl = rmlui_dynamic_cast<Rml::ElementFormControl*>(src))
                    if (auto* dstControl = rmlui_dynamic_cast<Rml::ElementFormControl*>(dst))
                        dstControl->SetValue(srcControl->GetValue());
        }

        if (!deep)
            return made;
        Rml::Element* srcContainer = weft::Container(src);
        Rml::Element* dstContainer = weft::Container(made.get());
        for (int i = 0; i < srcContainer->GetNumChildren(); i++)
        {
            Rml::Element* child = srcContainer->GetChild(i);
            if (IsPartOfControl(child))
                continue;
            Rml::ElementPtr childCopy = CloneElementTree(doc, child, true, depth + 1, caller, remaining);
            if (!childCopy)
                return nullptr;
            dstContainer->AppendChild(std::move(childCopy));
        }

        if (auto* srcSelect = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(src))
            if (auto* dstSelect = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(made.get()))
            {
                weft::WriterScope scope(weft::BothWriters(outCode, outFiles));
                dstSelect->SetValue(srcSelect->GetValue());
            }
        return made;
    }

    WEFT_RMLUI_API ArElement ar_element_clone(ArElement element, bool deep)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
            return 0;
        Rml::ElementDocument* doc = e->GetOwnerDocument();
        if (doc == nullptr)
            return 0;
        size_t remaining = weft::kMaxDomNodes;
        Rml::ElementPtr copy = CloneElementTree(doc, e, deep, 1, weft::CurrentWriter(), remaining);
        Rml::Element* raw = copy.get();
        return raw != nullptr ? Allocate(raw, std::move(copy)) : 0;
    }

    WEFT_RMLUI_API void ar_element_destroy(ArElement handle)
    {
        Slot* slot = SlotOf(handle);
        Rml::Element* element = slot != nullptr ? slot->observer.get() : nullptr;
        if (element == nullptr)
            return;
        if (slot->owned)
        {
            Rml::ElementPtr owned = std::move(slot->owned);
            return;
        }
        Rml::Element* parent = element->GetParentNode();
        if (parent == nullptr || IsPartOfControl(element))
            return;
        // A document is closed: its context has pointers into it, and clears them then.
        if (Rml::ElementDocument* document = IsContextRoot(parent) ? rmlui_dynamic_cast<Rml::ElementDocument*>(element) : nullptr)
            document->GetContext()->UnloadDocument(document);
        else
            parent->RemoveChild(element);
    }

    WEFT_RMLUI_API ArElement ar_element_parent(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? Allocate(e->GetParentNode()) : 0;
    }

    WEFT_RMLUI_API ArElement ar_element_relative(ArElement element, int32_t which)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return 0;
        if (which == 0)
        {
            if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
                return 0;
            Rml::Element* parent = weft::ParentOf(e);
            return parent == nullptr || weft::IsText(parent) ? 0 : Allocate(parent);
        }
        if (which == 1 || which == 2)
        {
            Rml::Element* container = weft::Container(e);
            int count = container->GetNumChildren();
            int start = which == 1 ? 0 : count - 1;
            int step = which == 1 ? 1 : -1;
            for (int i = start; i >= 0 && i < count; i += step)
            {
                Rml::Element* child = container->GetChild(i);
                if (!weft::IsText(child))
                {
                    g_lastSiblingParent = container->GetObserverPtr();
                    g_lastSiblingIndex = i;
                    return Allocate(child);
                }
            }
            return 0;
        }
        if (which == 3 || which == 4)
        {
            Rml::Element* parent = e->GetParentNode();
            if (parent == nullptr || IsPartOfControl(e) || rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
                return 0;
            int count = parent->GetNumChildren();
            int index = -1;
            if (g_lastSiblingParent.get() == parent)
            {
                if (g_lastSiblingIndex >= 0 && g_lastSiblingIndex < count && parent->GetChild(g_lastSiblingIndex) == e)
                    index = g_lastSiblingIndex;
                else if (g_lastSiblingIndex + 1 >= 0 && g_lastSiblingIndex + 1 < count && parent->GetChild(g_lastSiblingIndex + 1) == e)
                    index = g_lastSiblingIndex + 1;
                else if (g_lastSiblingIndex - 1 >= 0 && g_lastSiblingIndex - 1 < count && parent->GetChild(g_lastSiblingIndex - 1) == e)
                    index = g_lastSiblingIndex - 1;
            }
            if (index < 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (parent->GetChild(i) == e)
                    {
                        index = i;
                        break;
                    }
                }
            }
            if (index < 0)
                return 0;
            int step = which == 3 ? 1 : -1;
            for (int i = index + step; i >= 0 && i < count; i += step)
            {
                Rml::Element* sibling = parent->GetChild(i);
                if (!weft::IsText(sibling))
                {
                    g_lastSiblingParent = parent->GetObserverPtr();
                    g_lastSiblingIndex = i;
                    return Allocate(sibling);
                }
            }
            return 0;
        }
        return 0;
    }

    // Children by number: elements and texts, not the blanks between them (a page's own script sees those, as in a browser).
    static bool IsBlankText(Rml::Element* child)
    {
        auto* text = rmlui_dynamic_cast<Rml::ElementText*>(child);
        return text != nullptr && text->GetText().find_first_not_of(" \t\r\n\f") == Rml::String::npos;
    }

    WEFT_RMLUI_API int32_t ar_element_child_count(ArElement element)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        int32_t count = 0;
        for (int i = 0; i < e->GetNumChildren(); i++)
            count += IsBlankText(e->GetChild(i)) ? 0 : 1;
        return count;
    }

    WEFT_RMLUI_API ArElement ar_element_child(ArElement element, int32_t index)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || index < 0)
            return 0;
        for (int i = 0; i < e->GetNumChildren(); i++)
        {
            if (!IsBlankText(e->GetChild(i)) && index-- == 0)
                return Allocate(e->GetChild(i));
        }
        return 0;
    }

    WEFT_RMLUI_API int32_t ar_element_children(ArElement element, ArElement* handles, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        Rml::Element* container = weft::Container(e);
        int32_t count = 0;
        int32_t written = 0;
        for (int i = 0; i < container->GetNumChildren(); i++)
        {
            Rml::Element* child = container->GetChild(i);
            if (weft::IsText(child))
                continue;
            if (handles != nullptr && written < capacity)
                handles[written++] = Allocate(child);
            count++;
        }
        return count;
    }

    WEFT_RMLUI_API ArElement ar_element_by_id(ArElement root, const char* id)
    {
        Rml::Element* e = Get(root);
        return e != nullptr && id != nullptr && id[0] != 0 ? Allocate(weft::FindById(e, id)) : 0;
    }

    WEFT_RMLUI_API ArElement ar_element_query_selector(ArElement element, const char* selector)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return 0;
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr && e->Matches(selector))
            return Allocate(e);
        return Allocate(e->QuerySelector(selector));
    }

    WEFT_RMLUI_API int32_t ar_element_query_selector_all(ArElement element, const char* selector, ArElement* handles, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return -1;
        Rml::ElementList list;
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr && e->Matches(selector))
            list.push_back(e);
        e->QuerySelectorAll(list, selector);
        int32_t count = 0;
        int32_t written = 0;
        for (Rml::Element* match : list)
        {
            if (IsPartOfControl(match))
                continue;
            if (count >= (int32_t)weft::kMaxDomNodes)
                break;
            if (handles != nullptr && written < capacity)
                handles[written++] = Allocate(match);
            count++;
        }
        return count;
    }

    WEFT_RMLUI_API bool ar_element_matches(ArElement element, const char* selector)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return false;
        return e->Matches(selector);
    }

    WEFT_RMLUI_API ArElement ar_element_closest(ArElement element, const char* selector)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return 0;
        for (Rml::Element* cur = e; cur != nullptr && !IsContextRoot(cur); cur = weft::ParentOf(cur))
            if (cur->Matches(selector))
                return Allocate(cur);
        return 0;
    }

    WEFT_RMLUI_API bool ar_element_contains(ArElement outer, ArElement inner)
    {
        Rml::Element* o = Get(outer);
        Rml::Element* i = Get(inner);
        return o != nullptr && i != nullptr && o->Contains(i);
    }

    WEFT_RMLUI_API int32_t ar_element_tag(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetTagName(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API int32_t ar_element_get_id(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetId(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_id(ArElement element, const char* id)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || id == nullptr)
            return false;
        e->SetId(id);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_class_names(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetClassNames(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_class_names(ArElement element, const char* classNames)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || classNames == nullptr)
            return false;
        e->SetClassNames(classNames);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_has_class(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && name != nullptr && e->IsClassSet(name);
    }

    WEFT_RMLUI_API bool ar_element_set_class(ArElement element, const char* name, bool on)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr || name[0] == 0)
            return false;
        e->SetClass(name, on);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_attribute(ArElement element, const char* name, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return -1;
        Rml::Variant* value = e->GetAttribute(weft::Lower(name));
        return value != nullptr ? CopyOut(value->Get<Rml::String>(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_attribute(ArElement element, const char* name, const char* value)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr || value == nullptr)
            return false;
        weft::SetAttributeOf(e, weft::Lower(name), value);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_remove_attribute(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return false;
        e->RemoveAttribute(weft::Lower(name));
        return true;
    }

    WEFT_RMLUI_API bool ar_element_has_attribute(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && name != nullptr && e->GetAttribute(weft::Lower(name)) != nullptr;
    }

    WEFT_RMLUI_API int32_t ar_element_get_value(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        if (auto* control = rmlui_dynamic_cast<Rml::ElementFormControl*>(e))
            return CopyOut(control->GetValue(), buffer, capacity);
        if (e->GetTagName() == "option" && !e->HasAttribute("value"))
        {
            std::string text;
            weft::AppendText(e, text, weft::kMaxDomText);
            return CopyOut(text, buffer, capacity);
        }
        return CopyOut(e->GetAttribute<Rml::String>("value", ""), buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_set_value(ArElement element, const char* value)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || value == nullptr || std::strlen(value) > weft::kMaxDomText)
            return false;
        if (auto* control = rmlui_dynamic_cast<Rml::ElementFormControl*>(e))
        {
            if (control->GetValue() != value)
                control->SetValue(value);
        }
        else
            weft::SetAttributeOf(e, "value", value);
        return true;
    }

    static std::string NormalizeStyleName(const char* name)
    {
        std::string raw(name);
        if (raw.compare(0, 2, "--") == 0)
            return raw;
        bool hasDash = false;
        bool hasLower = false;
        for (char c : raw)
        {
            hasDash |= (c == '-');
            hasLower |= (c >= 'a' && c <= 'z');
        }
        return hasDash || !hasLower ? weft::Lower(std::move(raw)) : weft::CssName(raw);
    }

    WEFT_RMLUI_API bool ar_element_set_property(ArElement element, const char* name, const char* value)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr || value == nullptr)
            return false;
        // CSS property names are ASCII case-insensitive, including the names that may load files.
        std::string property = NormalizeStyleName(name);
        if (property == "background" || property == "background-image" || property == "decorator" || property == "mask-image" || property == "fill-image" || property.compare(0, 2, "--") == 0)
            e->writers.TouchFiles();
        return e->SetProperty(property, value);
    }

    WEFT_RMLUI_API int32_t ar_element_get_property(ArElement element, const char* name, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return -1;
        const Rml::Property* property = e->GetLocalProperty(NormalizeStyleName(name));
        return CopyOut(property != nullptr ? property->ToString() : Rml::String(), buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_remove_property(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return false;
        e->RemoveProperty(NormalizeStyleName(name));
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_css_text(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        std::string text;
        for (const auto& [id, property] : e->GetLocalStyleProperties())
            text += Rml::StyleSheetSpecification::GetPropertyName(id) + ": " + property.ToString() + "; ";
        return CopyOut(text, buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_set_css_text(ArElement element, const char* css)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || css == nullptr || std::strlen(css) > weft::kMaxDomText)
            return false;
        std::vector<Rml::PropertyId> set;
        for (const auto& [id, property] : e->GetLocalStyleProperties())
            set.push_back(id);
        for (Rml::PropertyId id : set)
            e->RemoveProperty(id);
        e->RemoveAttribute("style");
        if (css[0] != 0)
            weft::SetAttributeOf(e, "style", css);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_inner_html(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetInnerRML(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_inner_html(ArElement element, const char* html)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || html == nullptr || !CanChangeChildren(e))
            return false;
        e->SetInnerRML(html);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_text_content(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        std::string all;
        weft::AppendText(e, all, weft::kMaxDomText);
        return CopyOut(all, buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_set_text_content(ArElement element, const char* text)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || text == nullptr || std::strlen(text) > weft::kMaxDomText)
            return false;
        if (auto* node = rmlui_dynamic_cast<Rml::ElementText*>(e))
        {
            node->SetText(text);
            return true;
        }
        if (!CanChangeChildren(e))
            return false;
        Rml::ObserverPtr<Rml::Element> obs = e->GetObserverPtr();
        Rml::Element* container = weft::Container(e);
        while (obs.get() == e && container->GetNumChildren() > 0)
        {
            if (!container->RemoveChild(container->GetChild(container->GetNumChildren() - 1)))
                break;
        }
        if (obs.get() != e)
            return false;
        if (text[0] != 0)
        {
            Rml::ElementDocument* doc = e->GetOwnerDocument();
            if (doc == nullptr)
                return false;
            Rml::ElementPtr made = doc->CreateTextNode("");
            if (auto* added = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
            {
                added->SetText(text);
                weft::Container(e)->AppendChild(std::move(made));
            }
        }
        return true;
    }

    WEFT_RMLUI_API bool ar_text_set(ArElement text, const char* value)
    {
        Rml::Element* e = Get(text);
        auto* node = e != nullptr ? rmlui_dynamic_cast<Rml::ElementText*>(e) : nullptr;
        if (node == nullptr || value == nullptr)
            return false;
        node->SetText(value);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_text_get(ArElement text, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(text);
        auto* node = e != nullptr ? rmlui_dynamic_cast<Rml::ElementText*>(e) : nullptr;
        return node != nullptr ? CopyOut(node->GetText(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_pseudo_class(ArElement element, const char* name, bool on)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return false;
        e->SetPseudoClass(name, on);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_is_pseudo_class_set(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && name != nullptr && e->IsPseudoClassSet(name);
    }

    WEFT_RMLUI_API bool ar_element_focus(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && e->Focus();
    }

    WEFT_RMLUI_API void ar_element_blur(ArElement element)
    {
        if (Rml::Element* e = Get(element))
            e->Blur();
    }

    WEFT_RMLUI_API void ar_element_click(ArElement element)
    {
        if (Rml::Element* e = Get(element))
            e->Click();
    }

    static int g_dispatchDepth = 0;

    WEFT_RMLUI_API bool ar_element_dispatch_event(ArElement element, const char* type, bool bubbles, bool cancelable)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || type == nullptr || type[0] == 0 || std::strlen(type) > 64 || g_dispatchDepth >= weft::kMaxDomDispatchDepth)
            return false;
        struct DepthGuard
        {
            DepthGuard() { g_dispatchDepth++; }
            ~DepthGuard() { g_dispatchDepth--; }
        } guard;
        return e->DispatchEvent(type, Rml::Dictionary(), cancelable, bubbles);
    }

    WEFT_RMLUI_API void ar_element_scroll_into_view(ArElement element, bool alignWithTop)
    {
        if (Rml::Element* e = Get(element))
            e->ScrollIntoView(alignWithTop);
    }

    WEFT_RMLUI_API bool ar_element_get_rect(ArElement element, ArRect* rect)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || rect == nullptr)
            return false;
        Rml::Vector2f offset = e->GetAbsoluteOffset(Rml::BoxArea::Border);
        Rml::Vector2f size = e->GetBox().GetSize(Rml::BoxArea::Border);
        *rect = ArRect{ offset.x, offset.y, size.x, size.y };
        return true;
    }

    WEFT_RMLUI_API bool ar_element_is_visible(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && e->IsVisible(true);
    }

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
