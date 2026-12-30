#pragma once

#include <cstddef>
#include <string>
#include <vector>

namespace Rml
{
    class Element;
    class ElementDocument;
    class Stream;
}

// HTML pages. lexbor reads them as a browser does, and the elements of RmlUi are made from what it finds (weft_html.cpp). Our patch of RmlUi calls in here.
namespace weft
{
    // Fills a new document from a stream that holds an HTML page. False when the page is over a limit; the log says which.
    bool ReadHtmlDocument(Rml::ElementDocument& document, Rml::Stream& stream);

    // Puts what `html` says into an element.
    void ReadHtmlInside(Rml::Element& parent, const std::string& html);

    // True while elements are made from a page. What changes then (the option a <select> begins with) is no event for the page's scripts, as in a browser.
    bool IsReadingHtml();

    // Of the scripts that the document is about to be given: how many run at once (those of the <head>; the rest run when the page is built), and which of them, in their order, are JavaScript and not
    // Luau (weft_rmlui.cpp).
    void SetScripts(Rml::ElementDocument& document, size_t early, std::vector<bool> javascript);
}
