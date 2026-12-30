#include "weft_css.h"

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
#include "weft_scripts.h"

namespace weft::css
{
    namespace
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
        constexpr int kMaxMathDepth = 32;
        constexpr size_t kMaxSubstitutions = 1024; // var() in the working out of one value
        constexpr size_t kMaxSubstitutedBytes = 64 * 1024;
        constexpr size_t kMaxWarningsPerSheet = 64; // of one file and one writer
        constexpr size_t kMaxWarnedSheets = 256;     // whose warnings are remembered
        constexpr size_t kMaxWarningBytes = 400;

        // ---- Text ----

        bool IsSpace(char c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f'; }
        bool IsDigit(char c) { return c >= '0' && c <= '9'; }
        bool IsAlpha(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
        bool IsName(char c) { return IsAlpha(c) || IsDigit(c) || c == '-' || c == '_' || (unsigned char)c >= 0x80; }
        char Lower(char c) { return c >= 'A' && c <= 'Z' ? (char)(c - 'A' + 'a') : c; }

        std::string Lowered(std::string_view text)
        {
            std::string result(text);
            std::transform(result.begin(), result.end(), result.begin(), Lower);
            return result;
        }

        std::string_view Trim(std::string_view text)
        {
            while (!text.empty() && IsSpace(text.front()))
                text.remove_prefix(1);
            while (!text.empty() && IsSpace(text.back()))
                text.remove_suffix(1);
            return text;
        }

        bool StartsWith(std::string_view text, std::string_view start) { return text.substr(0, start.size()) == start; }
        bool EndsWith(std::string_view text, std::string_view end) { return text.size() >= end.size() && text.substr(text.size() - end.size()) == end; }

        // The parts of `text` between `separator` (a space stands for any white space, and empty parts are left out), not looking inside quotes and parentheses.
        std::vector<std::string> Split(std::string_view text, char separator)
        {
            std::vector<std::string> parts;
            std::string part;
            int depth = 0;
            char quote = 0;
            auto submit = [&] {
                std::string_view trimmed = Trim(part);
                if (separator != ' ' || !trimmed.empty())
                    parts.emplace_back(trimmed);
                part.clear();
            };
            for (size_t i = 0; i < text.size(); i++)
            {
                const char c = text[i];
                if (c == '\\' && i + 1 < text.size())
                {
                    part += c;
                    part += text[++i];
                    continue;
                }

                if (quote != 0)
                    quote = c == quote ? 0 : quote;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(' || c == '[')
                    depth++;
                else if ((c == ')' || c == ']') && depth > 0)
                    depth--;
                else if (depth == 0 && (c == separator || (separator == ' ' && IsSpace(c))))
                {
                    submit();
                    continue;
                }

                part += c;
            }

            submit();
            return parts;
        }

        // The character that the escape at `at` (a backslash) stands for, and `at` to past it.
        std::string Escape(std::string_view text, size_t& at)
        {
            at++;
            if (at >= text.size())
                return "\\";
            auto hex = [](char c) { return IsDigit(c) ? c - '0' : Lower(c) >= 'a' && Lower(c) <= 'f' ? Lower(c) - 'a' + 10 : -1; };
            if (hex(text[at]) < 0)
            {
                // A line end after a backslash goes on with the next line.
                const char c = text[at++];
                return c == '\n' ? std::string() : std::string(1, c);
            }

            uint32_t point = 0;
            for (int i = 0; i < 6 && at < text.size() && hex(text[at]) >= 0; i++)
                point = point * 16 + (uint32_t)hex(text[at++]);
            if (at < text.size() && IsSpace(text[at]))
                at++;
            if (point == 0 || point > 0x10FFFF || (point >= 0xD800 && point < 0xE000))
                point = 0xFFFD;

            std::string out;
            if (point < 0x80)
                out += (char)point;
            else
            {
                const int more = point < 0x800 ? 1 : point < 0x10000 ? 2 : 3;
                out += (char)((0xFF << (7 - more)) | (point >> (6 * more)));
                for (int i = more - 1; i >= 0; i--)
                    out += (char)(0x80 | ((point >> (6 * i)) & 0x3F));
            }

            return out;
        }

        // A name, a string or an address with its escapes read.
        std::string Unescaped(std::string_view text)
        {
            std::string out;
            out.reserve(text.size());
            for (size_t i = 0; i < text.size();)
            {
                if (text[i] == '\\')
                    out += Escape(text, i);
                else
                    out += text[i++];
            }

            return out;
        }

        // A selector or a value with the escapes read that stand for a part of a name: `c\6f lor` is `color`. An escaped ':' or ')' stays as written, since
        // it is not what the character alone is, and strings and url() keep theirs for those that read them.
        std::string UnescapedNames(std::string_view text)
        {
            if (text.find('\\') == std::string_view::npos)
                return std::string(text);
            std::string out;
            char quote = 0;
            int urlDepth = 0;
            for (size_t i = 0; i < text.size();)
            {
                const char c = text[i];
                if (c == '\\')
                {
                    const size_t from = i;
                    const std::string read = Escape(text, i);
                    if (quote == 0 && urlDepth == 0 && !read.empty() && IsName(read[0]))
                        out += read;
                    else
                        out += text.substr(from, i - from);
                    continue;
                }

                if (urlDepth > 0)
                {
                    if (c == '(')
                        urlDepth++;
                    else if (c == ')')
                        urlDepth--;
                }
                else if (quote != 0)
                    quote = c == quote ? 0 : quote;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(' && out.size() >= 3 && Lowered(std::string_view(out).substr(out.size() - 3)) == "url")
                {
                    const size_t start = out.size() - 3;
                    if (start == 0 || !IsName(out[start - 1]))
                        urlDepth = 1;
                }
                out += c;
                i++;
            }

            return out;
        }

        bool ParseNumber(std::string_view text, double& number, std::string& unit)
        {
            size_t i = 0;
            if (i < text.size() && (text[i] == '+' || text[i] == '-'))
                i++;
            size_t digits = 0;
            while (i < text.size() && IsDigit(text[i]))
                i++, digits++;
            if (i < text.size() && text[i] == '.')
            {
                i++;
                while (i < text.size() && IsDigit(text[i]))
                    i++, digits++;
            }

            if (digits == 0)
                return false;
            if (i + 1 < text.size() && (text[i] == 'e' || text[i] == 'E')
                && (IsDigit(text[i + 1]) || ((text[i + 1] == '+' || text[i + 1] == '-') && i + 2 < text.size() && IsDigit(text[i + 2]))))
            {
                i += 2;
                while (i < text.size() && IsDigit(text[i]))
                    i++;
            }

            number = std::strtod(std::string(text.substr(0, i)).c_str(), nullptr);
            unit = Lowered(text.substr(i));
            return std::isfinite(number) && (unit.empty() || unit == "%" || std::all_of(unit.begin(), unit.end(), IsAlpha));
        }

        std::string Number(double value)
        {
            char buffer[32];
            std::snprintf(buffer, sizeof(buffer), "%.7g", value);
            return buffer;
        }

        // ---- Warnings ----

        struct Current
        {
            std::string file;
            int line = 0;
            bool warned = false;
        };

        Current g_place;
        // What was logged already, for each file and writer: one sheet cannot silence another, and none keeps more than a few numbers here.
        std::unordered_map<std::string, std::unordered_set<size_t>> g_warnings;
        size_t g_declarations = 0; // imported by the sheet that is read

        // ---- Style sheet text ----

        enum class Kind : uint8_t
        {
            Code,   // may be a part of the structure
            Quoted, // in a string, in url() or escaped
            Bad,    // damages the declaration it is in
        };

        // What stands for a comment: it separates two tokens without being white space, so `div/**/.a` is one compound selector.
        constexpr char kComment = '\x05';

        // The text without comments, and what each character of it is.
        struct Lexed
        {
            std::string text;
            std::vector<Kind> kinds;

            void Add(char c, Kind kind)
            {
                text += c;
                kinds.push_back(kind);
            }
        };

        Lexed Lex(std::string_view written)
        {
            // Lines end in a line feed, however the file ends them.
            std::string normal;
            normal.reserve(written.size());
            for (size_t i = 0; i < written.size(); i++)
            {
                const char c = written[i];
                if (c != '\r' && c != '\f')
                    normal += c;
                else if (c == '\f' || i + 1 == written.size() || written[i + 1] != '\n')
                    normal += '\n';
            }

            std::string_view css = normal;
            Lexed result;
            result.text.reserve(css.size());
            result.kinds.reserve(css.size());
            if (StartsWith(css, "\xEF\xBB\xBF"))
                css.remove_prefix(3);

            auto clean = [](char c) { return (unsigned char)c < 0x20 && c != '\n' && c != '\t' ? ' ' : c; };
            for (size_t i = 0; i < css.size();)
            {
                const char c = css[i];
                if (c == '/' && i + 1 < css.size() && css[i + 1] == '*')
                {
                    const size_t end = css.find("*/", i + 2);
                    const size_t stop = end == std::string_view::npos ? css.size() : end + 2;
                    result.Add(kComment, Kind::Code);
                    for (; i < stop; i++)
                        if (css[i] == '\n')
                            result.Add('\n', Kind::Code);
                }
                else if (c == '\\' && i + 1 < css.size())
                {
                    result.Add(c, Kind::Quoted);
                    result.Add(clean(css[i + 1]), Kind::Quoted);
                    i += 2;
                }
                else if (c == '"' || c == '\'')
                {
                    const size_t opening = result.text.size();
                    result.Add(c, Kind::Quoted);
                    bool closed = false;
                    for (i++; i < css.size() && css[i] != '\n'; i++)
                    {
                        if (css[i] == '\\' && i + 1 < css.size())
                        {
                            result.Add('\\', Kind::Quoted);
                            result.Add(clean(css[++i]), Kind::Quoted);
                            continue;
                        }

                        result.Add(clean(css[i]), Kind::Quoted);
                        if (css[i] == c)
                        {
                            closed = true;
                            i++;
                            break;
                        }
                    }

                    if (!closed)
                        result.kinds[opening] = Kind::Bad;
                }
                else if ((c == 'u' || c == 'U') && css.size() - i > 4 && Lower(css[i + 1]) == 'r' && Lower(css[i + 2]) == 'l' && css[i + 3] == '('
                    && (i == 0 || !IsName(css[i - 1])))
                {
                    size_t j = i + 4;
                    while (j < css.size() && IsSpace(css[j]))
                        j++;
                    if (j < css.size() && (css[j] == '"' || css[j] == '\''))
                    {
                        for (; i < j; i++)
                            result.Add(clean(css[i]), Kind::Code);
                        continue;
                    }

                    // An address without quotes: nothing in it is a comment or ends a declaration.
                    for (size_t end = i + 4; i < end; i++)
                        result.Add(css[i], Kind::Code);
                    int url_depth = 1;
                    for (; i < css.size() && url_depth > 0 && css[i] != '\n' && css[i] != '}'; i++)
                    {
                        if (css[i] == ')' && url_depth == 1)
                            break; // Let the closing delimiter be code, as the rest of the lexer expects.
                        result.Add(clean(css[i]), Kind::Quoted);
                        if (css[i] == '\\' && i + 1 < css.size() && css[i + 1] != '\n')
                            result.Add(clean(css[++i]), Kind::Quoted);
                        else if (css[i] == '(')
                            url_depth++;
                        else if (css[i] == ')')
                            url_depth--;
                    }
                }
                else
                {
                    result.Add(clean(c), Kind::Code);
                    i++;
                }
            }

            // A parenthesis or a bracket that is never closed damages its declaration and hides nothing of what follows.
            std::vector<size_t> open;
            for (size_t i = 0; i < result.text.size(); i++)
            {
                if (result.kinds[i] != Kind::Code)
                    continue;
                const char c = result.text[i];
                if (c == '(' || c == '[' || c == '{')
                    open.push_back(i);
                else if (c == ')' || c == ']')
                {
                    if (!open.empty() && result.text[open.back()] == (c == ')' ? '(' : '['))
                        open.pop_back();
                    else
                        result.kinds[i] = Kind::Bad;
                }
                else if (c == '}')
                {
                    while (!open.empty() && result.text[open.back()] != '{')
                    {
                        result.kinds[open.back()] = Kind::Bad;
                        open.pop_back();
                    }

                    if (!open.empty())
                        open.pop_back();
                }
            }

            for (size_t i : open)
                if (result.text[i] != '{')
                    result.kinds[i] = Kind::Bad;
            return result;
        }

        class Cleaner
        {
        public:
            Cleaner(std::string_view css, const std::string& file, int firstLine) : lexed(Lex(css)), file(file), line(firstLine) {}

            std::string Sheet()
            {
                std::string out;
                Rules(Scope::Top, out);
                return out;
            }

            std::string Declarations()
            {
                std::string out;
                while (at < lexed.text.size())
                {
                    Block(out);
                    if (at < lexed.text.size())
                    {
                        Say(line, "a '}' in a style attribute");
                        at++;
                    }
                }

                return out;
            }

        private:
            enum class Scope { Top, Media, Keyframes };

            Lexed lexed;
            const std::string& file;
            int line;
            size_t at = 0;

            bool Is(char c) const { return at < lexed.text.size() && lexed.kinds[at] == Kind::Code && lexed.text[at] == c; }

            void Say(int where, const std::string& what)
            {
                Place place(file, where);
                Warn(what);
            }

            static void Newlines(std::string_view text, std::string& into) { into.append((size_t)std::count(text.begin(), text.end(), '\n'), '\n'); }

            // Takes one character, keeping count of the lines.
            char Next()
            {
                const char c = lexed.text[at++];
                if (c == '\n')
                    line++;
                return c;
            }

            void SkipSpace(std::string& into)
            {
                while (at < lexed.text.size() && (IsSpace(lexed.text[at]) || lexed.text[at] == kComment))
                    if (Next() == '\n')
                        into += '\n';
            }

            // At a '{': past the '}' that belongs to it.
            void SkipBlock(std::string& into)
            {
                int depth = 0;
                while (at < lexed.text.size())
                {
                    const bool opens = Is('{'), closes = Is('}');
                    if (Next() == '\n')
                        into += '\n';
                    depth += opens ? 1 : closes ? -1 : 0;
                    if (depth == 0 && closes)
                        return;
                }
            }

            struct Prelude
            {
                std::string text; // on one line
                int lines = 0;
                char end = 0; // '{', ';', '}' or 0 at the end of the sheet
                bool bad = false;
            };

            // Up to the '{' or ';' that ends it; a '}' too when the rule is inside a block. None of them is taken.
            Prelude ReadPrelude(Scope scope)
            {
                Prelude prelude;
                int depth = 0;
                while (at < lexed.text.size())
                {
                    const Kind kind = lexed.kinds[at];
                    const char c = lexed.text[at];
                    if (kind == Kind::Code)
                    {
                        if (c == '{' || (c == ';' && depth == 0) || (c == '}' && scope != Scope::Top))
                        {
                            prelude.end = c;
                            break;
                        }

                        depth += c == '(' || c == '[' ? 1 : c == ')' || c == ']' ? -1 : 0;
                    }

                    prelude.bad = prelude.bad || kind == Kind::Bad;
                    Next();
                    if (c == '\n')
                        prelude.lines++;
                    if (prelude.text.size() <= kMaxDeclarationBytes)
                        prelude.text += IsSpace(c) ? ' ' : c;
                }

                prelude.bad = prelude.bad || prelude.text.size() > kMaxDeclarationBytes;
                return prelude;
            }

            void Rules(Scope scope, std::string& into)
            {
                for (;;)
                {
                    SkipSpace(into);
                    if (at >= lexed.text.size())
                        return;
                    if (Is('}'))
                    {
                        if (scope != Scope::Top)
                            return;
                        Say(line, "a '}' without a rule");
                        at++;
                        continue;
                    }

                    if (Is('@'))
                    {
                        AtRule(scope, into);
                        continue;
                    }

                    const int first = line;
                    // A ';' on its own is not a part of the next rule's selector.
                    Prelude prelude = ReadPrelude(scope);
                    // In a selector a comment is nothing.
                    prelude.text.erase(std::remove(prelude.text.begin(), prelude.text.end(), kComment), prelude.text.end());
                    prelude.text = std::string(Trim(prelude.text));
                    if (prelude.end != '{')
                    {
                        if (!prelude.text.empty() || prelude.bad)
                            Say(first, "'" + prelude.text.substr(0, 80) + "' is no rule and is left out");
                        into.append((size_t)prelude.lines, '\n');
                        if (prelude.end == ';')
                            at++;
                        continue;
                    }

                    if (prelude.bad || prelude.text.empty())
                    {
                        Say(first, "a rule with a damaged selector is left out");
                        into.append((size_t)prelude.lines, '\n');
                        SkipBlock(into);
                        continue;
                    }

                    into += prelude.text;
                    into.append((size_t)prelude.lines, '\n');
                    Braced(into);
                }
            }

            // At the '{' of a block of declarations.
            void Braced(std::string& into)
            {
                at++;
                into += kOpen;
                Block(into);
                if (Is('}'))
                    at++;
                into += kClose;
            }

            // Declarations up to the '}' of their block.
            void Block(std::string& into)
            {
                std::string declaration;
                bool bad = false, blank = true;
                int depth = 0, first = line;
                auto submit = [&] {
                    if (bad || declaration.size() > kMaxDeclarationBytes)
                    {
                        Say(first, "a damaged declaration is left out: '" + std::string(Trim(declaration).substr(0, 80)) + "'");
                        Newlines(declaration, into);
                    }
                    else if (!blank)
                    {
                        into += declaration;
                        into += kEnd;
                    }
                    else
                        Newlines(declaration, into);
                    declaration.clear();
                    bad = false;
                    blank = true;
                    depth = 0;
                };

                while (at < lexed.text.size())
                {
                    const Kind kind = lexed.kinds[at];
                    const char c = lexed.text[at];
                    if (kind == Kind::Code)
                    {
                        if (c == '}')
                            break;
                        if (c == ';' && depth == 0)
                        {
                            at++;
                            submit();
                            continue;
                        }

                        if (c == '{')
                        {
                            Say(line, "nested rules are not supported");
                            std::string newlines;
                            Newlines(declaration, newlines);
                            SkipBlock(newlines);
                            declaration = newlines;
                            blank = true;
                            submit();
                            continue;
                        }

                        depth += c == '(' || c == '[' ? 1 : c == ')' || c == ']' ? -1 : 0;
                        bad = bad || depth > kMaxParentheses;
                    }

                    bad = bad || kind == Kind::Bad;
                    const bool comment = c == kComment && kind == Kind::Code;
                    if (blank && !IsSpace(c) && !comment)
                    {
                        blank = false;
                        first = line;
                    }

                    Next();
                    if (declaration.size() <= kMaxDeclarationBytes)
                        declaration += comment ? ' ' : c;
                    else if (c == '\n')
                        declaration += c, bad = true;
                    else
                        bad = true;
                }

                submit();
            }

            void AtRule(Scope scope, std::string& into)
            {
                const int first = line;
                at++; // '@'
                Prelude prelude = ReadPrelude(scope);
                std::replace(prelude.text.begin(), prelude.text.end(), kComment, ' ');
                prelude.text = std::string(Trim(prelude.text));
                size_t name = 0;
                while (name < prelude.text.size() && IsName(prelude.text[name]))
                    name++;
                const std::string keyword = Lowered(prelude.text.substr(0, name));
                const std::string rest(Trim(std::string_view(prelude.text).substr(name)));
                const bool vendor = StartsWith(keyword, "-");

                if (prelude.end != '{')
                {
                    if (keyword != "charset" && !vendor)
                        Say(first, "@" + keyword + " is not supported");
                    into.append((size_t)prelude.lines, '\n');
                    if (prelude.end == ';')
                        at++;
                    return;
                }

                const bool media = keyword == "media" && scope == Scope::Top;
                const bool keyframes = keyword == "keyframes" && scope != Scope::Keyframes;
                const bool declarations = (keyword == "font-face" || keyword == "decorator" || keyword == "spritesheet") && scope != Scope::Keyframes;
                if (prelude.bad || (!media && !keyframes && !declarations))
                {
                    if (!vendor)
                        Say(first, "@" + keyword + (prelude.bad ? " is damaged and left out" : " is not supported here: its block is left out"));
                    into.append((size_t)prelude.lines, '\n');
                    SkipBlock(into);
                    return;
                }

                if (media)
                {
                    Media(rest, first, prelude.lines, into);
                    return;
                }

                into += kAt;
                into += keyword;
                if (!rest.empty())
                    into += ' ' + rest;
                into.append((size_t)prelude.lines, '\n');
                if (declarations)
                {
                    Braced(into);
                    return;
                }

                at++;
                into += kOpen;
                Rules(Scope::Keyframes, into);
                if (Is('}'))
                    at++;
                into += kClose;
            }

            // What RmlUi can ask of a query: false when the query never holds. `condition` is empty when it always does.
            bool Query(std::string_view query, std::string& condition, int where)
            {
                const std::vector<std::string> words = Split(Lowered(query), ' ');
                bool negated = false, never = false;
                std::vector<std::string> conditions;
                for (size_t i = 0; i < words.size(); i++)
                {
                    std::string word = words[i];
                    if (word == "only" || word == "and" || word == "screen" || word == "all")
                        continue;
                    if (word == "not" && i == 0)
                        negated = true;
                    else if (word == "print" || word == "speech")
                        never = true;
                    else
                    {
                        if (StartsWith(word, "and("))
                            word.erase(0, 3);
                        if (word.size() < 2 || word.front() != '(' || word.back() != ')')
                        {
                            Say(where, "the media query '" + std::string(query.substr(0, 120)) + "' is not understood: its rules are left out");
                            return false;
                        }

                        const std::string inside = word.substr(1, word.size() - 2);
                        const size_t colon = inside.find(':');
                        const std::string feature(Trim(std::string_view(inside).substr(0, colon)));
                        const std::string value(colon == std::string::npos ? std::string_view() : Trim(std::string_view(inside).substr(colon + 1)));
                        static const std::unordered_set<std::string> kFeatures = {"width", "min-width", "max-width", "height", "min-height", "max-height",
                            "aspect-ratio", "min-aspect-ratio", "max-aspect-ratio", "resolution", "min-resolution", "max-resolution", "orientation", "theme"};
                        if (feature == "prefers-reduced-motion")
                            never = never || value != "no-preference"; // nobody has asked for less motion
                        else if (kFeatures.count(feature) != 0 && !value.empty())
                            conditions.push_back("(" + feature + ": " + value + ")");
                        else
                        {
                            Say(where, "the media feature '" + feature.substr(0, 60) + "' is not supported: its rules are left out");
                            return false;
                        }
                    }
                }

                if (never)
                    return negated; // "not print" always holds
                if (negated && conditions.empty())
                    return false;
                for (const std::string& each : conditions)
                    condition += (condition.empty() ? (negated ? "not " : "") : " and ") + each;
                return true;
            }

            void Media(const std::string& list, int where, int lines, std::string& into)
            {
                std::vector<std::string> conditions;
                for (const std::string& query : Split(list, ','))
                {
                    std::string condition;
                    if (conditions.size() < kMaxQueries && Query(query, condition, where))
                        conditions.push_back(std::move(condition));
                }

                into.append((size_t)lines, '\n');
                at++; // '{'
                std::string inside;
                const int before = line;
                Rules(Scope::Media, inside);
                if (Is('}'))
                    at++;

                if (std::find(conditions.begin(), conditions.end(), std::string()) != conditions.end())
                    conditions = {std::string()};
                if (conditions.empty())
                {
                    into.append((size_t)(line - before), '\n');
                    return;
                }

                for (const std::string& condition : conditions)
                {
                    if (condition.empty())
                    {
                        into += inside;
                        continue;
                    }

                    into += kAt;
                    into += "media " + condition + kOpen + inside + kClose;
                }
            }
        };

        // ---- Colours ----

        struct Rgba
        {
            double r = 0, g = 0, b = 0, a = 1; // sRGB, 0 to 1
        };

        const std::unordered_map<std::string, uint32_t>& NamedColours()
        {
            static const std::unordered_map<std::string, uint32_t> colours = {
                {"aliceblue", 0xf0f8ff}, {"antiquewhite", 0xfaebd7}, {"aqua", 0x00ffff}, {"aquamarine", 0x7fffd4}, {"azure", 0xf0ffff}, {"beige", 0xf5f5dc},
                {"bisque", 0xffe4c4}, {"black", 0x000000}, {"blanchedalmond", 0xffebcd}, {"blue", 0x0000ff}, {"blueviolet", 0x8a2be2}, {"brown", 0xa52a2a},
                {"burlywood", 0xdeb887}, {"cadetblue", 0x5f9ea0}, {"chartreuse", 0x7fff00}, {"chocolate", 0xd2691e}, {"coral", 0xff7f50},
                {"cornflowerblue", 0x6495ed}, {"cornsilk", 0xfff8dc}, {"crimson", 0xdc143c}, {"cyan", 0x00ffff}, {"darkblue", 0x00008b}, {"darkcyan", 0x008b8b},
                {"darkgoldenrod", 0xb8860b}, {"darkgray", 0xa9a9a9}, {"darkgreen", 0x006400}, {"darkgrey", 0xa9a9a9}, {"darkkhaki", 0xbdb76b},
                {"darkmagenta", 0x8b008b}, {"darkolivegreen", 0x556b2f}, {"darkorange", 0xff8c00}, {"darkorchid", 0x9932cc}, {"darkred", 0x8b0000},
                {"darksalmon", 0xe9967a}, {"darkseagreen", 0x8fbc8f}, {"darkslateblue", 0x483d8b}, {"darkslategray", 0x2f4f4f}, {"darkslategrey", 0x2f4f4f},
                {"darkturquoise", 0x00ced1}, {"darkviolet", 0x9400d3}, {"deeppink", 0xff1493}, {"deepskyblue", 0x00bfff}, {"dimgray", 0x696969},
                {"dimgrey", 0x696969}, {"dodgerblue", 0x1e90ff}, {"firebrick", 0xb22222}, {"floralwhite", 0xfffaf0}, {"forestgreen", 0x228b22},
                {"fuchsia", 0xff00ff}, {"gainsboro", 0xdcdcdc}, {"ghostwhite", 0xf8f8ff}, {"gold", 0xffd700}, {"goldenrod", 0xdaa520}, {"gray", 0x808080},
                {"green", 0x008000}, {"greenyellow", 0xadff2f}, {"grey", 0x808080}, {"honeydew", 0xf0fff0}, {"hotpink", 0xff69b4}, {"indianred", 0xcd5c5c},
                {"indigo", 0x4b0082}, {"ivory", 0xfffff0}, {"khaki", 0xf0e68c}, {"lavender", 0xe6e6fa}, {"lavenderblush", 0xfff0f5}, {"lawngreen", 0x7cfc00},
                {"lemonchiffon", 0xfffacd}, {"lightblue", 0xadd8e6}, {"lightcoral", 0xf08080}, {"lightcyan", 0xe0ffff}, {"lightgoldenrodyellow", 0xfafad2},
                {"lightgray", 0xd3d3d3}, {"lightgreen", 0x90ee90}, {"lightgrey", 0xd3d3d3}, {"lightpink", 0xffb6c1}, {"lightsalmon", 0xffa07a},
                {"lightseagreen", 0x20b2aa}, {"lightskyblue", 0x87cefa}, {"lightslategray", 0x778899}, {"lightslategrey", 0x778899},
                {"lightsteelblue", 0xb0c4de}, {"lightyellow", 0xffffe0}, {"lime", 0x00ff00}, {"limegreen", 0x32cd32}, {"linen", 0xfaf0e6}, {"magenta", 0xff00ff},
                {"maroon", 0x800000}, {"mediumaquamarine", 0x66cdaa}, {"mediumblue", 0x0000cd}, {"mediumorchid", 0xba55d3}, {"mediumpurple", 0x9370db},
                {"mediumseagreen", 0x3cb371}, {"mediumslateblue", 0x7b68ee}, {"mediumspringgreen", 0x00fa9a}, {"mediumturquoise", 0x48d1cc},
                {"mediumvioletred", 0xc71585}, {"midnightblue", 0x191970}, {"mintcream", 0xf5fffa}, {"mistyrose", 0xffe4e1}, {"moccasin", 0xffe4b5},
                {"navajowhite", 0xffdead}, {"navy", 0x000080}, {"oldlace", 0xfdf5e6}, {"olive", 0x808000}, {"olivedrab", 0x6b8e23}, {"orange", 0xffa500},
                {"orangered", 0xff4500}, {"orchid", 0xda70d6}, {"palegoldenrod", 0xeee8aa}, {"palegreen", 0x98fb98}, {"paleturquoise", 0xafeeee},
                {"palevioletred", 0xdb7093}, {"papayawhip", 0xffefd5}, {"peachpuff", 0xffdab9}, {"peru", 0xcd853f}, {"pink", 0xffc0cb}, {"plum", 0xdda0dd},
                {"powderblue", 0xb0e0e6}, {"purple", 0x800080}, {"rebeccapurple", 0x663399}, {"red", 0xff0000}, {"rosybrown", 0xbc8f8f}, {"royalblue", 0x4169e1},
                {"saddlebrown", 0x8b4513}, {"salmon", 0xfa8072}, {"sandybrown", 0xf4a460}, {"seagreen", 0x2e8b57}, {"seashell", 0xfff5ee}, {"sienna", 0xa0522d},
                {"silver", 0xc0c0c0}, {"skyblue", 0x87ceeb}, {"slateblue", 0x6a5acd}, {"slategray", 0x708090}, {"slategrey", 0x708090}, {"snow", 0xfffafa},
                {"springgreen", 0x00ff7f}, {"steelblue", 0x4682b4}, {"tan", 0xd2b48c}, {"teal", 0x008080}, {"thistle", 0xd8bfd8}, {"tomato", 0xff6347},
                {"turquoise", 0x40e0d0}, {"violet", 0xee82ee}, {"wheat", 0xf5deb3}, {"white", 0xffffff}, {"whitesmoke", 0xf5f5f5}, {"yellow", 0xffff00},
                {"yellowgreen", 0x9acd32},
            };
            return colours;
        }

        double Gamma(double linear) { return linear > 0.0031308 ? 1.055 * std::pow(linear, 1 / 2.4) - 0.055 : 12.92 * linear; }
        double Linear(double channel) { return channel > 0.04045 ? std::pow((channel + 0.055) / 1.055, 2.4) : channel / 12.92; }

        Rgba FromOklab(double l, double a, double b, double alpha)
        {
            const double x = std::pow(l + 0.3963377774 * a + 0.2158037573 * b, 3), y = std::pow(l - 0.1055613458 * a - 0.0638541728 * b, 3),
                         z = std::pow(l - 0.0894841775 * a - 1.2914855480 * b, 3);
            return {Gamma(4.0767416621 * x - 3.3077115913 * y + 0.2309699292 * z), Gamma(-1.2684380046 * x + 2.6097574011 * y - 0.3413193965 * z),
                Gamma(-0.0041960863 * x - 0.7034186147 * y + 1.7076147010 * z), alpha};
        }

        void ToOklab(const Rgba& c, double& l, double& a, double& b)
        {
            const double r = Linear(c.r), g = Linear(c.g), bl = Linear(c.b);
            const double x = std::cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * bl), y = std::cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * bl),
                         z = std::cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * bl);
            l = 0.2104542553 * x + 0.7936177850 * y - 0.0040720468 * z;
            a = 1.9779984951 * x - 2.4285922050 * y + 0.4505937099 * z;
            b = 0.0259040371 * x + 0.7827717662 * y - 0.8086757660 * z;
        }

        // CIE Lab is relative to D50: the matrix adapts to the white of sRGB.
        Rgba FromLab(double l, double a, double b, double alpha)
        {
            const double fy = (l + 16) / 116, fx = a / 500 + fy, fz = fy - b / 200;
            auto inverse = [](double f) { return f * f * f > 216.0 / 24389 ? f * f * f : (116 * f - 16) / (24389.0 / 27); };
            const double x = inverse(fx) * 0.96422, y = inverse(fy), z = inverse(fz) * 0.82521;
            return {Gamma(3.1338561 * x - 1.6168667 * y - 0.4906146 * z), Gamma(-0.9787684 * x + 1.9161415 * y + 0.0334540 * z),
                Gamma(0.0719453 * x - 0.2289914 * y + 1.4052427 * z), alpha};
        }

        double HslChannel(double h, double s, double l, double n)
        {
            const double k = std::fmod(n + h / 30, 12);
            return l - s * std::min(l, 1 - l) * std::max(-1.0, std::min({k - 3, 9 - k, 1.0}));
        }

        // A number or a percentage of `whole`; "none" is 0.
        bool Component(const std::string& text, double whole, double& value)
        {
            if (text == "none")
            {
                value = 0;
                return true;
            }

            std::string unit;
            if (!ParseNumber(text, value, unit) || (!unit.empty() && unit != "%"))
                return false;
            if (unit == "%")
                value = value * whole / 100;
            return true;
        }

        bool Angle(const std::string& text, double& degrees)
        {
            if (text == "none")
            {
                degrees = 0;
                return true;
            }

            std::string unit;
            if (!ParseNumber(text, degrees, unit))
                return false;
            if (unit == "rad")
                degrees *= 180 / 3.14159265358979323846;
            else if (unit == "grad")
                degrees *= 0.9;
            else if (unit == "turn")
                degrees *= 360;
            else if (!unit.empty() && unit != "deg")
                return false;
            degrees = std::fmod(degrees, 360);
            if (degrees < 0)
                degrees += 360;
            return true;
        }

        bool Colour(std::string_view text, Rgba& colour, int depth);

        bool Mix(const std::vector<std::string>& arguments, Rgba& colour, int depth)
        {
            if (arguments.size() != 3 || (arguments[0] != "in srgb" && arguments[0] != "in oklab"))
                return false;
            Rgba colours[2];
            double share[2] = {-1, -1};
            for (int i = 0; i < 2; i++)
            {
                std::string part;
                for (const std::string& word : Split(arguments[(size_t)i + 1], ' '))
                {
                    double number = 0;
                    std::string unit;
                    if (ParseNumber(word, number, unit) && unit == "%" && share[i] < 0 && number >= 0 && number <= 100)
                        share[i] = number / 100;
                    else
                        part += (part.empty() ? "" : " ") + word;
                }

                if (!Colour(part, colours[i], depth + 1))
                    return false;
            }

            if (share[0] < 0)
                share[0] = share[1] < 0 ? 0.5 : 1 - share[1];
            if (share[1] < 0)
                share[1] = 1 - share[0];
            const double sum = share[0] + share[1];
            if (sum <= 0)
                return false;
            const double second = share[1] / sum, first = 1 - second;
            const bool oklab = arguments[0] == "in oklab";
            double mixed[3] = {0, 0, 0};
            const double alpha = colours[0].a * first + colours[1].a * second;
            for (int i = 0; i < 2; i++)
            {
                double channels[3] = {colours[i].r, colours[i].g, colours[i].b};
                if (oklab)
                    ToOklab(colours[i], channels[0], channels[1], channels[2]);
                // Weighted by alpha, as CSS mixes colours.
                const double weight = (i == 0 ? first : second) * (alpha > 0 ? colours[i].a / alpha : 1);
                for (int k = 0; k < 3; k++)
                    mixed[k] += channels[k] * weight;
            }

            const double total = alpha * std::min(sum, 1.0);
            colour = oklab ? FromOklab(mixed[0], mixed[1], mixed[2], total) : Rgba{mixed[0], mixed[1], mixed[2], total};
            return true;
        }

        bool Colour(std::string_view text, Rgba& colour, int depth)
        {
            const std::string value = Lowered(Trim(text));
            if (value.empty() || depth > kMaxColourDepth)
                return false;
            if (value[0] == '#')
            {
                const size_t length = value.size() - 1;
                if (length != 3 && length != 4 && length != 6 && length != 8)
                    return false;
                double channels[4] = {0, 0, 0, 1};
                const size_t each = length > 4 ? 2 : 1;
                for (size_t i = 0; i < length / each; i++)
                {
                    int number = 0;
                    for (size_t k = 0; k < 2; k++)
                    {
                        const char c = value[1 + i * each + (each == 2 ? k : 0)];
                        const int digit = IsDigit(c) ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
                        if (digit < 0)
                            return false;
                        number = number * 16 + digit;
                    }

                    channels[i] = number / 255.0;
                }

                colour = {channels[0], channels[1], channels[2], channels[3]};
                return true;
            }

            const size_t open = value.find('(');
            if (open == std::string::npos)
            {
                if (value == "transparent")
                {
                    colour = {0, 0, 0, 0};
                    return true;
                }

                const auto named = NamedColours().find(value);
                if (named == NamedColours().end())
                    return false;
                const uint32_t rgb = named->second;
                colour = {((rgb >> 16) & 0xff) / 255.0, ((rgb >> 8) & 0xff) / 255.0, (rgb & 0xff) / 255.0, 1};
                return true;
            }

            if (value.back() != ')')
                return false;
            const std::string name = value.substr(0, open);
            const std::string inside = value.substr(open + 1, value.size() - open - 2);
            if (name == "color-mix")
                return Mix(Split(inside, ','), colour, depth);

            std::vector<std::string> parts = Split(inside, ',');
            std::string alpha;
            if (parts.size() > 1)
            {
                if ((parts.size() != 3 && parts.size() != 4) || (parts.size() == 4 && parts[3].empty()))
                    return false;
                if (parts.size() == 4)
                {
                    alpha = parts[3];
                    parts.pop_back();
                }
            }
            else
            {
                const std::vector<std::string> sides = Split(inside, '/');
                if (sides.empty() || sides.size() > 2)
                    return false;
                if (sides.size() == 2)
                {
                    alpha = sides[1];
                    if (alpha.empty())
                        return false;
                }

                parts = Split(sides[0], ' ');
            }

            double opacity = 1;
            if (parts.size() != 3 || (!alpha.empty() && !Component(alpha, 1, opacity)))
                return false;
            opacity = std::clamp(opacity, 0.0, 1.0);

            double a = 0, b = 0, c = 0;
            if (name == "rgb" || name == "rgba")
            {
                if (!Component(parts[0], 255, a) || !Component(parts[1], 255, b) || !Component(parts[2], 255, c))
                    return false;
                colour = {a / 255, b / 255, c / 255, opacity};
            }
            else if (name == "hsl" || name == "hsla" || name == "hwb")
            {
                if (!Angle(parts[0], a) || !Component(parts[1], 100, b) || !Component(parts[2], 100, c))
                    return false;
                b = std::clamp(b / 100, 0.0, 1.0);
                c = std::clamp(c / 100, 0.0, 1.0);
                if (name != "hwb")
                    colour = {HslChannel(a, b, c, 0), HslChannel(a, b, c, 8), HslChannel(a, b, c, 4), opacity};
                else if (b + c >= 1)
                    colour = {b / (b + c), b / (b + c), b / (b + c), opacity};
                else
                    colour = {HslChannel(a, 1, 0.5, 0) * (1 - b - c) + b, HslChannel(a, 1, 0.5, 8) * (1 - b - c) + b, HslChannel(a, 1, 0.5, 4) * (1 - b - c) + b, opacity};
            }
            else if (name == "lab" || name == "oklab")
            {
                const bool ok = name == "oklab";
                if (!Component(parts[0], ok ? 1 : 100, a) || !Component(parts[1], ok ? 0.4 : 125, b) || !Component(parts[2], ok ? 0.4 : 125, c))
                    return false;
                a = std::clamp(a, 0.0, ok ? 1.0 : 100.0);
                colour = ok ? FromOklab(a, b, c, opacity) : FromLab(a, b, c, opacity);
            }
            else if (name == "lch" || name == "oklch")
            {
                const bool ok = name == "oklch";
                if (!Component(parts[0], ok ? 1 : 100, a) || !Component(parts[1], ok ? 0.4 : 150, b) || !Angle(parts[2], c))
                    return false;
                a = std::clamp(a, 0.0, ok ? 1.0 : 100.0);
                b = std::max(b, 0.0);
                const double hue = c * 3.14159265358979323846 / 180;
                colour = ok ? FromOklab(a, b * std::cos(hue), b * std::sin(hue), opacity) : FromLab(a, b * std::cos(hue), b * std::sin(hue), opacity);
            }
            else
                return false;
            return true;
        }

        bool IsColour(const std::string& text)
        {
            Rgba colour;
            return Lowered(text) == "currentcolor" || Colour(text, colour, 0);
        }

        // ---- calc() ----

        struct Quantity
        {
            double value = 0;
            std::string unit; // empty: a number
        };

        class Math
        {
        public:
            explicit Math(std::string_view text) : text(text) {}

            bool mixed = false;
            bool pixels = false, physical = false; // the absolute units that were met
            size_t at = 0;

            // The arguments of calc(), min(), max() or clamp() (no name: of a parenthesis), up to and with their ')'.
            bool Function(const std::string& name, Quantity& result, int depth)
            {
                if (depth > kMaxMathDepth)
                    return false;
                std::vector<Quantity> arguments;
                for (;;)
                {
                    Quantity argument;
                    if (!Sum(argument, depth))
                        return false;
                    arguments.push_back(std::move(argument));
                    SkipSpace();
                    if (at < text.size() && text[at] == ',' && arguments.size() < kMaxListItems)
                    {
                        at++;
                        continue;
                    }

                    break;
                }

                if (at >= text.size() || text[at] != ')')
                    return false;
                at++;
                if (name == "calc" || name.empty())
                {
                    if (arguments.size() != 1)
                        return false;
                    result = arguments[0];
                    return true;
                }

                if (name == "clamp" && arguments.size() != 3)
                    return false;
                for (const Quantity& argument : arguments)
                    if (!Same(arguments[0], argument))
                        return false;
                result = arguments[0];
                if (name == "clamp")
                    result.value = std::max(arguments[0].value, std::min(arguments[1].value, arguments[2].value));
                else
                    for (const Quantity& argument : arguments)
                        result.value = name == "min" ? std::min(result.value, argument.value) : std::max(result.value, argument.value);
                return true;
            }

        private:
            std::string_view text;

            void SkipSpace()
            {
                while (at < text.size() && IsSpace(text[at]))
                    at++;
            }

            bool Same(const Quantity& a, const Quantity& b)
            {
                if (a.unit == b.unit)
                    return true;
                mixed = mixed || (!a.unit.empty() && !b.unit.empty());
                return false;
            }

            bool Sum(Quantity& result, int depth)
            {
                if (!Product(result, depth))
                    return false;
                for (;;)
                {
                    const size_t before = at;
                    SkipSpace();
                    // '+' and '-' stand between spaces: without them they belong to a number.
                    if (at == before || at + 1 >= text.size() || (text[at] != '+' && text[at] != '-') || !IsSpace(text[at + 1]))
                        return true;
                    const bool minus = text[at] == '-';
                    at++;
                    Quantity next;
                    if (!Product(next, depth) || !Same(result, next))
                        return false;
                    result.value += minus ? -next.value : next.value;
                }
            }

            bool Product(Quantity& result, int depth)
            {
                if (!Factor(result, depth))
                    return false;
                for (;;)
                {
                    const size_t before = at;
                    SkipSpace();
                    if (at >= text.size() || (text[at] != '*' && text[at] != '/'))
                    {
                        at = before;
                        return true;
                    }

                    const bool divide = text[at] == '/';
                    at++;
                    Quantity next;
                    if (!Factor(next, depth))
                        return false;
                    if (divide)
                    {
                        if (!next.unit.empty() || next.value == 0)
                            return false;
                        result.value /= next.value;
                    }
                    else
                    {
                        if (!next.unit.empty() && !result.unit.empty())
                            return false;
                        result.value *= next.value;
                        if (result.unit.empty())
                            result.unit = next.unit;
                    }
                }
            }

            bool Factor(Quantity& result, int depth)
            {
                SkipSpace();
                if (at >= text.size())
                    return false;
                if (text[at] == '(')
                {
                    at++;
                    return Function("", result, depth + 1);
                }

                size_t end = at;
                if (text[end] == '+' || text[end] == '-')
                    end++;
                while (end < text.size() && (IsDigit(text[end]) || text[end] == '.'))
                    end++;
                if (end + 1 < text.size() && (text[end] == 'e' || text[end] == 'E') && (IsDigit(text[end + 1]) || text[end + 1] == '+' || text[end + 1] == '-'))
                    end += 2;
                while (end < text.size() && (IsAlpha(text[end]) || IsDigit(text[end]) || text[end] == '%'))
                    end++;
                if (end < text.size() && text[end] == '(')
                {
                    const std::string name = Lowered(text.substr(at, end - at));
                    if (name != "calc" && name != "min" && name != "max" && name != "clamp")
                        return false;
                    at = end + 1;
                    return Function(name, result, depth + 1);
                }

                if (!ParseNumber(text.substr(at, end - at), result.value, result.unit))
                    return false;
                at = end;
                // Absolute lengths are all so many pixels.
                static const std::unordered_map<std::string, double> kPixels = {
                    {"px", 1}, {"in", 96}, {"cm", 96 / 2.54}, {"mm", 96 / 25.4}, {"q", 96 / 101.6}, {"pt", 96.0 / 72}, {"pc", 16}};
                if (const auto found = kPixels.find(result.unit); found != kPixels.end())
                {
                    (result.unit == "px" ? pixels : physical) = true;
                    result.value *= found->second;
                    result.unit = "px";
                }

                return true;
            }
        };

        // Where the next math function begins, at or after `from`; `inside` is past its '('. A function stands on its own: `image(a/max(a).png)` and
        // what url() holds have none.
        size_t FindMath(const std::string& value, size_t from, std::string& name, size_t& inside)
        {
            char quote = 0;
            for (size_t i = from; i < value.size(); i++)
            {
                const char c = value[i];
                if (quote != 0)
                {
                    if (c == '\\')
                        i++;
                    else if (c == quote)
                        quote = 0;
                    continue;
                }

                if (c == '\\')
                    i++;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(')
                {
                    size_t start = i;
                    while (start > 0 && IsName(value[start - 1]))
                        start--;
                    name = Lowered(std::string_view(value).substr(start, i - start));
                    const bool math = name == "calc" || name == "min" || name == "max" || name == "clamp";
                    if (math && (start == 0 || IsSpace(value[start - 1]) || value[start - 1] == ',' || value[start - 1] == '('))
                    {
                        // What follows the ')' says whether this was a value or a part of a name.
                        size_t end = i + 1;
                        for (int depth = 1; end < value.size() && depth > 0; end++)
                            depth += value[end] == '(' ? 1 : value[end] == ')' ? -1 : 0;
                        if (end >= value.size() || IsSpace(value[end]) || std::string_view(",)*/+-!").find(value[end]) != std::string_view::npos)
                        {
                            inside = i + 1;
                            return start;
                        }
                    }
                    else if (name == "url" || name == "image")
                    {
                        // Its address is not looked into, even when it contains a filename like min(1).png.
                        size_t at = i + 1;
                        while (at < value.size() && IsSpace(value[at]))
                            at++;
                        if (at < value.size() && value[at] != '"' && value[at] != '\'')
                        {
                            int depth = 1;
                            while (at < value.size() && depth > 0)
                            {
                                if (value[at] == '\\' && at + 1 < value.size())
                                    at += 2;
                                else
                                {
                                    depth += value[at] == '(' ? 1 : value[at] == ')' ? -1 : 0;
                                    at++;
                                }
                            }
                            i = at - 1;
                        }
                    }
                }
            }

            return std::string::npos;
        }

        // ---- Time and easing ----

        bool Time(const std::string& text, float& seconds)
        {
            double number = 0;
            std::string unit;
            if (!ParseNumber(text, number, unit) || (unit != "s" && unit != "ms"))
                return false;
            seconds = (float)(unit == "ms" ? number / 1000 : number);
            return true;
        }

        // A time before the start: RmlUi does not begin part of the way through.
        void CheckDelay(float seconds)
        {
            if (seconds < 0)
                Warn("a negative delay is not supported");
        }

        const char* const kTweenNames[] = {"back", "bounce", "circular", "cubic", "elastic", "exponential", "linear", "quadratic", "quartic", "quintic", "sine"};

        Rml::Tween Bezier(float x1, float y1, float x2, float y2)
        {
            const float curve[4] = {x1, y1, x2, y2};
            return Rml::Tween(Rml::Tween::CubicBezier, curve);
        }

        Rml::Tween EaseTween() { return Bezier(0.25f, 0.1f, 0.25f, 1.f); }

        bool Easing(const std::string& text, Rml::Tween& tween)
        {
            const std::string value = Lowered(text);
            if (value == "linear")
                tween = Rml::Tween(Rml::Tween::Linear, Rml::Tween::Out);
            else if (value == "ease")
                tween = EaseTween();
            else if (value == "ease-in")
                tween = Bezier(0.42f, 0, 1, 1);
            else if (value == "ease-out")
                tween = Bezier(0, 0, 0.58f, 1);
            else if (value == "ease-in-out")
                tween = Bezier(0.42f, 0, 0.58f, 1);
            else if (value == "step-start" || value == "step-end")
            {
                const float curve[4] = {1, value == "step-start" ? 1.f : 0.f, 0, 0};
                tween = Rml::Tween(Rml::Tween::Steps, curve);
            }
            else if (EndsWith(value, ")") && (StartsWith(value, "cubic-bezier(") || StartsWith(value, "steps(")))
            {
                const size_t open = value.find('(');
                const std::vector<std::string> arguments = Split(value.substr(open + 1, value.size() - open - 2), ',');
                if (value[0] == 'c')
                {
                    float curve[4];
                    if (arguments.size() != 4)
                        return false;
                    for (size_t i = 0; i < 4; i++)
                    {
                        double number = 0;
                        std::string unit;
                        if (!ParseNumber(arguments[i], number, unit) || !unit.empty() || ((i == 0 || i == 2) && (number < 0 || number > 1)) || std::fabs(number) > 1000)
                            return false;
                        curve[i] = (float)number;
                    }

                    tween = Rml::Tween(Rml::Tween::CubicBezier, curve);
                }
                else
                {
                    double count = 0;
                    std::string unit;
                    if (arguments.empty() || arguments.size() > 2 || !ParseNumber(arguments[0], count, unit) || !unit.empty() || count != std::floor(count) || count < 1
                        || count > 100000)
                        return false;
                    float kind = 0;
                    if (arguments.size() == 2)
                    {
                        const std::string& jump = arguments[1];
                        if (jump == "start" || jump == "jump-start")
                            kind = 1;
                        else if (jump == "jump-none")
                            kind = 2;
                        else if (jump == "jump-both")
                            kind = 3;
                        else if (jump != "end" && jump != "jump-end")
                            return false;
                    }

                    if (kind == 2 && count < 2)
                        return false;
                    const float curve[4] = {(float)count, kind, 0, 0};
                    tween = Rml::Tween(Rml::Tween::Steps, curve);
                }
            }
            else
            {
                // RmlUi's own names: <curve>-in, -out and -in-out.
                for (size_t i = 0; i < std::size(kTweenNames); i++)
                {
                    const std::string name = kTweenNames[i];
                    const auto type = (Rml::Tween::Type)(Rml::Tween::Back + (int)i);
                    if (value == name + "-in")
                        tween = Rml::Tween(type, Rml::Tween::In);
                    else if (value == name + "-out")
                        tween = Rml::Tween(type, Rml::Tween::Out);
                    else if (value == name + "-in-out")
                        tween = Rml::Tween(type, Rml::Tween::InOut);
                    else
                        continue;
                    return true;
                }

                return false;
            }

            return true;
        }

        // The ids a name in a transition stands for.
        bool PropertyIds(const std::string& name, Rml::PropertyIdSet& ids)
        {
            const std::string lower = Lowered(name);
            const ShorthandId shorthand = Rml::StyleSheetSpecification::GetShorthandId(lower);
            if (lower == "background")
                ids.Insert(PropertyId::BackgroundColor);
            else if (shorthand != ShorthandId::Invalid)
                ids |= Rml::StyleSheetSpecification::GetShorthandUnderlyingProperties(shorthand);
            else if (Rml::StyleSheetSpecification::GetPropertyId(lower) != PropertyId::Invalid)
                ids.Insert(Rml::StyleSheetSpecification::GetPropertyId(lower));
            else
                return false;
            return true;
        }

        // ---- The properties RmlUi does not have ----

        struct Ids
        {
            PropertyId style[4]; // top, right, bottom, left
            PropertyId image, position, size, repeat;
            PropertyId transitionProperty, transitionDuration, transitionDelay, transitionTiming;
            PropertyId animationName, animationDuration, animationDelay, animationTiming, animationCount, animationDirection, animationPlay, animationFill;
            PropertyId rootFontSize;
        };

        Ids g_ids;

        const PropertyId kBorderWidths[4] = {PropertyId::BorderTopWidth, PropertyId::BorderRightWidth, PropertyId::BorderBottomWidth, PropertyId::BorderLeftWidth};
        const PropertyId kBorderColours[4] = {PropertyId::BorderTopColor, PropertyId::BorderRightColor, PropertyId::BorderBottomColor, PropertyId::BorderLeftColor};
        const char* const kSides[4] = {"top", "right", "bottom", "left"};
        enum BorderStyle { kAuto = 0, kNone = 1, kSolid = 2 };

        class BackgroundInstancer;
        std::unique_ptr<BackgroundInstancer> g_background;

        // ---- Declarations ----

        bool Set(const PropertySpecification& specification, PropertyDictionary& into, PropertyId id, const std::string& value)
        {
            return specification.ParsePropertyDeclaration(into, id, value);
        }

        void SetText(PropertyDictionary& into, PropertyId id, std::string text) { into.SetProperty(id, Property(Rml::String(std::move(text)), Unit::STRING)); }

        void SetMarker(PropertyDictionary& into, PropertyId id, const char* marker) { into.SetProperty(id, Property(Rml::String(marker), Unit::UNKNOWN)); }

        void SetStyle(PropertyDictionary& into, int side, BorderStyle style) { into.SetProperty(g_ids.style[side], Property((int)style, Unit::KEYWORD)); }

        bool IsStyleWord(const std::string& word, BorderStyle& style)
        {
            if (word == "none" || word == "hidden")
                style = kNone;
            else if (word == "solid")
                style = kSolid;
            else if (word == "dashed" || word == "dotted" || word == "double" || word == "groove" || word == "ridge" || word == "inset" || word == "outset")
            {
                Warn("borders are drawn solid: '" + word + "' is not supported");
                style = kSolid;
            }
            else
                return false;
            return true;
        }

        std::string WidthWord(const std::string& word) { return word == "thin" ? "1px" : word == "medium" ? "3px" : word == "thick" ? "5px" : word; }

        struct Border
        {
            bool hasStyle = false, hasWidth = false, hasColour = false;
            BorderStyle style = kAuto;
            std::string width, colour;
        };

        bool ReadBorder(const PropertySpecification& specification, const std::string& value, Border& border)
        {
            for (const std::string& word : Split(value, ' '))
            {
                const std::string lower = Lowered(word);
                BorderStyle style;
                PropertyDictionary probe;
                if (IsStyleWord(lower, style))
                {
                    if (border.hasStyle)
                        return false;
                    border.hasStyle = true;
                    border.style = style;
                }
                else if (IsColour(word))
                {
                    if (border.hasColour)
                        return false;
                    border.hasColour = true;
                    border.colour = word;
                }
                else if (Set(specification, probe, PropertyId::BorderTopWidth, WidthWord(lower)))
                {
                    if (border.hasWidth)
                        return false;
                    border.hasWidth = true;
                    border.width = WidthWord(lower);
                }
                else
                    return false;
            }

            return border.hasStyle || border.hasWidth || border.hasColour;
        }

        bool SetColour(const PropertySpecification& specification, PropertyDictionary& into, PropertyId id, const std::string& value)
        {
            if (Lowered(value) == "currentcolor")
            {
                SetMarker(into, id, "currentcolor");
                return true;
            }

            return Set(specification, into, id, value);
        }

        bool SetBorder(const PropertySpecification& specification, PropertyDictionary& into, int side, const Border& border)
        {
            if (border.hasStyle)
            {
                // As CSS: what the shorthand does not say is medium, and the colour of the text.
                SetStyle(into, side, border.style);
                return Set(specification, into, kBorderWidths[side], border.hasWidth ? border.width : "3px")
                    && SetColour(specification, into, kBorderColours[side], border.hasColour ? border.colour : "currentcolor");
            }

            // Without a style word, as RmlUi writes borders: what is given, and it is drawn.
            SetStyle(into, side, kAuto);
            if (border.hasWidth && !Set(specification, into, kBorderWidths[side], border.width))
                return false;
            return !border.hasColour || SetColour(specification, into, kBorderColours[side], border.colour);
        }

        // The one to four values of top, right, bottom and left.
        bool Box(const std::vector<std::string>& values, const std::function<bool(int, const std::string&)>& side)
        {
            if (values.empty() || values.size() > 4)
                return false;
            const size_t index[4] = {0, values.size() > 1 ? 1u : 0u, values.size() > 2 ? 2u : 0u, values.size() > 3 ? 3u : values.size() > 1 ? 1u : 0u};
            for (int i = 0; i < 4; i++)
                if (!side(i, values[index[i]]))
                    return false;
            return true;
        }

        // ---- background ----

        bool IsGradient(const std::string& layer)
        {
            const std::string lower = Lowered(layer);
            for (const char* name : {"linear-gradient(", "radial-gradient(", "conic-gradient(", "repeating-linear-gradient(", "repeating-radial-gradient(",
                     "repeating-conic-gradient(", "horizontal-gradient(", "vertical-gradient("})
                if (StartsWith(lower, name))
                    return EndsWith(lower, ")");
            return false;
        }

        bool Address(const std::string& layer, std::string& address)
        {
            if (!StartsWith(Lowered(layer), "url(") || !EndsWith(layer, ")"))
                return false;
            std::string_view inside = Trim(std::string_view(layer).substr(4, layer.size() - 5));
            if (inside.size() >= 2 && (inside.front() == '"' || inside.front() == '\'') && inside.back() == inside.front())
                inside = inside.substr(1, inside.size() - 2);
            address = Unescaped(inside);
            return !address.empty();
        }

        bool IsImage(const std::string& layer)
        {
            std::string address;
            if (Lowered(layer) == "none" || IsGradient(layer))
                return true;
            if (!Address(layer, address))
                return false;
            if (StartsWith(Lowered(address), "data:"))
                Warn("data: addresses of images are not supported");
            return true;
        }

        struct Offset
        {
            float percent = 0;
            Rml::NumericValue length{0, Unit::PX};
        };

        bool Length(const std::string& text, Rml::NumericValue& value)
        {
            double number = 0;
            std::string unit;
            if (!ParseNumber(text, number, unit))
                return false;
            static const std::unordered_map<std::string, Unit> kUnits = {{"%", Unit::PERCENT}, {"px", Unit::PX}, {"dp", Unit::DP}, {"em", Unit::EM}, {"rem", Unit::REM},
                {"vw", Unit::VW}, {"vh", Unit::VH}, {"vmin", Unit::VMIN}, {"vmax", Unit::VMAX}, {"in", Unit::INCH}, {"cm", Unit::CM}, {"mm", Unit::MM}, {"pt", Unit::PT},
                {"pc", Unit::PC}};
            if (unit.empty() && number == 0)
                value = {0, Unit::PX};
            else if (const auto found = kUnits.find(unit); found != kUnits.end())
                value = {(float)number, found->second};
            else
                return false;
            return true;
        }

        // "left 10px top 20%", "center", "25% 75%", "bottom right".
        bool Position(const std::string& text, Offset& x, Offset& y)
        {
            const std::vector<std::string> words = Split(Lowered(text), ' ');
            if (words.empty() || words.size() > 4)
                return false;
            Offset offsets[2];
            bool set[2] = {false, false};
            std::vector<Offset> plain; // lengths and "center", which take the axis that is left
            const bool keywords = words.size() > 2;
            for (size_t i = 0; i < words.size(); i++)
            {
                const std::string& word = words[i];
                const int axis = word == "left" || word == "right" ? 0 : word == "top" || word == "bottom" ? 1 : -1;
                Rml::NumericValue length;
                if (axis >= 0)
                {
                    if (set[axis])
                        return false;
                    set[axis] = true;
                    const bool end = word == "right" || word == "bottom";
                    offsets[axis].percent = end ? 100.f : 0.f;
                    // With three or four values a length belongs to the edge before it.
                    if (keywords && i + 1 < words.size() && Length(words[i + 1], length))
                    {
                        if (length.unit == Unit::PERCENT)
                            offsets[axis].percent = end ? 100 - length.number : length.number;
                        else
                        {
                            offsets[axis].length = length;
                            if (end)
                                offsets[axis].length.number = -length.number;
                        }

                        i++;
                    }
                }
                else if (word == "center")
                    plain.push_back({50, {0, Unit::PX}});
                else if (!keywords && Length(word, length))
                    plain.push_back(length.unit == Unit::PERCENT ? Offset{length.number, {0, Unit::PX}} : Offset{0, length});
                else
                    return false;
            }

            size_t next = 0;
            for (int axis = 0; axis < 2; axis++)
                if (!set[axis])
                    offsets[axis] = next < plain.size() ? plain[next++] : Offset{50, {0, Unit::PX}};

            if (next < plain.size())
                return false;
            x = offsets[0];
            y = offsets[1];
            return true;
        }

        struct Size
        {
            enum Mode { Sized, Cover, Contain } mode = Sized;
            bool automatic[2] = {true, true};
            Rml::NumericValue length[2];
        };

        bool ReadSize(const std::string& text, Size& size)
        {
            const std::vector<std::string> words = Split(Lowered(text), ' ');
            size = {};
            if (words.size() == 1 && (words[0] == "cover" || words[0] == "contain"))
            {
                size.mode = words[0] == "cover" ? Size::Cover : Size::Contain;
                return true;
            }

            if (words.empty() || words.size() > 2)
                return false;
            for (size_t i = 0; i < words.size(); i++)
            {
                size.automatic[i] = words[i] == "auto";
                if (!size.automatic[i] && (!Length(words[i], size.length[i]) || size.length[i].number < 0))
                    return false;
            }

            return true;
        }

        bool Repeat(const std::string& text, bool& x, bool& y)
        {
            const std::vector<std::string> words = Split(Lowered(text), ' ');
            if (words.size() == 1 && words[0] == "repeat-x")
                x = true, y = false;
            else if (words.size() == 1 && words[0] == "repeat-y")
                x = false, y = true;
            else if (words.empty() || words.size() > 2)
                return false;
            else
            {
                bool each[2] = {true, true};
                for (size_t i = 0; i < words.size(); i++)
                {
                    if (words[i] == "space" || words[i] == "round")
                        Warn("background-repeat '" + words[i] + "' is not supported: the image repeats");
                    else if (words[i] == "no-repeat")
                        each[i] = false;
                    else if (words[i] != "repeat")
                        return false;
                }

                x = each[0];
                y = words.size() == 1 ? each[0] : each[1];
            }

            return true;
        }

        bool ValidList(const std::string& value, const std::function<bool(const std::string&)>& valid)
        {
            const std::vector<std::string> items = Split(value, ',');
            return !items.empty() && items.size() <= kMaxListItems && std::all_of(items.begin(), items.end(), valid);
        }

        std::string Joined(const std::vector<std::string>& items, const char* between)
        {
            std::string result;
            for (const std::string& item : items)
                result += (result.empty() ? "" : between) + item;
            return result;
        }

        bool Background(const PropertySpecification& specification, PropertyDictionary& into, const std::string& value)
        {
            const std::vector<std::string> layers = Split(value, ',');
            if (layers.empty() || layers.size() > kMaxListItems)
                return false;
            std::string colour = "transparent";
            std::vector<std::string> images, positions, sizes, repeats;
            bool anyImage = false, saysNone = false;
            for (size_t l = 0; l < layers.size(); l++)
            {
                std::string image, position, size, repeat;
                bool afterSlash = false, hasColour = false;
                int sizeWords = 0;
                // A '/' may stand without spaces around it.
                std::vector<std::string> words;
                for (const std::string& word : Split(layers[l], ' '))
                {
                    const std::vector<std::string> sides = Split(word, '/');
                    for (size_t i = 0; i < sides.size(); i++)
                    {
                        if (i > 0)
                            words.emplace_back("/");
                        if (!sides[i].empty())
                            words.push_back(sides[i]);
                    }
                }

                if (words.empty())
                    return false;
                for (const std::string& word : words)
                {
                    const std::string lower = Lowered(word);
                    Rml::NumericValue length;
                    if (afterSlash && sizeWords < 2 && (lower == "auto" || lower == "cover" || lower == "contain" || Length(lower, length)))
                        size += (sizeWords++ == 0 ? "" : " ") + lower;
                    else if (word == "/")
                    {
                        if (position.empty() || afterSlash)
                            return false;
                        afterSlash = true;
                    }
                    else if (lower == "none" || IsGradient(word) || StartsWith(lower, "url("))
                    {
                        if (!IsImage(word) || !image.empty())
                            return false;
                        image = lower == "none" ? "none" : word;
                        saysNone = saysNone || lower == "none";
                        anyImage = anyImage || lower != "none";
                    }
                    else if (lower == "repeat" || lower == "no-repeat" || lower == "repeat-x" || lower == "repeat-y" || lower == "space" || lower == "round")
                        repeat += (repeat.empty() ? "" : " ") + lower;
                    else if (lower == "left" || lower == "right" || lower == "top" || lower == "bottom" || lower == "center" || Length(lower, length))
                        position += (position.empty() ? "" : " ") + lower;
                    else if (lower == "scroll" || lower == "padding-box")
                        continue;
                    else if (lower == "fixed" || lower == "local" || lower == "border-box" || lower == "content-box")
                        Warn("background '" + lower + "' is not supported");
                    else if (IsColour(word) && !hasColour && l + 1 == layers.size())
                    {
                        hasColour = true;
                        colour = word;
                    }
                    else
                        return false;
                }

                Offset x, y;
                Size read;
                bool repeatX = true, repeatY = true;
                if ((!position.empty() && !Position(position, x, y)) || (afterSlash && !ReadSize(size, read)) || (!repeat.empty() && !Repeat(repeat, repeatX, repeatY)))
                    return false;
                if (IsGradient(image) && (!position.empty() || afterSlash || !repeat.empty()))
                    Warn("the position, size and repeat of a gradient are not supported");
                images.push_back(image.empty() ? "none" : image);
                positions.push_back(position.empty() ? "0% 0%" : position);
                sizes.push_back(size.empty() ? "auto" : size);
                repeats.push_back(repeat.empty() ? "repeat" : repeat);
            }

            if (!SetColour(specification, into, PropertyId::BackgroundColor, colour))
                return false;
            // An empty list takes away the images of background-image, and leaves what `decorator` says; "none" takes that away too.
            SetText(into, g_ids.image, anyImage ? Joined(images, ", ") : saysNone ? "none" : "");
            SetText(into, g_ids.position, Joined(positions, ", "));
            SetText(into, g_ids.size, Joined(sizes, ", "));
            SetText(into, g_ids.repeat, Joined(repeats, ", "));
            return true;
        }

        // ---- font ----

        std::string Unquoted(const std::string& name)
        {
            return Unescaped(name.size() >= 2 && (name.front() == '"' || name.front() == '\'') && name.back() == name.front()
                    ? std::string_view(name).substr(1, name.size() - 2)
                    : std::string_view(name));
        }

        std::string Families(const std::string& value)
        {
            std::vector<std::string> names = Split(value, ',');
            for (std::string& name : names)
                name = Unquoted(name);
            return Joined(names, ", ");
        }

        std::string FontSizeWord(const std::string& word)
        {
            static const std::unordered_map<std::string, std::string> kSizes = {{"xx-small", "9px"}, {"x-small", "10px"}, {"small", "13px"}, {"medium", "16px"},
                {"large", "18px"}, {"x-large", "24px"}, {"xx-large", "32px"}, {"smaller", "0.8333em"}, {"larger", "1.2em"}};
            const auto found = kSizes.find(Lowered(word));
            return found != kSizes.end() ? found->second : word;
        }

        bool Font(const PropertySpecification& specification, PropertyDictionary& into, const std::string& value)
        {
            std::string style = "normal", weight = "normal", size, height = "normal";
            size_t at = 0;
            auto word = [&]() {
                while (at < value.size() && IsSpace(value[at]))
                    at++;
                const size_t start = at;
                int depth = 0;
                while (at < value.size() && (depth > 0 || (!IsSpace(value[at]) && value[at] != '/')))
                {
                    depth += value[at] == '(' ? 1 : value[at] == ')' ? -1 : 0;
                    at++;
                }

                return value.substr(start, at - start);
            };

            while (at < value.size() && size.empty())
            {
                const std::string next = word();
                if (next.empty())
                    break;
                const std::string lower = Lowered(next);
                double number = 0;
                std::string unit;
                if (lower == "normal")
                    continue;
                if (lower == "italic" || lower == "oblique")
                    style = "italic";
                else if (lower == "bold" || lower == "bolder" || lower == "lighter" || (ParseNumber(lower, number, unit) && unit.empty() && number >= 1 && number <= 1000))
                    weight = lower;
                else if (lower == "small-caps")
                    Warn("small-caps is not supported");
                else if (lower.find("condensed") != std::string::npos || lower.find("expanded") != std::string::npos)
                    continue;
                else
                    size = FontSizeWord(next);
            }

            if (size.empty())
                return false;
            while (at < value.size() && IsSpace(value[at]))
                at++;
            if (at < value.size() && value[at] == '/')
            {
                at++;
                height = word();
            }

            const std::string families(Trim(std::string_view(value).substr(std::min(at, value.size()))));
            if (families.empty())
                return false;
            SetText(into, PropertyId::FontFamily, Families(families));
            return Set(specification, into, PropertyId::FontStyle, style) && Set(specification, into, PropertyId::FontWeight, weight)
                && Set(specification, into, PropertyId::FontSize, size) && Set(specification, into, PropertyId::LineHeight, Lowered(height) == "normal" ? "1.2" : height);
        }

        // ---- One declaration ----

        struct Declaration
        {
            const PropertySpecification& specification;
            PropertyDictionary out;
            std::vector<PropertyId> resets; // what it takes away from what was declared before it in the same block
        };

        std::vector<PropertyId> TransitionLonghands() { return {g_ids.transitionProperty, g_ids.transitionDuration, g_ids.transitionDelay, g_ids.transitionTiming}; }

        std::vector<PropertyId> AnimationLonghands()
        {
            return {g_ids.animationName, g_ids.animationDuration, g_ids.animationDelay, g_ids.animationTiming, g_ids.animationCount, g_ids.animationDirection,
                g_ids.animationPlay, g_ids.animationFill};
        }

        bool Unsupported(const std::string& what)
        {
            Warn(what);
            return false;
        }

        bool Longhand(Declaration& d, PropertyId id, const std::string& value, const std::function<bool(const std::string&)>& valid)
        {
            if (value.find("var(") != std::string::npos)
                return Set(d.specification, d.out, id, value);
            if (!ValidList(value, valid))
                return false;
            SetText(d.out, id, value);
            return true;
        }

        // What CSS starts a longhand with, where "not set" is not the same: a longhand that is not set leaves the shorthand's value.
        const char* InitialText(PropertyId id)
        {
            const std::pair<PropertyId, const char*> texts[] = {{g_ids.image, "none"}, {g_ids.position, "0% 0%"}, {g_ids.size, "auto"},
                {g_ids.repeat, "repeat"}, {g_ids.transitionProperty, "all"}, {g_ids.transitionDuration, "0s"}, {g_ids.transitionDelay, "0s"},
                {g_ids.transitionTiming, "ease"}, {g_ids.animationName, "none"}, {g_ids.animationDuration, "0s"}, {g_ids.animationDelay, "0s"},
                {g_ids.animationTiming, "ease"}, {g_ids.animationCount, "1"}, {g_ids.animationDirection, "normal"}, {g_ids.animationPlay, "running"},
                {g_ids.animationFill, "none"}};
            for (const auto& [longhand, text] : texts)
                if (longhand == id)
                    return text;
            return nullptr;
        }

        // initial, inherit, unset and revert.
        bool Wide(Declaration& d, const std::string& name, const std::string& keyword)
        {
            std::vector<PropertyId> ids;
            const PropertyId property = Rml::StyleSheetSpecification::GetPropertyId(name);
            if (property != PropertyId::Invalid)
                ids.push_back(property);
            else
            {
                const ShorthandId shorthand = Rml::StyleSheetSpecification::GetShorthandId(name);
                if (shorthand == ShorthandId::Invalid)
                    return false;
                for (PropertyId id : Rml::StyleSheetSpecification::GetShorthandUnderlyingProperties(shorthand))
                    ids.push_back(id);
            }

            for (PropertyId id : ids)
            {
                const Rml::PropertyDefinition* definition = Rml::StyleSheetSpecification::GetProperty(id);
                if (definition == nullptr)
                    return false;
                if (ReadKeyword(id, keyword) == Keyword::Inherit)
                    SetMarker(d.out, id, "inherit");
                else
                    d.out.SetProperty(id, Initial(id));
            }

            return true;
        }

        std::vector<PropertyId> ResetsOf(const std::string& name, const std::string& value)
        {
            if (name == "transition")
                return TransitionLonghands();
            if (name == "animation")
                return AnimationLonghands();
            if (name == "decorator")
                return {g_ids.image, g_ids.position, g_ids.size, g_ids.repeat};
            if (name == "background-image")
                return {PropertyId::Decorator};
            // Only a colour leaves a `decorator` before it.
            if (name == "background")
            {
                const std::string lower = Lowered(UnescapedNames(value));
                if (lower.find("none") != std::string::npos || lower.find("url(") != std::string::npos || lower.find("gradient(") != std::string::npos ||
                    lower.find("var(") != std::string::npos)
                    return {PropertyId::Decorator};
            }

            return {};
        }

        bool Declared(Declaration& d, const std::string& name, const std::string& value)
        {
            const PropertySpecification& specification = d.specification;
            const std::string lower = Lowered(value);

            // What browsers ignore without a word, and what has nothing to do here.
            if (StartsWith(name, "-webkit-") || StartsWith(name, "-moz-") || StartsWith(name, "-ms-") || StartsWith(name, "-o-"))
                return true;
            if (name == "list-style" || name == "list-style-type")
                return lower == "none" || Unsupported("list markers are not drawn");
            if (name == "user-select")
                return lower == "none" || lower == "auto" || Unsupported("only text fields have text that can be selected");
            if (name == "outline" || name == "outline-style")
            {
                const std::vector<std::string> words = Split(lower, ' ');
                return lower == "0" || std::find(words.begin(), words.end(), "none") != words.end() || Unsupported("outline is not supported");
            }
            if (name == "outline-width" || name == "outline-color" || name == "outline-offset")
                return Unsupported("outline is not supported");

            if (value.empty())
                return false;
            d.resets = ResetsOf(name, value);
            if (lower == "initial" || lower == "inherit" || lower == "unset" || lower == "revert")
                return Wide(d, name, lower);

            const bool variables = value.find("var(") != std::string::npos;

            if (name == "transition" || name == "animation" || name == "decorator")
                return specification.ParsePropertyDeclaration(d.out, name, value);

            auto time = [](const std::string& item) {
                float seconds = 0;
                return Time(item, seconds) && seconds >= 0;
            };
            auto delay = [](const std::string& item) {
                float seconds = 0;
                if (!Time(item, seconds))
                    return false;
                CheckDelay(seconds);
                return true;
            };
            auto easing = [](const std::string& item) {
                Rml::Tween tween;
                return Easing(item, tween);
            };
            auto oneOf = [](std::initializer_list<const char*> words, const std::string& item) {
                return std::any_of(words.begin(), words.end(), [&](const char* word) { return Lowered(item) == word; });
            };
            if (name == "transition-property")
                return Longhand(d, g_ids.transitionProperty, value, [](const std::string& item) {
                    Rml::PropertyIdSet ids;
                    if (Lowered(item) != "none" && Lowered(item) != "all" && !PropertyIds(item, ids))
                        Warn("there is no transition of '" + item + "'");
                    return !item.empty();
                });
            if (name == "transition-duration")
                return Longhand(d, g_ids.transitionDuration, value, time);
            if (name == "transition-delay")
                return Longhand(d, g_ids.transitionDelay, value, delay);
            if (name == "transition-timing-function")
                return Longhand(d, g_ids.transitionTiming, value, easing);
            if (name == "animation-name")
                return Longhand(d, g_ids.animationName, value, [](const std::string& item) { return Split(item, ' ').size() == 1; });
            if (name == "animation-duration")
                return Longhand(d, g_ids.animationDuration, value, time);
            if (name == "animation-delay")
                return Longhand(d, g_ids.animationDelay, value, delay);
            if (name == "animation-timing-function")
                return Longhand(d, g_ids.animationTiming, value, easing);
            if (name == "animation-iteration-count")
                return Longhand(d, g_ids.animationCount, value, [](const std::string& item) {
                    double number = 0;
                    std::string unit;
                    return Lowered(item) == "infinite" || (ParseNumber(item, number, unit) && unit.empty() && number >= 0);
                });
            if (name == "animation-direction")
                return Longhand(d, g_ids.animationDirection, value, [&](const std::string& item) {
                    if (oneOf({"reverse", "alternate-reverse"}, item))
                        Warn("animation-direction '" + item + "' is not supported");
                    return oneOf({"normal", "alternate", "reverse", "alternate-reverse"}, item);
                });
            if (name == "animation-play-state")
                return Longhand(d, g_ids.animationPlay, value, [&](const std::string& item) { return oneOf({"running", "paused"}, item); });
            if (name == "animation-fill-mode")
                return Longhand(d, g_ids.animationFill, value, [&](const std::string& item) {
                    if (oneOf({"forwards", "both"}, item))
                        Warn("an animation does not keep its last frame: animation-fill-mode '" + item + "' is not supported");
                    return oneOf({"none", "backwards", "forwards", "both"}, item);
                });

            if (name == "background")
                return variables ? specification.ParsePropertyDeclaration(d.out, name, value) : Background(specification, d.out, value);
            if (name == "background-image")
                return Longhand(d, g_ids.image, value, IsImage);
            if (name == "background-position")
                return Longhand(d, g_ids.position, value, [](const std::string& item) {
                    Offset x, y;
                    return Position(item, x, y);
                });
            if (name == "background-size")
                return Longhand(d, g_ids.size, value, [](const std::string& item) {
                    Size size;
                    return ReadSize(item, size);
                });
            if (name == "background-repeat")
                return Longhand(d, g_ids.repeat, value, [](const std::string& item) {
                    bool x, y;
                    return Repeat(item, x, y);
                });
            if (lower == "currentcolor")
            {
                if (name == "color")
                    return Wide(d, name, "inherit");
                const PropertyId id = Rml::StyleSheetSpecification::GetPropertyId(name);
                if (IsBorderColour(id) || id == PropertyId::BackgroundColor || id == PropertyId::ImageColor || id == PropertyId::CaretColor)
                    return SetColour(specification, d.out, id, value);
            }

            if (name == "font-family" && !variables)
            {
                const std::string families = Families(value);
                if (families.empty())
                    return false;
                SetText(d.out, PropertyId::FontFamily, families);
                return true;
            }
            if (name == "font-size")
                return specification.ParsePropertyDeclaration(d.out, name, FontSizeWord(value));
            if (name == "line-height" && lower == "normal")
                return specification.ParsePropertyDeclaration(d.out, name, "1.2");
            if (name == "font" && !variables)
                return Font(specification, d.out, value) || specification.ParsePropertyDeclaration(d.out, name, value);
            if (!variables && name != "border-width" && StartsWith(name, "border-") && EndsWith(name, "-width"))
                return specification.ParsePropertyDeclaration(d.out, name, WidthWord(lower));
            for (int side = 0; side < 4 && !variables; side++)
            {
                if (name == std::string("border-") + kSides[side] + "-style")
                {
                    BorderStyle style;
                    if (!IsStyleWord(lower, style))
                        return false;
                    SetStyle(d.out, side, style);
                    return true;
                }
            }

            // Ours as well when var() is substituted: ParseShorthandDeclaration asks DeclareShorthand.
            return specification.ParsePropertyDeclaration(d.out, name, value);
        }

        // ---- The decorator of background-image ----

        class BackgroundImage final : public Rml::Decorator
        {
        public:
            Size size;
            Offset position[2];
            bool repeat[2] = {true, true};

            bool Initialise(Rml::Texture texture) { return AddTexture(texture) >= 0; }

            Rml::DecoratorDataHandle GenerateElementData(Rml::Element* element, Rml::BoxArea area) const override
            {
                Rml::RenderManager* render = element->GetRenderManager();
                if (render == nullptr)
                    return INVALID_DECORATORDATAHANDLE;
                const Rml::RenderBox box = element->GetRenderBox(area);
                const Rml::Vector2f offset = box.GetFillOffset(), surface = box.GetFillSize();
                const Rml::Vector2f natural = Rml::Vector2f(GetTexture().GetDimensions()) * Rml::ElementUtilities::GetDensityIndependentPixelRatio(element);
                if (natural.x <= 0 || natural.y <= 0)
                    return INVALID_DECORATORDATAHANDLE;
                Rml::Vector2f tile = natural;
                if (size.mode != Size::Sized)
                {
                    const float x = surface.x / natural.x, y = surface.y / natural.y;
                    tile = natural * (size.mode == Size::Cover ? std::max(x, y) : std::min(x, y));
                }
                else
                {
                    for (int i = 0; i < 2; i++)
                        if (!size.automatic[i])
                            tile[i] = element->ResolveNumericValue(size.length[i], surface[i]);
                    // One side alone keeps the shape of the image.
                    for (int i = 0; i < 2; i++)
                        if (size.automatic[i] && !size.automatic[1 - i])
                            tile[i] = natural[i] * tile[1 - i] / natural[1 - i];
                }

                Rml::Mesh mesh;
                Rml::Vector2f from, to, first, last;
                bool empty = false;
                for (int i = 0; i < 2 && !empty; i++)
                {
                    if (tile[i] <= 0 || surface[i] <= 0)
                    {
                        empty = true;
                        break;
                    }

                    const float at = (surface[i] - tile[i]) * position[i].percent * 0.01f + element->ResolveNumericValue(position[i].length, surface[i]);
                    from[i] = repeat[i] ? 0.f : std::max(at, 0.f);
                    to[i] = repeat[i] ? surface[i] : std::min(at + tile[i], surface[i]);
                    empty = to[i] <= from[i];
                    // The sampler repeats: texture coordinates past 1 are the next tile.
                    first[i] = (from[i] - at) / tile[i];
                    last[i] = (to[i] - at) / tile[i];
                }

                const Rml::ComputedValues& computed = element->GetComputedValues();
                if (!empty)
                    Rml::MeshUtilities::GenerateQuad(mesh, offset + from, to - from, computed.image_color().ToPremultiplied(computed.opacity()), first, last);
                return reinterpret_cast<Rml::DecoratorDataHandle>(new Rml::Geometry(render->MakeGeometry(std::move(mesh))));
            }

            void ReleaseElementData(Rml::DecoratorDataHandle data) const override { delete reinterpret_cast<Rml::Geometry*>(data); }

            void RenderElement(Rml::Element* element, Rml::DecoratorDataHandle data) const override
            {
                reinterpret_cast<Rml::Geometry*>(data)->Render(element->GetAbsoluteOffset(Rml::BoxArea::Border), GetTexture());
            }
        };

        class BackgroundInstancer final : public Rml::DecoratorInstancer
        {
        public:
            PropertyId source, size, position, repeat;

            BackgroundInstancer()
            {
                source = RegisterProperty("src", "").AddParser("string").GetId();
                size = RegisterProperty("size", "auto").AddParser("string").GetId();
                position = RegisterProperty("position", "0% 0%").AddParser("string").GetId();
                repeat = RegisterProperty("repeat", "repeat").AddParser("string").GetId();
            }

            Rml::SharedPtr<Rml::Decorator> InstanceDecorator(const Rml::String& /*name*/, const PropertyDictionary& properties,
                const Rml::DecoratorInstancerInterface& interface_) override
            {
                auto text = [&](PropertyId id) {
                    const Property* property = properties.GetProperty(id);
                    return property != nullptr ? property->Get<Rml::String>() : Rml::String();
                };
                auto decorator = Rml::MakeShared<BackgroundImage>();
                ReadSize(text(size), decorator->size);
                Position(text(position), decorator->position[0], decorator->position[1]);
                Repeat(text(repeat), decorator->repeat[0], decorator->repeat[1]);
                const Rml::Texture texture = interface_.GetTexture(text(source));
                if (!texture || !decorator->Initialise(texture))
                    return nullptr;
                return decorator;
            }
        };

        // ---- Composing ----

        std::string TextOf(const Source& source)
        {
            return source.property != nullptr && source.property->unit == Unit::STRING ? std::string(source.property->Get<Rml::String>()) : std::string();
        }

        template <typename T>
        const T& Cycled(const std::vector<T>& list, size_t i)
        {
            return list[i % list.size()];
        }

        // The longhands that have a say over the property of the same name, as lists.
        struct Lists
        {
            std::vector<std::vector<std::string>> values;
            bool any = false;
        };

        Lists ReadLists(const Source& base, const std::vector<PropertyId>& ids, const Sources& sources, std::string& key)
        {
            Lists lists;
            for (PropertyId id : ids)
            {
                const Source source = sources(id);
                lists.values.emplace_back();
                if (source.property == nullptr || source.property->unit != Unit::STRING || (base.property != nullptr && source.priority < base.priority))
                    continue;
                const std::string text = TextOf(source);
                key += std::to_string((int)id) + ':' + text + ';';
                lists.values.back() = Split(text, ',');
                if (lists.values.back().size() > kMaxListItems)
                    lists.values.back().resize(kMaxListItems);
                lists.any = true;
            }

            return lists;
        }

        float Seconds(const std::vector<std::string>& list, size_t i, float otherwise)
        {
            float seconds = otherwise;
            if (!list.empty())
                Time(Cycled(list, i), seconds);
            return seconds;
        }

        Rml::Tween Timing(const std::vector<std::string>& list, size_t i, Rml::Tween otherwise)
        {
            Rml::Tween tween = otherwise;
            if (!list.empty())
                Easing(Cycled(list, i), tween);
            return tween;
        }

        // The list RmlUi gets from the items of a transition, each of one property or, with PropertyId::Invalid, of all. "all" covers what came before
        // it, and a later item what came before for its property. With "all", the items after it stay, those without a duration too: they take their
        // property out of it (ElementStyle::TransitionPropertyChanges).
        Rml::TransitionList Transitions(const std::vector<Rml::Transition>& items)
        {
            std::vector<Rml::Transition> chosen;
            for (const Rml::Transition& item : items)
            {
                if (item.id == PropertyId::Invalid)
                    chosen.clear();
                else
                    chosen.erase(std::remove_if(chosen.begin(), chosen.end(), [&](const Rml::Transition& other) { return other.id == item.id; }), chosen.end());
                chosen.push_back(item);
            }

            Rml::TransitionList list{false, false, {}};
            list.all = !chosen.empty() && chosen[0].id == PropertyId::Invalid && chosen[0].duration > 0;
            for (const Rml::Transition& item : chosen)
                if (list.all || (item.id != PropertyId::Invalid && item.duration > 0))
                    list.transitions.push_back(item);
            if (list.transitions.empty())
                list = {true, false, {}};
            return list;
        }

        bool ComposeTransition(const Sources& sources, Property& result, std::string& key)
        {
            const Source base = sources(PropertyId::Transition);
            const Lists lists = ReadLists(base, TransitionLonghands(), sources, key);
            if (!lists.any)
                return false;
            const auto &names = lists.values[0], &durations = lists.values[1], &delays = lists.values[2], &timings = lists.values[3];

            Rml::TransitionList declared;
            if (base.property != nullptr && base.property->unit == Unit::TRANSITION)
            {
                declared = base.property->value.GetReference<Rml::TransitionList>();
                key += base.property->Get<Rml::String>() + (declared.all ? "all" : "");
            }

            std::vector<Rml::Transition> items;
            auto add = [&](PropertyId id, size_t i, const Rml::Transition& otherwise) {
                Rml::Transition transition = otherwise;
                transition.id = id;
                transition.duration = Seconds(durations, i, otherwise.duration);
                transition.delay = Seconds(delays, i, otherwise.delay);
                transition.tween = Timing(timings, i, otherwise.tween);
                items.push_back(transition);
            };
            Rml::Transition plain;
            plain.tween = EaseTween();

            if (!names.empty())
            {
                for (size_t i = 0; i < names.size(); i++)
                {
                    const Rml::Transition& otherwise = declared.transitions.empty() ? plain : Cycled(declared.transitions, i);
                    Rml::PropertyIdSet ids;
                    if (Lowered(names[i]) == "all")
                        add(PropertyId::Invalid, i, otherwise);
                    else if (Lowered(names[i]) != "none" && PropertyIds(names[i], ids))
                        for (PropertyId id : ids)
                            add(id, i, otherwise);
                }
            }
            else if (!declared.transitions.empty())
            {
                for (size_t i = 0; i < declared.transitions.size(); i++)
                    add(declared.transitions[i].id, i, declared.transitions[i]);
            }
            else if (base.property == nullptr)
                add(PropertyId::Invalid, 0, plain);

            result = Property(Transitions(items), Unit::TRANSITION);
            return true;
        }

        bool ComposeAnimation(const Sources& sources, Property& result, std::string& key)
        {
            const Source base = sources(PropertyId::Animation);
            const Lists lists = ReadLists(base, AnimationLonghands(), sources, key);
            if (!lists.any)
                return false;
            const auto &names = lists.values[0], &durations = lists.values[1], &delays = lists.values[2], &timings = lists.values[3], &counts = lists.values[4],
                       &directions = lists.values[5], &plays = lists.values[6];

            Rml::AnimationList declared;
            if (base.property != nullptr && base.property->unit == Unit::ANIMATION)
            {
                declared = base.property->value.GetReference<Rml::AnimationList>();
                key += base.property->Get<Rml::String>();
            }

            Rml::AnimationList list;
            const size_t count = !names.empty() ? names.size() : declared.size();
            for (size_t i = 0; i < count; i++)
            {
                Rml::Animation animation;
                if (declared.empty())
                    animation.tween = EaseTween();
                else
                    animation = Cycled(declared, i);
                if (!names.empty())
                    animation.name = Unquoted(names[i]);
                animation.duration = Seconds(durations, i, animation.duration);
                animation.delay = Seconds(delays, i, animation.delay);
                animation.tween = Timing(timings, i, animation.tween);
                if (!counts.empty())
                {
                    const std::string& text = Cycled(counts, i);
                    animation.num_iterations = Lowered(text) == "infinite" ? -1 : (int)std::lround(std::clamp(std::atof(text.c_str()), 0.0, 1e9));
                }
                if (!directions.empty())
                    animation.alternate = Lowered(Cycled(directions, i)) == "alternate";
                if (!plays.empty())
                    animation.paused = Lowered(Cycled(plays, i)) == "paused";
                if (Lowered(animation.name) != "none" && animation.duration > 0 && animation.num_iterations != 0)
                    list.push_back(std::move(animation));
            }

            result = Property(std::move(list), Unit::ANIMATION);
            return true;
        }

        bool ComposeDecorator(const Sources& sources, Property& result, std::string& key)
        {
            const Source image = sources(g_ids.image);
            if (image.property == nullptr || image.property->unit != Unit::STRING)
                return false;
            const Source decorator = sources(PropertyId::Decorator);
            const std::string text = TextOf(image);
            if (text.empty() || (decorator.property != nullptr && decorator.priority > image.priority))
                return false;

            const std::vector<std::string> images = Split(text, ',');
            auto list = [&](PropertyId id, const char* otherwise) {
                const Source source = sources(id);
                std::vector<std::string> items = source.property != nullptr && source.property->unit == Unit::STRING ? Split(TextOf(source), ',') : std::vector<std::string>();
                if (items.empty())
                    items.emplace_back(otherwise);
                return items;
            };
            const std::vector<std::string> positions = list(g_ids.position, "0% 0%"), sizes = list(g_ids.size, "auto"), repeats = list(g_ids.repeat, "repeat");

            if (g_background == nullptr)
                g_background = std::make_unique<BackgroundInstancer>();
            if (Rml::Factory::GetDecoratorInstancer("weft-background") != g_background.get())
                Rml::Factory::RegisterDecoratorInstancer("weft-background", g_background.get());

            Rml::DecoratorDeclarationList declarations;
            std::string value;
            const PropertySpecification& specification = Rml::StyleSheetSpecification::GetPropertySpecification();
            for (size_t i = 0; i < images.size() && i < kMaxListItems; i++)
            {
                std::string address;
                if (Address(images[i], address))
                {
                    PropertyDictionary properties;
                    SetText(properties, g_background->source, address);
                    SetText(properties, g_background->size, Cycled(sizes, i));
                    SetText(properties, g_background->position, Cycled(positions, i));
                    SetText(properties, g_background->repeat, Cycled(repeats, i));
                    declarations.list.push_back({"weft-background", g_background.get(), std::move(properties), Rml::BoxArea::Auto});
                    value += "weft-background(" + address + '|' + Cycled(sizes, i) + '|' + Cycled(positions, i) + '|' + Cycled(repeats, i) + "), ";
                }
                else if (IsGradient(images[i]))
                {
                    PropertyDictionary parsed;
                    if (!specification.ParsePropertyDeclaration(parsed, PropertyId::Decorator, images[i]))
                    {
                        Warn("'" + images[i].substr(0, 120) + "' is not understood");
                        continue;
                    }

                    const Property* property = parsed.GetProperty(PropertyId::Decorator);
                    if (property == nullptr || property->unit != Unit::DECORATOR)
                        continue;
                    const Rml::DecoratorsPtr gradients = property->Get<Rml::DecoratorsPtr>();
                    if (!gradients)
                        continue;
                    declarations.list.insert(declarations.list.end(), gradients->list.begin(), gradients->list.end());
                    value += images[i] + ", ";
                }
            }

            key += std::to_string(decorator.priority) + value + (image.property->source ? image.property->source->path : std::string());
            if (declarations.list.empty())
                result = Property(Rml::DecoratorsPtr(), Unit::DECORATOR);
            else
            {
                declarations.value = value;
                result = Property(Rml::DecoratorsPtr(Rml::MakeShared<Rml::DecoratorDeclarationList>(std::move(declarations))), Unit::DECORATOR);
            }

            result.source = image.property->source;
            result.writer = image.property->writer;
            result.writer_is_final = true;
            key += ';' + std::to_string(result.writer);
            return true;
        }

        // ---- Selectors ----

        struct Compound
        {
            char combinator = 0; // before it: ' ', '>', '+' or '~'; 0 for the first
            std::string text;
        };

        std::vector<Compound> Compounds(const std::string& selector)
        {
            std::vector<Compound> compounds;
            int depth = 0;
            char quote = 0, combinator = 0;
            std::string text;
            auto submit = [&] {
                if (!text.empty())
                {
                    compounds.push_back({compounds.empty() ? (char)0 : combinator == 0 ? ' ' : combinator, text});
                    text.clear();
                    combinator = 0;
                }
            };
            for (size_t i = 0; i < selector.size(); i++)
            {
                const char c = selector[i];
                if (c == '\\' && i + 1 < selector.size())
                {
                    text += c;
                    text += selector[++i];
                    continue;
                }

                if (quote != 0)
                    quote = c == quote ? 0 : quote;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(' || c == '[')
                    depth++;
                else if (c == ')' || c == ']')
                    depth--;
                else if (depth <= 0 && (IsSpace(c) || c == '>' || c == '+' || c == '~'))
                {
                    submit();
                    if (!IsSpace(c))
                        combinator = c;
                    continue;
                }

                text += c;
            }

            submit();
            return compounds;
        }

        std::string Written(const std::vector<Compound>& compounds)
        {
            std::string result;
            for (const Compound& compound : compounds)
            {
                if (compound.combinator == ' ')
                    result += ' ';
                else if (compound.combinator != 0)
                    result += std::string(" ") + compound.combinator + " ";
                result += compound.text;
            }

            return result;
        }

        // A compound selector taken apart: its type, and the rest in the pieces that begin with '.', '#', ':' and '['.
        void Pieces(const std::string& compound, std::string& type, std::vector<std::string>& pieces)
        {
            // Where the piece that goes on at `from` ends.
            auto end = [&](size_t from) {
                int depth = 0;
                char quote = 0;
                size_t j = from;
                for (; j < compound.size(); j++)
                {
                    const char c = compound[j];
                    if (c == '\\')
                    {
                        j++;
                        continue;
                    }

                    if (quote != 0)
                        quote = c == quote ? 0 : quote;
                    else if (c == '"' || c == '\'')
                        quote = c;
                    else if (depth == 0 && (c == '.' || c == '#' || c == ':' || c == '['))
                        break;
                    else if (c == '(' || c == '[')
                        depth++;
                    else if (c == ')' || c == ']')
                        depth--;
                }

                return std::min(j, compound.size());
            };

            size_t i = 0;
            if (!compound.empty() && compound[0] != '.' && compound[0] != '#' && compound[0] != ':' && compound[0] != '[')
            {
                i = end(0);
                type = compound.substr(0, i);
            }

            while (i < compound.size())
            {
                size_t stop;
                if (compound[i] == '[')
                {
                    char quote = 0;
                    for (stop = i + 1; stop < compound.size(); stop++)
                    {
                        const char c = compound[stop];
                        if (c == '\\')
                            stop++;
                        else if (quote != 0)
                            quote = c == quote ? 0 : quote;
                        else if (c == '"' || c == '\'')
                            quote = c;
                        else if (c == ']')
                            break;
                    }

                    stop = std::min(stop + 1, compound.size());
                }
                else
                    stop = end(i + (compound.compare(i, 2, "::") == 0 ? 2 : 1));
                pieces.push_back(compound.substr(i, stop - i));
                i = stop;
            }
        }

        // The specificity of one selector in RmlUi's units. As a browser counts it, or (`written`) as RmlUi counts what it reads: it keeps one id of
        // a compound selector, and takes "::a" for a pseudo-class. :not() is the same in both, since RmlUi asks here (StyleSheetFactory).
        long long Weigh(const std::string& selector, bool written)
        {
            long long weight = 0;
            for (const Compound& compound : Compounds(selector))
            {
                std::string type;
                std::vector<std::string> pieces;
                Pieces(compound.text, type, pieces);
                weight += type.empty() || type == "*" ? 0 : 10'000;
                bool id = false;
                for (const std::string& piece : pieces)
                {
                    if (piece[0] == '#')
                    {
                        weight += written && id ? 0 : 1'000'000;
                        id = true;
                        continue;
                    }

                    const std::string lower = Lowered(piece);
                    if (StartsWith(lower, ":where("))
                        continue;
                    if ((StartsWith(lower, ":not(") || StartsWith(lower, ":is(")) && EndsWith(lower, ")"))
                    {
                        const size_t open = piece.find('(');
                        long long most = 0;
                        for (const std::string& argument : Split(piece.substr(open + 1, piece.size() - open - 2), ','))
                            most = std::max(most, Weigh(argument, false));
                        weight += most;
                        continue;
                    }

                    weight += !written && StartsWith(lower, "::") ? 10'000 : 100'000;
                }
            }

            return std::min<long long>(weight, kMaxSelectorSpecificity);
        }

        std::string Written(const std::string& type, const std::vector<std::string>& pieces)
        {
            std::string result = type;
            for (const std::string& piece : pieces)
                result += piece;
            return result.empty() ? "*" : result;
        }

        // Writes out one :is() or :where(). False when there is none; `failed` when it cannot be done.
        bool Expand(const Selector& selector, std::vector<Selector>& into, bool& failed)
        {
            const std::vector<Compound> compounds = Compounds(selector.text);
            for (size_t c = 0; c < compounds.size(); c++)
            {
                std::string type;
                std::vector<std::string> pieces;
                Pieces(compounds[c].text, type, pieces);
                for (size_t p = 0; p < pieces.size(); p++)
                {
                    const std::string lower = Lowered(pieces[p]);
                    if ((!StartsWith(lower, ":where(") && !StartsWith(lower, ":is(")) || !EndsWith(lower, ")"))
                        continue;
                    const size_t open = pieces[p].find('(');
                    for (const std::string& argument : Split(pieces[p].substr(open + 1, pieces[p].size() - open - 2), ','))
                    {
                        if (Compounds(argument).size() != 1 || into.size() > kMaxAlternatives)
                        {
                            failed = true;
                            return true;
                        }

                        std::string otherType;
                        std::vector<std::string> otherPieces;
                        Pieces(argument, otherType, otherPieces);
                        if (!type.empty() && type != "*" && !otherType.empty() && otherType != "*" && type != otherType)
                            continue; // never matches
                        std::vector<std::string> merged = pieces;
                        merged.erase(merged.begin() + (std::ptrdiff_t)p);
                        merged.insert(merged.end(), otherPieces.begin(), otherPieces.end());
                        // RmlUi keeps one id of a compound selector: two different ones match nothing.
                        std::string first;
                        const bool twoIds = std::any_of(merged.begin(), merged.end(), [&](const std::string& piece) {
                            if (piece[0] != '#')
                                return false;
                            if (first.empty())
                                first = piece;
                            return piece != first;
                        });
                        if (twoIds)
                            continue;
                        std::vector<Compound> copy = compounds;
                        copy[c].text = Written(type.empty() || type == "*" ? otherType : type, merged);
                        into.push_back({Written(copy), 0, false});
                    }

                    return true;
                }
            }

            return false;
        }

        // html and :root are the body. `specificity` of the result is what is to be added to RmlUi's own, so that it is `browser`, that of the selector
        // as written in the sheet.
        Selector Rooted(const Selector& selector, long long browser)
        {
            std::vector<Compound> compounds = Compounds(selector.text);
            Selector result{"", 0, false};
            bool previousRoot = false;
            std::vector<Compound> kept;
            for (Compound& compound : compounds)
            {
                std::string type;
                std::vector<std::string> pieces;
                Pieces(compound.text, type, pieces);
                const bool html = Lowered(type) == "html";
                bool root = false;
                for (size_t p = pieces.size(); p-- > 0;)
                    if (Lowered(pieces[p]) == ":root")
                    {
                        root = true;
                        pieces.erase(pieces.begin() + (std::ptrdiff_t)p);
                    }

                // "html body" is one element here.
                if (previousRoot && Lowered(type) == "body" && (compound.combinator == ' ' || compound.combinator == '>'))
                {
                    std::string rootType;
                    std::vector<std::string> rootPieces;
                    Pieces(kept.back().text, rootType, rootPieces);
                    pieces.insert(pieces.end(), rootPieces.begin(), rootPieces.end());
                    compound.combinator = kept.back().combinator;
                    compound.text = Written("body", pieces);
                    kept.back() = compound;
                    previousRoot = false;
                    continue;
                }

                previousRoot = html || root;
                if (html || root)
                {
                    if (compounds.size() == 1)
                    {
                        // What the root declares is what the page inherits: below every rule that names the body.
                        result.root = true;
                        browser = std::max<long long>(0, browser - (html ? 10'000 : 0) - (root ? 95'000 : 0));
                    }

                    compound.text = Written("body", pieces);
                }

                kept.push_back(compound);
            }

            result.text = Written(kept);
            result.specificity = (int)(browser - Weigh(result.text, true));
            return result;
        }

        size_t g_substitutions = 0;
        int g_substitutionDepth = 0;
    }

    // ---- Warnings ----

    Place::Place(const std::string& file, int line) : previousFile(std::move(g_place.file)), previousLine(g_place.line)
    {
        g_place.file = file;
        g_place.line = line;
    }

    Place::~Place()
    {
        g_place.file = std::move(previousFile);
        g_place.line = previousLine;
    }

    void Warn(const std::string& message)
    {
        g_place.warned = true;
        // Callers may use an element tag as the source name. Bound it before retaining the key or logging it.
        const std::string file = g_place.file.substr(0, 128);
        std::string text = file;
        if (g_place.line > 0)
            text += ':' + std::to_string(g_place.line);
        std::string said = message.substr(0, kMaxWarningBytes);
        // No half of a UTF-8 character at the end.
        while (said.size() < message.size() && !said.empty() && ((unsigned char)message[said.size()] & 0xC0) == 0x80)
            said.pop_back();
        text += text.empty() ? said : ": " + said;

        std::string sheet = std::to_string(CurrentWriter()) + ' ' + file;
        if (g_warnings.size() >= kMaxWarnedSheets && g_warnings.find(sheet) == g_warnings.end())
            sheet = "<additional warning sources>";
        std::unordered_set<size_t>& logged = g_warnings[sheet];
        if (logged.find(std::hash<std::string>{}(text)) != logged.end())
            return;
        if (logged.size() >= kMaxWarningsPerSheet)
        {
            const std::string summary = (file.empty() ? std::string() : file + ": ") + "more of the warnings are not logged";
            if (!logged.insert(std::hash<std::string>{}(summary)).second)
                return;
            text = summary;
        }
        else
        {
            logged.insert(std::hash<std::string>{}(text));
        }

        if (text.size() > kMaxWarningBytes)
            text = (file.empty() ? std::string() : file + ": ") + "more of the warnings are not logged";
        Rml::Log::Message(Rml::Log::LT_WARNING, "%s", text.c_str());
    }

    // ---- Style sheet text ----

    std::string Clean(const std::string& text, const std::string& file, int firstLine)
    {
        if (text.size() > kMaxSheetBytes)
        {
            Place place(file, 0);
            Warn("the style sheet is larger than 2 MiB and is not read");
            return std::string();
        }

        return Cleaner(text, file, firstLine).Sheet();
    }

    std::string CleanDeclarations(const std::string& text, const std::string& file)
    {
        if (text.size() > kMaxDeclarationBytes)
        {
            Place place(file, 0);
            Warn("the style is larger than 64 KiB and is not read");
            return std::string();
        }

        return Cleaner(text, file, 0).Declarations();
    }

    void ReadBlock(const std::string& text, size_t& position, int& line, const std::string& file, const std::function<bool(const std::string&, const std::string&)>& declare)
    {
        std::string declaration;
        bool blank = true;
        int first = line;
        auto submit = [&] {
            const std::string_view trimmed = Trim(declaration);
            if (!trimmed.empty())
            {
                const size_t colon = trimmed.find(':');
                const std::string name = Unescaped(Trim(trimmed.substr(0, colon)));
                const std::string value(colon == std::string_view::npos ? std::string_view() : Trim(trimmed.substr(colon + 1)));
                Place place(file, first);
                g_place.warned = false;
                if (colon == std::string_view::npos || name.empty())
                    Warn("'" + std::string(trimmed.substr(0, 80)) + "' is no declaration");
                else if (!declare(name, value) && !g_place.warned)
                    Warn("'" + name.substr(0, 80) + ": " + value.substr(0, 200) + "' is not understood");
            }

            declaration.clear();
            blank = true;
        };

        while (position < text.size())
        {
            const char c = text[position++];
            if (c == kClose)
                break;
            if (c == kEnd)
            {
                submit();
                continue;
            }

            if (blank && !IsSpace(c))
            {
                blank = false;
                first = line;
            }

            if (c == '\n')
                line++;
            declaration += c;
        }

        submit();
    }

    // ---- Selectors ----

    int Specificity(const std::string& selectors)
    {
        long long most = 0;
        for (const std::string& selector : Split(selectors, ','))
            most = std::max(most, Weigh(UnescapedNames(selector), false));
        return (int)most;
    }

    std::vector<Selector> ReadSelector(const std::string& selector)
    {
        std::vector<Selector> result;
        const std::string read = UnescapedNames(selector);
        const std::string trimmed(Trim(read));
        if (trimmed.empty())
            return result;
        const std::string lowered = Lowered(trimmed);
        for (const char* element : {"::before", "::after", "::first-line", "::first-letter", "::marker"})
            if (lowered.find(element) != std::string::npos)
                Warn(std::string("'") + element + "' is not supported");
        if (trimmed.size() > kMaxSelectorBytes || Compounds(trimmed).size() > kMaxCompounds)
        {
            Warn("a selector is too long and is left out");
            return result;
        }

        // Every way :is() and :where() are written out weighs what the selector does.
        const long long browser = Weigh(trimmed, false);
        std::vector<Selector> pending = {{trimmed, 0, false}};
        size_t made = 0;
        while (!pending.empty())
        {
            const Selector next = std::move(pending.back());
            pending.pop_back();
            bool failed = false;
            std::vector<Selector> expanded;
            if (!Expand(next, expanded, failed))
            {
                result.push_back(Rooted(next, browser));
                continue;
            }

            made += expanded.size();
            if (failed || made > kMaxAlternatives)
            {
                Warn("':is()' and ':where()' take a few simple selectors only: '" + trimmed + "' is left out");
                return {};
            }

            pending.insert(pending.end(), expanded.rbegin(), expanded.rend());
        }

        return result;
    }

    bool WithinRuleLimit(size_t selectors, size_t declarations)
    {
        if (selectors == 0)
            g_declarations = 0;
        g_declarations += declarations;
        if (selectors < kMaxSelectors && g_declarations <= kMaxImportedDeclarations)
            return true;
        Warn(selectors < kMaxSelectors ? "the selectors of the style sheet take more than 262144 declarations: the rest is left out"
                                       : "the style sheet has more than 8192 selectors: the rest is left out");
        return false;
    }

    void AddRootFontSize(PropertyDictionary& properties)
    {
        if (const Property* size = properties.GetProperty(PropertyId::FontSize))
            properties.SetProperty(g_ids.rootFontSize, Property(*size));
    }

    // ---- Declarations and values ----

    void RegisterProperties()
    {
        g_warnings.clear();
        g_background.reset(); // its parsers belong to the specification that is new
        auto add = [](const std::string& name, const char* initial, const char* parser) {
            return Rml::StyleSheetSpecification::RegisterProperty(name, initial, false, false).AddParser(parser).GetId();
        };
        for (int side = 0; side < 4; side++)
        {
            g_ids.style[side] = Rml::StyleSheetSpecification::RegisterProperty(std::string("border-") + kSides[side] + "-style", "auto", false, true)
                                    .AddParser("keyword", "auto=0, none=1, hidden=1, solid=2, dashed=2, dotted=2, double=2, groove=2, ridge=2, inset=2, outset=2")
                                    .GetId();
        }

        Rml::StyleSheetSpecification::RegisterShorthand("border-style", "border-top-style, border-right-style, border-bottom-style, border-left-style",
            Rml::ShorthandType::Box);
        g_ids.image = add("background-image", "", "string");
        g_ids.position = add("background-position", "", "string");
        g_ids.size = add("background-size", "", "string");
        g_ids.repeat = add("background-repeat", "", "string");
        g_ids.transitionProperty = add("transition-property", "", "string");
        g_ids.transitionDuration = add("transition-duration", "", "string");
        g_ids.transitionDelay = add("transition-delay", "", "string");
        g_ids.transitionTiming = add("transition-timing-function", "", "string");
        g_ids.animationName = add("animation-name", "", "string");
        g_ids.animationDuration = add("animation-duration", "", "string");
        g_ids.animationDelay = add("animation-delay", "", "string");
        g_ids.animationTiming = add("animation-timing-function", "", "string");
        g_ids.animationCount = add("animation-iteration-count", "", "string");
        g_ids.animationDirection = add("animation-direction", "", "string");
        g_ids.animationPlay = add("animation-play-state", "", "string");
        g_ids.animationFill = add("animation-fill-mode", "", "string");
        g_ids.rootFontSize = add("-weft-root-font-size", "0px", "length_percent");
    }

    bool Declare(const PropertySpecification& specification, PropertyDictionary& dictionary, const std::string& name, const std::string& value)
    {
        const std::string read = UnescapedNames(value);
        std::string_view trimmed = Trim(read);
        bool important = false;
        if (const size_t bang = trimmed.rfind('!'); bang != std::string_view::npos && Lowered(Trim(trimmed.substr(bang + 1))) == "important")
        {
            important = true;
            trimmed = Trim(trimmed.substr(0, bang));
        }

        const bool custom = StartsWith(name, "--");
        const std::string key = custom ? name : Lowered(name);
        Declaration declaration{specification, {}, {}};
        const std::string text(trimmed);
        if (text.empty())
        {
            // An ordinary property is left as it is, without a word: the engine's own written-out styles may say `background-image: `.
            if (!custom)
                return true;
            declaration.out.SetCustomProperty(key, Property(Rml::String(), Unit::VAR_EXPRESSION));
        }
        else if (custom ? !specification.ParsePropertyDeclaration(declaration.out, key, text) : !Declared(declaration, key, text))
            return false;

        const int flags = important ? kImportant : -1;
        // What is there and ranks higher stays: an important declaration before a plain one of the same block.
        auto stays = [&](const Property* existing) { return existing != nullptr && Rank(existing->specificity) > Rank(flags); };
        for (PropertyId id : declaration.resets)
            if (!stays(dictionary.GetProperty(id)))
                dictionary.RemoveProperty(id);
        for (const auto& [id, property] : declaration.out.GetProperties())
        {
            if (stays(dictionary.GetProperty(id)))
                continue;
            Property copy = property;
            copy.specificity = flags;
            dictionary.SetProperty(id, copy);
        }

        for (const auto& [customName, property] : declaration.out.GetCustomProperties())
        {
            if (stays(dictionary.GetCustomProperty(customName)))
                continue;
            Property copy = property;
            copy.specificity = flags;
            dictionary.SetCustomProperty(customName, copy);
        }

        for (const auto& [id, property] : declaration.out.GetVarShorthands())
        {
            if (stays(dictionary.GetVarShorthand(id)))
                continue;
            Property copy = property;
            copy.specificity = flags;
            dictionary.SetVarShorthand(id, copy);
        }

        return true;
    }

    std::vector<PropertyId> Resets(const std::string& name, const std::string& value) { return ResetsOf(Lowered(name), value); }

    bool NamesImages(const PropertyDictionary& properties) { return properties.GetProperty(g_ids.image) != nullptr; }

    Keyword ReadKeyword(PropertyId id, const std::string& value)
    {
        const std::string word = Lowered(Trim(value));
        const Rml::PropertyDefinition* definition = Rml::StyleSheetSpecification::GetProperty(id);
        const bool inherited = definition != nullptr && definition->IsInherited();
        if (word == "inherit" || (inherited && (word == "unset" || word == "revert")))
            return Keyword::Inherit;
        if (word == "initial" || word == "unset" || word == "revert")
            return Keyword::Initial;
        if (word == "currentcolor"
            && (IsBorderColour(id) || id == PropertyId::Color || id == PropertyId::BackgroundColor || id == PropertyId::ImageColor || id == PropertyId::CaretColor))
            return Keyword::CurrentColour;
        return Keyword::None;
    }

    Property Initial(PropertyId id)
    {
        if (IsBorderColour(id))
            return CurrentColourProperty();
        if (std::find(std::begin(g_ids.style), std::end(g_ids.style), id) != std::end(g_ids.style))
            return Property((int)kNone, Unit::KEYWORD);
        if (const char* text = InitialText(id))
            return Property(Rml::String(text), Unit::STRING);
        const Rml::PropertyDefinition* definition = Rml::StyleSheetSpecification::GetProperty(id);
        return definition != nullptr && definition->GetDefaultValue() != nullptr ? *definition->GetDefaultValue() : Property();
    }

    bool DeclareKeyword(PropertyDictionary& dictionary, ShorthandId id, const std::string& value)
    {
        const std::string word = Lowered(Trim(value));
        if (word != "inherit" && word != "initial" && word != "unset" && word != "revert")
            return false;
        for (PropertyId longhand : Rml::StyleSheetSpecification::GetShorthandUnderlyingProperties(id))
        {
            if (ReadKeyword(longhand, word) == Keyword::Inherit)
                SetMarker(dictionary, longhand, "inherit");
            else
                dictionary.SetProperty(longhand, Initial(longhand));
        }

        return true;
    }

    int DeclareShorthand(const PropertySpecification& specification, PropertyDictionary& dictionary, ShorthandId id, const std::string& value)
    {
        const std::string name = Rml::StyleSheetSpecification::GetShorthandName(id);
        if (name == "border")
        {
            Border border;
            if (!ReadBorder(specification, value, border))
                return 0;
            for (int side = 0; side < 4; side++)
                if (!SetBorder(specification, dictionary, side, border))
                    return 0;
            return 1;
        }
        for (int side = 0; side < 4; side++)
        {
            if (name == std::string("border-") + kSides[side])
            {
                Border border;
                return ReadBorder(specification, value, border) && SetBorder(specification, dictionary, side, border);
            }
        }
        if (name == "border-style")
        {
            return Box(Split(Lowered(value), ' '), [&](int side, const std::string& word) {
                BorderStyle style;
                if (!IsStyleWord(word, style))
                    return false;
                SetStyle(dictionary, side, style);
                return true;
            });
        }
        if (name == "border-width")
            return Box(Split(value, ' '), [&](int side, const std::string& width) { return Set(specification, dictionary, kBorderWidths[side], WidthWord(Lowered(width))); });
        if (name == "border-color")
            return Box(Split(value, ' '), [&](int side, const std::string& colour) { return SetColour(specification, dictionary, kBorderColours[side], colour); });
        if (name == "background")
            return Background(specification, dictionary, value);
        if (name == "font")
            return Font(specification, dictionary, value) ? 1 : -1;
        return -1;
    }

    bool Prepare(const std::string& value, std::string& prepared)
    {
        prepared = value;
        // A quarter millimetre, which RmlUi does not count in.
        if (value.size() > 1 && Lower(value.back()) == 'q')
        {
            double number = 0;
            std::string unit;
            if (ParseNumber(value, number, unit) && unit == "q")
                prepared = Number(number / 4) + "mm";
        }

        std::string name, out;
        size_t inside = 0, from = 0;
        for (size_t at = FindMath(prepared, from, name, inside); at != std::string::npos; at = FindMath(prepared, from, name, inside))
        {
            Math math{std::string_view(prepared).substr(inside)};
            Quantity quantity;
            if (!math.Function(name, quantity, 0) || !std::isfinite(quantity.value))
            {
                if (math.mixed)
                    Warn("'" + value.substr(0, 200) + "' mixes units, which calc() does not support yet");
                return false;
            }

            // Without a px among them physical units stay physical: they grow with the display's scale, as one of them alone does.
            if (quantity.unit == "px" && math.physical && !math.pixels)
                quantity = {quantity.value / 96, "in"};
            out.append(prepared, from, at - from);
            out += Number(quantity.value) + quantity.unit;
            from = inside + math.at;
        }

        if (from > 0)
        {
            out.append(prepared, from, std::string::npos);
            prepared = std::move(out);
        }

        return true;
    }

    void Limit(Rml::Property& property)
    {
        if (!Rml::Any(property.unit & Rml::Unit::NUMERIC) || property.value.GetType() != Rml::Variant::FLOAT)
            return;
        // What a browser holds a length to. Layout and drawing count pixels in an int, which a number like 1e999 does not fit.
        constexpr float kLargest = 33554432;
        const float number = property.value.Get<float>();
        if (!(std::abs(number) <= kLargest))
            property.value = std::isnan(number) ? 0.0f : std::copysign(kLargest, number);
    }

    bool ParseColour(Rml::Colourb& colour, const std::string& value)
    {
        Rgba rgba;
        if (value.size() > 4096 || !Colour(value, rgba, 0))
            return false;
        auto byte = [](double channel) { return (Rml::byte)std::lround(std::clamp(std::isfinite(channel) ? channel : 0.0, 0.0, 1.0) * 255); };
        colour = Rml::Colourb(byte(rgba.r), byte(rgba.g), byte(rgba.b), byte(rgba.a));
        return true;
    }

    bool ParseTransitions(Property& property, const std::string& value)
    {
        const std::vector<std::string> items = Split(value, ',');
        if (items.empty() || items.size() > kMaxListItems)
            return false;
        std::vector<Rml::Transition> read;
        for (const std::string& item : items)
        {
            Rml::Transition transition;
            transition.tween = EaseTween();
            Rml::PropertyIdSet ids;
            bool all = false, named = false, none = false, factor = false;
            int times = 0;
            for (const std::string& word : Split(item, ' '))
            {
                float seconds = 0;
                double number = 0;
                std::string unit;
                Rml::Tween tween;
                if (Lowered(word) == "none")
                    none = true;
                else if (Lowered(word) == "all")
                    all = true;
                else if (Time(word, seconds) && times < 2)
                {
                    // A delay may be negative, a duration may not.
                    if (times == 0 && seconds < 0)
                        return false;
                    (times++ == 0 ? transition.duration : transition.delay) = seconds;
                }
                else if (ParseNumber(word, number, unit) && unit.empty() && !factor && number >= 0 && number <= 1)
                {
                    transition.reverse_adjustment_factor = (float)number;
                    factor = true;
                }
                else if (Easing(word, tween))
                    transition.tween = tween;
                else if (IsName(word[0]) && !IsDigit(word[0]) && word.find('(') == std::string::npos)
                {
                    named = true;
                    if (!PropertyIds(word, ids))
                        Warn("there is no transition of '" + word + "'");
                }
                else
                    return false;
            }

            if (none)
            {
                if (items.size() > 1 || named || all)
                    return false;
                property = Property(Rml::TransitionList{true, false, {}}, Unit::TRANSITION);
                return true;
            }

            CheckDelay(transition.delay);
            if (!named || all)
            {
                transition.id = PropertyId::Invalid;
                read.push_back(transition);
                continue;
            }

            for (PropertyId id : ids)
            {
                transition.id = id;
                read.push_back(transition);
            }
        }

        property = Property(Transitions(read), Unit::TRANSITION);
        return true;
    }

    bool ParseAnimations(Property& property, const std::string& value)
    {
        const std::vector<std::string> items = Split(value, ',');
        if (items.empty() || items.size() > kMaxListItems)
            return false;
        Rml::AnimationList list;
        for (const std::string& item : items)
        {
            Rml::Animation animation;
            animation.tween = EaseTween();
            int times = 0;
            bool counted = false;
            for (const std::string& word : Split(item, ' '))
            {
                const std::string lower = Lowered(word);
                float seconds = 0;
                double number = 0;
                std::string unit;
                Rml::Tween tween;
                if (lower == "none")
                {
                    if (items.size() > 1)
                        return false;
                    property = Property(Rml::AnimationList{}, Unit::ANIMATION);
                    return true;
                }
                if (lower == "infinite" && !counted)
                {
                    animation.num_iterations = -1;
                    counted = true;
                }
                else if (lower == "alternate")
                    animation.alternate = true;
                else if (lower == "paused")
                    animation.paused = true;
                else if (lower == "normal" || lower == "running" || lower == "backwards")
                    continue;
                else if (lower == "reverse" || lower == "alternate-reverse" || lower == "forwards" || lower == "both")
                    Warn("an animation cannot be '" + lower + "'");
                else if (Time(word, seconds) && times < 2)
                {
                    if (times == 0 && seconds < 0)
                        return false;
                    (times++ == 0 ? animation.duration : animation.delay) = seconds;
                }
                else if (ParseNumber(word, number, unit) && unit.empty() && !counted && number >= 0)
                {
                    animation.num_iterations = (int)std::lround(std::min(number, 1e9));
                    counted = true;
                }
                else if (Easing(word, tween))
                    animation.tween = tween;
                else if (animation.name.empty() && word.find('(') == std::string::npos && !IsDigit(word[0]))
                    animation.name = Unquoted(word);
                else
                    return false;
            }

            if (animation.name.empty())
                return false;
            CheckDelay(animation.delay);
            if (animation.duration > 0 && animation.num_iterations != 0)
                list.push_back(std::move(animation));
        }

        property = Property(std::move(list), Unit::ANIMATION);
        return true;
    }

    float Ease(bool steps, const float* curve, float t)
    {
        if (steps)
        {
            const float count = curve[0];
            const int kind = (int)curve[1];
            float step = std::floor(t * count);
            if (kind == 1 || kind == 3)
                step += 1;
            const float jumps = kind == 2 ? count - 1 : kind == 3 ? count + 1 : count;
            return std::clamp(step, 0.f, jumps) / jumps;
        }

        if (t <= 0 || t >= 1)
            return std::clamp(t, 0.f, 1.f);
        auto at = [](float a, float b, float s) { return 3 * (1 - s) * (1 - s) * s * a + 3 * (1 - s) * s * s * b + s * s * s; };
        // x goes up with s: halve until it is at t.
        float low = 0, high = 1, s = t;
        for (int i = 0; i < 40; i++)
        {
            s = (low + high) * 0.5f;
            (at(curve[0], curve[2], s) < t ? low : high) = s;
        }

        return at(curve[1], curve[3], s);
    }

    std::string EasingName(bool steps, const float* curve)
    {
        if (!steps)
            return "cubic-bezier(" + Number(curve[0]) + "," + Number(curve[1]) + "," + Number(curve[2]) + "," + Number(curve[3]) + ")";
        static const char* const kKinds[] = {"end", "start", "jump-none", "jump-both"};
        return "steps(" + Number(curve[0]) + "," + kKinds[std::clamp((int)curve[1], 0, 3)] + ")";
    }

    // ---- The cascade ----

    bool IsInherit(const Property& property)
    {
        return property.unit == Unit::UNKNOWN && property.value.GetType() == Rml::Variant::STRING && property.value.GetReference<Rml::String>() == "inherit";
    }

    bool IsCurrentColour(const Property& property)
    {
        return property.unit == Unit::UNKNOWN && property.value.GetType() == Rml::Variant::STRING && property.value.GetReference<Rml::String>() == "currentcolor";
    }

    bool IsBorderColour(PropertyId id)
    {
        return id == PropertyId::BorderTopColor || id == PropertyId::BorderRightColor || id == PropertyId::BorderBottomColor || id == PropertyId::BorderLeftColor;
    }

    const Property& CurrentColourProperty()
    {
        static const Property current(Rml::String("currentcolor"), Unit::UNKNOWN);
        return current;
    }

    bool Compose(PropertyId id, const Sources& sources, Property& result, std::string& key)
    {
        key.clear();
        const bool composed = id == PropertyId::Transition ? ComposeTransition(sources, result, key)
            : id == PropertyId::Animation                  ? ComposeAnimation(sources, result, key)
            : id == PropertyId::Decorator                  ? ComposeDecorator(sources, result, key)
                                                           : false;
        if (composed)
            result.definition = Rml::StyleSheetSpecification::GetProperty(id);
        return composed;
    }

    uint32_t WriterOf(const Property& property, const Rml::Element& element)
    {
        if (property.writer_is_final)
            return property.writer;
        const Rml::ElementDocument* document = element.GetOwnerDocument();
        if (property.source && document != nullptr)
            return BothWriters(document->writers.files, property.writer);
        return property.writer != 0 ? property.writer : element.writers.files;
    }

    void FinishValues(Rml::Element* element, Rml::Style::ComputedValues& values, Rml::PropertyIdSet& dirty, const Rml::PropertyIdSet& currentColours)
    {
        Rml::ElementStyle* style = element->GetStyle();
        using SetWidth = void (Rml::Style::ComputedValues::*)(int16_t);
        using SetColourValue = void (Rml::Style::ComputedValues::*)(Rml::Colourb);
        const SetWidth widths[4] = {&Rml::Style::ComputedValues::border_top_width, &Rml::Style::ComputedValues::border_right_width,
            &Rml::Style::ComputedValues::border_bottom_width, &Rml::Style::ComputedValues::border_left_width};
        const SetColourValue colours[4] = {&Rml::Style::ComputedValues::border_top_color, &Rml::Style::ComputedValues::border_right_color,
            &Rml::Style::ComputedValues::border_bottom_color, &Rml::Style::ComputedValues::border_left_color};
        const bool colourChanged = dirty.Contains(PropertyId::Color);

        for (int side = 0; side < 4; side++)
        {
            const Property* declared = style->GetLocalPropertyWithResolvedVariables(g_ids.style[side]);
            const int kind = declared != nullptr && declared->unit == Unit::KEYWORD ? declared->Get<int>() : kAuto;
            if (kind == kNone)
                (values.*widths[side])(0);
            else if (kind == kSolid && style->GetLocalProperty(kBorderWidths[side]) == nullptr)
                (values.*widths[side])(3);
            if (dirty.Contains(g_ids.style[side]))
                dirty.Insert(kBorderWidths[side]);

            // Without a colour of its own a border has that of the text.
            const Property* colour = style->GetLocalProperty(kBorderColours[side]);
            const Rml::Element* parent = element->GetParentNode();
            const bool current_colour = colour == nullptr || IsCurrentColour(*colour) || currentColours.Contains(kBorderColours[side])
                || (IsInherit(*colour) && (parent == nullptr || const_cast<Rml::Element*>(parent)->GetLocalProperty(kBorderColours[side]) == nullptr));
            if (current_colour)
            {
                (values.*colours[side])(values.color());
                if (colourChanged)
                    dirty.Insert(kBorderColours[side]);
            }
        }

        auto current = [&](PropertyId id, SetColourValue set) {
            const Property* property = style->GetLocalProperty(id);
            if (!currentColours.Contains(id) && (property == nullptr || !IsCurrentColour(*property)))
                return;
            if (set != nullptr)
                (values.*set)(values.color());
            if (colourChanged)
                dirty.Insert(id);
        };
        current(PropertyId::BackgroundColor, &Rml::Style::ComputedValues::background_color);
        current(PropertyId::ImageColor, &Rml::Style::ComputedValues::image_color);
        current(PropertyId::CaretColor, nullptr);
    }

    float RootFontSize(Rml::Element* element, float dpRatio, Rml::Vector2f viewport)
    {
        const Property* property = element->GetStyle()->GetLocalPropertyWithResolvedVariables(g_ids.rootFontSize);
        if (property == nullptr || !Rml::Any(property->unit & Unit::NUMERIC))
            return 0;
        const Rml::NumericValue value = property->GetNumericValue();
        // The root has nothing above it: relative sizes count from the 16px of CSS.
        constexpr float kInitial = 16;
        switch (value.unit)
        {
        case Unit::PERCENT: return value.number * 0.01f * kInitial;
        case Unit::EM:
        case Unit::REM: return value.number * kInitial;
        case Unit::DP: return value.number * dpRatio;
        case Unit::VW: return value.number * viewport.x * 0.01f;
        case Unit::VH: return value.number * viewport.y * 0.01f;
        case Unit::VMIN: return value.number * std::min(viewport.x, viewport.y) * 0.01f;
        case Unit::VMAX: return value.number * std::max(viewport.x, viewport.y) * 0.01f;
        case Unit::PX: return value.number;
        default: return 0;
        }
    }

    bool IsFontSizeOfRoot(Rml::Element* element)
    {
        const Property* size = element->GetStyle()->GetLocalProperty(PropertyId::FontSize);
        const Property* root = element->GetStyle()->GetLocalProperty(g_ids.rootFontSize);
        return size != nullptr && root != nullptr && size->specificity == root->specificity && *size == *root;
    }

    Rml::FontFaceHandle FontFace(const std::string& families, Rml::Style::FontStyle style, Rml::Style::FontWeight weight, int size)
    {
        Rml::FontEngineInterface* fonts = Rml::GetFontEngineInterface();
        static const std::unordered_set<std::string> kGeneric = {"serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "ui-serif", "ui-sans-serif",
            "ui-monospace", "ui-rounded", "math", "emoji"};
        for (const std::string& family : Split(families, ','))
        {
            std::string name = Unquoted(family);
            if (kGeneric.count(name) != 0)
                name = "inter";
            if (const Rml::FontFaceHandle handle = fonts->GetFontFaceHandle(name, style, weight, size))
                return handle;
        }

        if (families.empty())
            return 0;
        const Rml::FontFaceHandle handle = fonts->GetFontFaceHandle("inter", style, weight, size);
        if (handle != 0)
        {
            Place place("", 0);
            Warn("the font '" + families.substr(0, 200) + "' is not loaded");
        }

        return handle;
    }

    // ---- var() ----

    Substitution::Substitution()
    {
        if (g_substitutionDepth++ == 0)
            g_substitutions = 0;
        g_substitutions++;
    }

    Substitution::~Substitution() { g_substitutionDepth--; }

    bool Substitution::Allows(size_t length) const { return g_substitutions <= kMaxSubstitutions && g_substitutionDepth <= 64 && length <= kMaxSubstitutedBytes; }
}
