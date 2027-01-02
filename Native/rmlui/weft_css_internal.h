#pragma once
#include "weft_css.h"
#include "weft_css_tokens.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <iterator>
#include <memory>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <utility>

#include <RmlUi/Core.h>
#include <RmlUi/Core/Decorator.h>
#include <RmlUi/Core/ElementUtilities.h>
#include <RmlUi/Core/FontEngineInterface.h>
#include <RmlUi/Core/Geometry.h>
#include <RmlUi/Core/MeshUtilities.h>
#include <RmlUi/Core/PropertyDefinition.h>
#include <RmlUi/Core/PropertySpecification.h>
#include <RmlUi/Core/RenderManager.h>
#include <RmlUi/Core/StyleSheetSpecification.h>

#include "Core/ElementStyle.h"
#include "weft_grid.h"
#include "weft_scripts.h"

namespace weft::css
{
    namespace detail
    {
        using Rml::Property;
        using Rml::PropertyDictionary;
        using Rml::PropertyId;
        using Rml::PropertySpecification;
        using Rml::ShorthandId;
        using Rml::Unit;

        // Style sheets come from mods: none of these is near what a person or a tool writes.
        constexpr size_t kMaxSheetBytes = 2 * 1024 * 1024;
        constexpr size_t kMaxDeclarationBytes = 64 * 1024; // of one declaration or one selector list
        constexpr int kMaxParentheses = 32;
        constexpr size_t kMaxSelectors = 8192; // of one sheet: RmlUi compares each with its siblings
        constexpr size_t kMaxImportedDeclarations = 256 * 1024; // of one sheet, each counted once for every selector that takes it
        constexpr size_t kMaxSelectorBytes = 1024;
        constexpr size_t kMaxCompounds = 32;    // of one selector: matching goes back and forth between them
        constexpr size_t kMaxAlternatives = 64; // of what :is() and :where() write out
        constexpr size_t kMaxQueries = 4;       // of one @media list: each takes a copy of the rules
        constexpr size_t kMaxListItems = 64;    // of a comma list: backgrounds, transitions
        constexpr int kMaxColourDepth = 8;
        constexpr size_t kMaxSubstitutions = 1024; // var() in the working out of one value
        constexpr size_t kMaxSubstitutedBytes = 64 * 1024;
        constexpr size_t kMaxWarningsPerSheet = 64; // of one file and one writer
        constexpr size_t kMaxWarnedSheets = 256;     // whose warnings are remembered
        constexpr size_t kMaxWarningBytes = 400;

        struct Current
        {
            std::string file;
            int line = 0;
            bool warned = false;
        };

        // ---- The properties RmlUi does not have ----

        struct Ids
        {
            PropertyId style[4]; // top, right, bottom, left
            PropertyId image, position, size, repeat;
            PropertyId transitionProperty, transitionDuration, transitionDelay, transitionTiming;
            PropertyId animationName, animationDuration, animationDelay, animationTiming, animationCount, animationDirection, animationPlay, animationFill;
            PropertyId rootFontSize;
        };

        extern Ids g_ids;
        Current& PlaceState();
        std::unordered_map<std::string, std::unordered_set<size_t>>& WarningsState();
        size_t& DeclarationsState();
        bool& SuppressMathWarnings();
        size_t& SubstitutionsState();
        int& SubstitutionDepthState();
        #define g_place (::weft::css::detail::PlaceState())
        #define g_warnings (::weft::css::detail::WarningsState())
        #define g_declarations (::weft::css::detail::DeclarationsState())
        #define g_suppress_math_warnings (::weft::css::detail::SuppressMathWarnings())
        #define g_substitutions (::weft::css::detail::SubstitutionsState())
        #define g_substitutionDepth (::weft::css::detail::SubstitutionDepthState())

        struct Rgba { double r = 0, g = 0, b = 0, a = 1; };
        struct Offset
        {
            float percent = 0;
            Rml::NumericValue length{0, Unit::PX};
        };

        struct Size
        {
            enum Mode { Sized, Cover, Contain } mode = Sized;
            bool automatic[2] = {true, true};
            Rml::NumericValue length[2];
            weft::calc::ExprPtr calc[2];
        };

        struct Declaration
        {
            const PropertySpecification& specification;
            PropertyDictionary out;
            std::vector<PropertyId> resets; // what it takes away from what was declared before it in the same block
        };

        struct LonghandSpec { PropertyId Ids::* field; const char* name; const char* initial; };

        constexpr LonghandSpec kLonghands[] = {
            {&Ids::image, "background-image", "none"},
            {&Ids::position, "background-position", "0% 0%"},
            {&Ids::size, "background-size", "auto"},
            {&Ids::repeat, "background-repeat", "repeat"},
            {&Ids::transitionProperty, "transition-property", "all"},
            {&Ids::transitionDuration, "transition-duration", "0s"},
            {&Ids::transitionDelay, "transition-delay", "0s"},
            {&Ids::transitionTiming, "transition-timing-function", "ease"},
            {&Ids::animationName, "animation-name", "none"},
            {&Ids::animationDuration, "animation-duration", "0s"},
            {&Ids::animationDelay, "animation-delay", "0s"},
            {&Ids::animationTiming, "animation-timing-function", "ease"},
            {&Ids::animationCount, "animation-iteration-count", "1"},
            {&Ids::animationDirection, "animation-direction", "normal"},
            {&Ids::animationPlay, "animation-play-state", "running"},
            {&Ids::animationFill, "animation-fill-mode", "none"},
        };


