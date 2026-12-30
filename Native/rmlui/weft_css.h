#pragma once

#include <cstdint>
#include <functional>
#include <string>
#include <vector>

#include <RmlUi/Core/Animation.h>
#include <RmlUi/Core/ComputedValues.h>
#include <RmlUi/Core/ID.h>
#include <RmlUi/Core/Property.h>
#include <RmlUi/Core/PropertyDictionary.h>
#include <RmlUi/Core/PropertyIdSet.h>
#include <RmlUi/Core/Types.h>

#include "weft_calc.h"

namespace Rml
{
    class Element;
    class PropertySpecification;
}

// CSS as browsers read it, in front of RmlUi's own style sheets. Our patches (patches/) call these; what RmlUi already understands stays its work.
namespace weft::css
{
    // ---- Style sheet text ----

    // What Clean writes for '{', '}', the end of a declaration and the '@' of an at-rule, so that RmlUi's parser never has to tell those from the same characters in a string.
    constexpr char kOpen = '\x01';
    constexpr char kClose = '\x02';
    constexpr char kEnd = '\x03';
    constexpr char kAt = '\x04';

    // The sheet without comments, damaged declarations and unknown at-rules, with media queries that RmlUi reads. Every line stays on its line.
    std::string Clean(const std::string& text, const std::string& file, int firstLine);

    // The same for the declarations of a style attribute.
    std::string CleanDeclarations(const std::string& text, const std::string& file);

    // Reads the declarations of one block of cleaned text, from `position` to past its end, and gives each to `declare`, which says whether it was understood.
    void ReadBlock(const std::string& text, size_t& position, int& line, const std::string& file, const std::function<bool(const std::string&, const std::string&)>& declare);

    // Where what is read from now on is, for the warnings about it; line 0 when there is none.
    class Place
    {
    public:
        Place(const std::string& file, int line);
        ~Place();
        Place(const Place&) = delete;
        Place& operator=(const Place&) = delete;

    private:
        std::string previousFile;
        int previousLine;
    };

    // Logs once for each place and message.
    void Warn(const std::string& message);

    // ---- Selectors ----

    struct Selector
    {
        std::string text; // what RmlUi reads
        int specificity;  // to add to what RmlUi computes for it
        bool root;        // html or :root alone: its font size is what rem counts in
    };

    // One selector of a rule as RmlUi can read it: html and :root are the body, :is() and :where() are written out.
    std::vector<Selector> ReadSelector(const std::string& selector);

    // The specificity that a browser gives a selector, in RmlUi's units; of a list, that of its most specific selector. What :not() adds.
    int Specificity(const std::string& selectors);

    // Whether a sheet may still add selectors and rules, with the declarations that they take each; past the limit the rest is left out.
    bool WithinRuleLimit(size_t selectors, size_t declarations);

    // The properties of a rule for the root: they say what rem counts in as well.
    void AddRootFontSize(Rml::PropertyDictionary& properties);

    // ---- Declarations and values ----

    // Registers the properties that RmlUi does not have. Called with RmlUi's own.
    void RegisterProperties();

    // A declaration as CSS writes it, into `dictionary`; false when it is not understood. `specification` is the one of style sheets.
    bool Declare(const Rml::PropertySpecification& specification, Rml::PropertyDictionary& dictionary, const std::string& name, const std::string& value);

    // The longhands that a declaration sets back besides those that it writes, as a shorthand of CSS does: `transition` resets transition-duration.
    std::vector<Rml::PropertyId> Resets(const std::string& name, const std::string& value);

    // Whether the properties name an image of `background-image`.
    bool NamesImages(const Rml::PropertyDictionary& properties);

    // What a value that var() was put into means as a whole: a CSS-wide keyword, or "currentcolor".
    enum class Keyword
    {
        None,
        Inherit,
        Initial,
        CurrentColour
    };
    Keyword ReadKeyword(Rml::PropertyId id, const std::string& value);
    Rml::Property Initial(Rml::PropertyId id);
    // The longhands of a shorthand whose value is "inherit", "initial", "unset" or "revert"; false for any other value.
    bool DeclareKeyword(Rml::PropertyDictionary& dictionary, Rml::ShorthandId id, const std::string& value);

    // For a shorthand that RmlUi cannot take apart: 1 it is read, 0 it is not understood, -1 RmlUi reads it.
    int DeclareShorthand(const Rml::PropertySpecification& specification, Rml::PropertyDictionary& dictionary, Rml::ShorthandId id, const std::string& value);

