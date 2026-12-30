#pragma once

#include <string>

#include <RmlUi/Core/ID.h>
#include <RmlUi/Core/PropertyDictionary.h>
#include <RmlUi/Core/Types.h>

namespace Rml
{
    class Box;
    class ContainerBox;
    class Element;
    class LayoutBox;
    class PropertySpecification;
}

// CSS Grid layout (`display: grid` and `display: inline-grid`).
// Hooks into RmlUi's FormattingContext, ContainerBox, and weft::css.
namespace weft::grid
{
    // Registers grid CSS properties, validators, and shorthands. Called from weft::css::RegisterProperties().
    void RegisterProperties();

    // Parses a grid longhand declaration into `dictionary`.
    // Returns -1 if `name` is not a grid longhand or contains var(), 0 if invalid, 1 if valid.
    int DeclareProperty(const Rml::PropertySpecification& specification, Rml::PropertyDictionary& dictionary, const std::string& name, const std::string& value);

    // Parses a grid shorthand declaration into `dictionary`.
    // Returns -1 if `id` is not a grid shorthand, 0 if invalid, 1 if valid.
    int DeclareShorthand(const Rml::PropertySpecification& specification, Rml::PropertyDictionary& dictionary, Rml::ShorthandId id, const std::string& value);

    // Formats a grid container element and its children.
    Rml::UniquePtr<Rml::LayoutBox> Format(Rml::ContainerBox* parent_container, Rml::Element* element, const Rml::Box* override_initial_box);

    // Computes max-content size for a grid container (used by inline-grid and intrinsic sizing).
    Rml::Vector2f GetMaxContentSize(Rml::Element* element);
}
