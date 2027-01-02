#pragma once

#include <RmlUi/Core/Unit.h>
#include <cmath>
#include <cstdlib>
#include <string>
#include <string_view>

namespace weft::css_tokens
{
    struct LengthUnitEntry
    {
        std::string_view name;
        Rml::Unit unit;
        double factorToPx; // non-zero only for physical units (in, cm, mm, q, pt, pc)
    };

    inline constexpr LengthUnitEntry kLengthUnits[] = {
        { "px", Rml::Unit::PX, 0.0 },
        { "dp", Rml::Unit::DP, 0.0 },
        { "em", Rml::Unit::EM, 0.0 },
        { "rem", Rml::Unit::REM, 0.0 },
        { "vw", Rml::Unit::VW, 0.0 },
        { "vh", Rml::Unit::VH, 0.0 },
        { "vmin", Rml::Unit::VMIN, 0.0 },
        { "vmax", Rml::Unit::VMAX, 0.0 },
        { "in", Rml::Unit::INCH, 96.0 },
        { "cm", Rml::Unit::CM, 96.0 / 2.54 },
        { "mm", Rml::Unit::MM, 96.0 / 25.4 },
        { "pt", Rml::Unit::PT, 96.0 / 72.0 },
        { "pc", Rml::Unit::PC, 96.0 / 6.0 },
        { "%", Rml::Unit::PERCENT, 0.0 },
    };

    inline bool LookupLengthUnit(std::string_view unitName, Rml::Unit& outUnit)
    {
        for (const LengthUnitEntry& entry : kLengthUnits)
        {
            if (entry.name == unitName)
            {
                outUnit = entry.unit;
                return true;
            }
        }
        return false;
    }

    inline double PhysicalFactorToPx(Rml::Unit unit)
    {
        for (const LengthUnitEntry& entry : kLengthUnits)
        {
            if (entry.unit == unit)
                return entry.factorToPx;
        }
        return 0.0;
    }
}