    // Works out calc(), min(), max() and clamp() in a value. Constant expressions fold into `prepared`.
    // When `out_calc` is non-null, mixed length-percentage or mixed-length-unit expressions are returned there.
    // When `out_had_math` is non-null, it is set true if the value contained a math function call.
    // False when an expression is invalid or cannot be represented for this caller.
    bool Prepare(const std::string& value, std::string& prepared, weft::calc::ExprPtr* out_calc = nullptr, bool* out_had_math = nullptr);

    // Suppresses calc() diagnostic warnings during speculative fallthrough probes (e.g. `flex: calc(50% - 10px)`).
    class SuppressMathWarnings
    {
    public:
        explicit SuppressMathWarnings(bool active);
        ~SuppressMathWarnings();
        SuppressMathWarnings(const SuppressMathWarnings&) = delete;
        SuppressMathWarnings& operator=(const SuppressMathWarnings&) = delete;

    private:
        bool active;
        bool previous;
    };

    // After a value is parsed: holds a number to what layout can count with.
    void Limit(Rml::Property& property);

    bool ParseColour(Rml::Colourb& colour, const std::string& value);

    bool ParseTransitions(Rml::Property& property, const std::string& value);
    bool ParseAnimations(Rml::Property& property, const std::string& value);

    // The value of an easing function that RmlUi does not have: a cubic Bezier (steps false) or steps (curve: the count, the kind).
    float Ease(bool steps, const float* curve, float t);
    std::string EasingName(bool steps, const float* curve);

    // ---- The cascade ----

    // Bits of Property::specificity, above every specificity of a selector: an important declaration, and a value that an animation or RmlUi itself sets.
    constexpr int kImportant = 1 << 29;
    constexpr int kForced = 1 << 30;
    constexpr int kFlags = kImportant | kForced;
    constexpr int kMaxSelectorSpecificity = (1 << 28) - 1;

    inline int Flags(int specificity) { return specificity < 0 ? 0 : specificity & kFlags; }
    inline int Rank(int specificity) { return Flags(specificity) >> 29; }
    inline bool Beats(const Rml::Property* sheet, const Rml::Property* own) { return sheet != nullptr && Rank(sheet->specificity) > Rank(own->specificity); }

    // ---- What is made when the values of an element are computed ----

    // The markers for the values that only an element knows: "inherit" and "currentcolor".
    bool IsInherit(const Rml::Property& property);
    bool IsCurrentColour(const Rml::Property& property);
    bool IsBorderColour(Rml::PropertyId id);
    const Rml::Property& CurrentColourProperty();

    struct Source
    {
        const Rml::Property* property = nullptr;
        long long priority = 0; // by which of two declarations of different names one wins
    };

    using Sources = std::function<Source(Rml::PropertyId)>;

    // The transition, animation or decorator that the longhands of CSS make, over what the property of that name says. False when no longhand has a say.
    // `key` changes when the result does.
    bool Compose(Rml::PropertyId id, const Sources& sources, Rml::Property& result, std::string& key);

    // Whose rights a file that the value of a property of `element` names is read with: the document's writer for a style sheet, a script's for what
    // it wrote, the element's for the rest.
    uint32_t WriterOf(const Rml::Property& property, const Rml::Element& element);

    // Border styles, currentcolor and what follows from them, after RmlUi has computed the rest. `currentColours` are the properties that are "currentcolor".
    void FinishValues(Rml::Element* element, Rml::Style::ComputedValues& values, Rml::PropertyIdSet& dirty, const Rml::PropertyIdSet& currentColours);

    // The font size that the root declares (the rules of html and :root), 0 when it declares none.
    float RootFontSize(Rml::Element* element, float dpRatio, Rml::Vector2f viewport);
    bool IsFontSizeOfRoot(Rml::Element* element);

    // The first family of a font-family list that is loaded.
    Rml::FontFaceHandle FontFace(const std::string& families, Rml::Style::FontStyle style, Rml::Style::FontWeight weight, int size);

    // Against values that grow without end through var().
    class Substitution
    {
    public:
        Substitution();
        ~Substitution();
        Substitution(const Substitution&) = delete;
        Substitution& operator=(const Substitution&) = delete;

        bool Allows(size_t length) const;
    };
}