        enum BorderStyle { kAuto = 0, kNone = 1, kSolid = 2 };
        inline constexpr const char* kSides[4] = {"top", "right", "bottom", "left"};
        inline constexpr PropertyId kBorderWidths[4] = {PropertyId::BorderTopWidth, PropertyId::BorderRightWidth, PropertyId::BorderBottomWidth, PropertyId::BorderLeftWidth};
        inline constexpr PropertyId kBorderColours[4] = {PropertyId::BorderTopColor, PropertyId::BorderRightColor, PropertyId::BorderBottomColor, PropertyId::BorderLeftColor};

        // weft_css_lexer.cpp
        bool IsSpace(char c);
        bool IsDigit(char c);
        bool IsAlpha(char c);
        bool IsName(char c);
        char Lower(char c);
        std::string Lowered(std::string_view text);
        std::string_view Trim(std::string_view text);
        bool StartsWith(std::string_view text, std::string_view start);
        bool EndsWith(std::string_view text, std::string_view end);
        std::vector<std::string> Split(std::string_view text, char separator);
        std::string Escape(std::string_view text, size_t& at);
        std::string Unescaped(std::string_view text);
        std::string UnescapedNames(std::string_view text);
        bool ParseNumber(std::string_view text, double& number, std::string& unit);
        std::string Number(double value);
        std::string RunCleanerSheet(std::string_view text, const std::string& file, int startLine);
        std::string RunCleanerDeclarations(std::string_view text, const std::string& file);

        // weft_css_color.cpp
        bool Colour(std::string_view text, Rgba& colour, int depth = 0);
        bool IsColour(const std::string& text);
        void WarnMath(weft::calc::Status status, const std::string& value);
        size_t FindMath(const std::string& value, size_t from, std::string& name, size_t& inside);
        bool Time(const std::string& text, float& seconds);
        void CheckDelay(float seconds);
        Rml::Tween EaseTween();
        bool Easing(const std::string& text, Rml::Tween& tween);
        bool PropertyIds(const std::string& name, Rml::PropertyIdSet& ids);

        struct Border
        {
            bool hasStyle = false, hasWidth = false, hasColour = false;
            BorderStyle style = kAuto;
            std::string width, colour;
        };

        // weft_css_background.cpp
        bool Set(const PropertySpecification& specification, PropertyDictionary& into, PropertyId id, const std::string& value);
        void SetText(PropertyDictionary& into, PropertyId id, std::string text);
        void SetMarker(PropertyDictionary& into, PropertyId id, const char* marker);
        void SetStyle(PropertyDictionary& into, int side, BorderStyle style);
        bool IsStyleWord(const std::string& word, BorderStyle& style);
        std::string WidthWord(const std::string& word);
        bool ReadBorder(const PropertySpecification& specification, const std::string& value, Border& border);
        bool SetBorder(const PropertySpecification& specification, PropertyDictionary& into, int side, const Border& border);
        bool SetColour(const PropertySpecification& specification, PropertyDictionary& into, PropertyId id, const std::string& value);
        bool Box(const std::vector<std::string>& values, const std::function<bool(int, const std::string&)>& side);
        bool Background(const PropertySpecification& specification, PropertyDictionary& into, const std::string& value);
        bool Font(const PropertySpecification& specification, PropertyDictionary& into, const std::string& value);
        bool IsGradient(const std::string& layer);
        bool Address(const std::string& layer, std::string& address);
        bool IsImage(const std::string& layer);
        bool Length(const std::string& text, Rml::NumericValue& value);
        bool Position(const std::string& text, Offset& x, Offset& y);
        bool LengthOrCalc(const std::string& text, Rml::NumericValue& value, weft::calc::ExprPtr& calc);
        bool ReadSize(const std::string& text, Size& size);
        bool Repeat(const std::string& text, bool& x, bool& y);
        bool ValidList(const std::string& value, const std::function<bool(const std::string&)>& valid);
        std::string Joined(const std::vector<std::string>& items, const char* between);
        std::string Unquoted(const std::string& name);
        std::string Families(const std::string& value);
        std::vector<PropertyId> TransitionLonghands();
        std::vector<PropertyId> AnimationLonghands();
        const char* InitialText(PropertyId id);
        std::vector<PropertyId> ResetsOf(const std::string& name, const std::string& value);
        bool Declared(Declaration& d, const std::string& name, const std::string& value);
        Rml::DecoratorInstancer* GetBackgroundInstancer();
        void ResetBackgroundInstancer();
        void AddBackgroundLayer(Rml::DecoratorDeclarationList& declarations, const std::string& address, const std::string& size, const std::string& position, const std::string& repeat);

        // weft_css_selector.cpp
        Rml::TransitionList Transitions(const std::vector<Rml::Transition>& items);
        bool ComposeTransition(const Sources& sources, Property& result, std::string& key);
        bool ComposeAnimation(const Sources& sources, Property& result, std::string& key);
        bool ComposeDecorator(const Sources& sources, Property& result, std::string& key);
        struct Compound { char combinator = 0; std::string text; };
        std::vector<Compound> Compounds(const std::string& selector);
        void Pieces(const std::string& compound, std::string& type, std::vector<std::string>& pieces);
        long long Weigh(const std::string& selector, bool written, int depth = 0);
        Selector Rooted(const Selector& selector, long long browser);
        bool Expand(const Selector& selector, std::vector<Selector>& into, bool& failed);
    } // namespace detail
} // namespace weft::css
