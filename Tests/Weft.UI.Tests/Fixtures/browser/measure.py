#!/usr/bin/env python3
"""Regenerates expected.json: where a browser puts every element with an id of the pages beside this file.

Run it after a page changes: python3 -I measure.py (Chromium on PATH). The browser is given the engine's base style sheet and font, so that
only the layout differs."""

import json
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile

HERE = pathlib.Path(__file__).resolve().parent
UI = HERE.parents[3] / "Source" / "Weft.UI"
WIDTH, HEIGHT = 800, 600


def base_style():
    faces = "".join(
        f'@font-face {{ font-family: Inter; src: url("{(UI / "Fonts" / file).as_uri()}"); font-weight: {weight}; font-style: {style}; }}\n'
        for file, weight, style in (("Inter-Regular.ttf", "normal", "normal"), ("Inter-Bold.ttf", "bold", "normal"), ("Inter-Italic.ttf", "normal", "italic")))
    # html and body are one element in the engine, without the margin that a browser gives body. Its controls have no look of the system, and
    # inherit the line height; its input carries its type as a class; its scroll bars are as wide as the base sheet says.
    # No page scrolls here (the root is the body, which fills the view), so the browser draws no bar for the page either.
    plain = ("html { height: 100%; overflow: hidden; } body { margin: 0; }\n"
             "button, input, select, textarea { appearance: none; margin: 0; border: 0 solid; padding: 0; line-height: inherit; }\n"
             "::-webkit-scrollbar { width: 12px; height: 12px; }\n")
    sheet = re.sub(r"input\.(text|password|number|submit|button)", r"input[type=\1]", (UI / "ui_base.css").read_text())
    return faces + plain + sheet


def measure(browser, page, folder):
    script = (f"<script>document.fonts.ready.then(() => {{ const out = {{ __view: [innerWidth, innerHeight] }};"
              "for (const e of document.querySelectorAll('[id]')) { const r = e.getBoundingClientRect(); out[e.id] = [r.x, r.y, r.width, r.height]; }"
              "const pre = document.createElement('pre'); pre.id = '__rects'; pre.textContent = JSON.stringify(out); document.body.append(pre); });</script>")
    text = page.read_text().replace("<head>", "<head>\n<style>\n" + base_style() + "</style>", 1).replace("</body>", script + "</body>", 1)
    copy = pathlib.Path(folder) / page.name
    copy.write_text(text)
    # The window is taller than the view by what a browser's own bars would take: ask for that much more.
    height = HEIGHT
    for _ in range(3):
        dom = subprocess.run(
            [browser, "--headless", "--disable-gpu", "--allow-file-access-from-files", "--virtual-time-budget=3000",
             f"--window-size={WIDTH},{height}", f"--user-data-dir={folder}/profile", "--dump-dom", copy.as_uri()],
            capture_output=True, text=True, check=True, timeout=60).stdout
        found = re.search(r'<pre id="__rects">(.*?)</pre>', dom, re.S)
        if not found:
            sys.exit(f"{page.name}: the browser gave no rectangles")
        rects = json.loads(found.group(1))
        view = rects.pop("__view")
        if view == [WIDTH, HEIGHT]:
            return {key: [round(number, 2) for number in rect] for key, rect in rects.items()}
        height += HEIGHT - view[1]
    sys.exit(f"{page.name}: the view is {view}, not {WIDTH}x{HEIGHT}")


def main():
    browser = shutil.which("chromium") or shutil.which("chromium-browser") or shutil.which("google-chrome")
    if not browser:
        sys.exit("Chromium was not found on PATH")
    with tempfile.TemporaryDirectory() as folder:
        expected = {page.name: measure(browser, page, folder) for page in sorted(HERE.glob("*.html"))}
    lines = [f'  {json.dumps(name)}: {json.dumps(rects)}' for name, rects in expected.items()]
    (HERE / "expected.json").write_text("{\n" + ",\n".join(lines) + "\n}\n")


if __name__ == "__main__":
    main()
