#!/usr/bin/env python3
"""Offline checks for the static site. Run: python tools/check_site.py [site-root].

Uses only Python's standard library. This checks structure and asset references,
not browser rendering, JavaScript execution, live indexing, or WCAG compliance.
"""

import json
import re
import sys
from collections import Counter
from html.parser import HTMLParser
from pathlib import Path
from urllib.parse import unquote, urlsplit
from xml.etree import ElementTree


# Weitere Seiten neben der Produktseite (stehen auch in der Sitemap)
SUBPAGES = ["download.html"]
VOID = set("area base br col embed hr img input link meta param source track wbr".split())
CSS_URL = re.compile(r"url\(\s*['\"]?([^'\")]+)['\"]?\s*\)", re.I)


class SiteAudit(HTMLParser):
    def __init__(self, root, page="index.html"):
        super().__init__(convert_charrefs=True)
        self.root = root
        self.page = page
        self.errors = []
        self.stack = []
        self.ids = []
        self.hashes = []
        self.assets = set()
        self.stylesheets = set()
        self.canonicals = []
        self.json_blocks = []
        self.inline_css = []
        self.h1_count = 0
        self.image_count = 0
        self.capture = None
        self.chunks = []

    def error(self, message):
        self.errors.append(message)

    def asset(self, value, origin, label):
        parsed = urlsplit(value)
        if parsed.scheme == "data":
            return None  # Embedded assets make no network request.
        if parsed.scheme or parsed.netloc:
            self.error(f"{label}: external runtime asset {value!r}")
            return None
        if not parsed.path:
            if parsed.fragment:
                self.hashes.append(unquote(parsed.fragment))
            return None
        if parsed.path.startswith("/"):
            self.error(f"{label}: root-relative asset breaks project subfolder deployment: {value!r}")
            return None
        path = (origin / unquote(parsed.path)).resolve()
        if not path.is_relative_to(self.root):
            self.error(f"{label}: asset escapes site directory: {value!r}")
        elif not path.is_file():
            self.error(f"{label}: missing asset {value!r}")
        else:
            self.assets.add(path)
            return path
        return None

    def handle_starttag(self, tag, attributes):
        attrs = dict(attributes)
        label = f"{self.page}:{self.getpos()[0]} <{tag}>"
        if tag not in VOID:
            self.stack.append(tag)
        if tag == "h1":
            self.h1_count += 1
        if "id" in attrs:
            self.ids.append(attrs["id"])
        for key in ("href", "xlink:href"):
            value = attrs.get(key, "")
            if value.startswith("#") and len(value) > 1:
                self.hashes.append(unquote(value[1:]))
        if tag == "img":
            self.image_count += 1
            if "alt" not in attrs:
                self.error(f"{label}: missing alt (empty alt is valid for decoration)")
            for key in ("width", "height"):
                if not str(attrs.get(key, "")).isdigit() or int(attrs.get(key, "0")) <= 0:
                    self.error(f"{label}: {key} must be a positive pixel dimension")
        for key in ("src", "poster"):
            if key in attrs:
                self.asset(attrs[key], self.root, label)
        if "srcset" in attrs:
            for candidate in attrs["srcset"].split(","):
                parts = candidate.strip().split()
                if parts:
                    self.asset(parts[0], self.root, label)
        if tag in ("image", "use"):
            value = attrs.get("href", attrs.get("xlink:href", ""))
            if value:
                self.asset(value, self.root, label)
        if tag == "link":
            rel = set(attrs.get("rel", "").split())
            if "canonical" in rel:
                self.canonicals.append(attrs.get("href", ""))
            if rel & {"stylesheet", "preload", "modulepreload", "icon", "apple-touch-icon"}:
                path = self.asset(attrs.get("href", ""), self.root, label)
                if path and "stylesheet" in rel:
                    self.stylesheets.add(path)
        if "style" in attrs:
            self.inline_css.append(attrs["style"])
        if tag == "style" or (tag == "script" and attrs.get("type") == "application/ld+json"):
            self.capture = tag
            self.chunks = []

    def handle_data(self, data):
        if self.capture:
            self.chunks.append(data)

    def handle_endtag(self, tag):
        if tag in VOID:
            return
        if tag == self.capture:
            target = self.inline_css if tag == "style" else self.json_blocks
            target.append("".join(self.chunks))
            self.capture = None
        if not self.stack or self.stack[-1] != tag:
            self.error(f"{self.page}:{self.getpos()[0]}: unexpected </{tag}>, open stack: {self.stack[-4:]}")
        else:
            self.stack.pop()

    def css(self, text, origin, label):
        text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
        for value in CSS_URL.findall(text):
            path = self.asset(value.strip(), origin, label)
            if path and path.suffix == ".css":
                self.stylesheets.add(path)
        for value in re.findall(r"@import\s+['\"]([^'\"]+)['\"]", text, re.I):
            path = self.asset(value, origin, label)
            if path:
                self.stylesheets.add(path)

    def finish(self):
        if self.stack:
            self.error(f"Unclosed HTML tags: {self.stack}")
        if self.h1_count != 1:
            self.error(f"Expected exactly one H1, found {self.h1_count}")
        for name, count in Counter(self.ids).items():
            if count > 1:
                self.error(f"Duplicate ID: {name!r}")
        for name in sorted(set(self.hashes) - set(self.ids)):
            self.error(f"Missing internal hash target: #{name}")
        for css in self.inline_css:
            self.css(css, self.root, "inline CSS")
        checked = set()
        while self.stylesheets - checked:
            path = next(iter(self.stylesheets - checked))
            checked.add(path)
            self.css(path.read_text(encoding="utf-8-sig"), path.parent, str(path.relative_to(self.root)))
        if len(self.canonicals) != 1:
            self.error(f"Expected one canonical link, found {len(self.canonicals)}")
        canonical = self.canonicals[0] if self.canonicals else ""
        parsed = urlsplit(canonical)
        if parsed.scheme != "https" or not parsed.netloc or parsed.fragment or parsed.query:
            self.error("Canonical must be an absolute HTTPS URL without query/fragment")
        if self.page != "index.html":
            return  # Sitemap und JSON-LD gehören zur Produktseite
        try:
            locs = [node.text for node in ElementTree.parse(self.root / "sitemap.xml").iter()
                    if node.tag.endswith("}loc") or node.tag == "loc"]
            # Produktseite zuerst, danach Download-Seite und Wiki-Seiten, die es auch als Datei gibt (wiki/ = wiki/index.html)
            if not locs or locs[0] != canonical:
                self.error(f"Sitemap must start with the canonical product page: {locs}")
            for loc in locs[1:]:
                rel = loc[len(canonical):] if loc.startswith(canonical) else ""
                if not (rel.startswith("wiki/") or rel in SUBPAGES):
                    self.error(f"Unexpected sitemap URL: {loc}")
                elif not (self.root / (rel + "index.html" if rel.endswith("/") else rel)).is_file():
                    self.error(f"Sitemap URL without file: {loc}")
        except (OSError, ElementTree.ParseError) as error:
            self.error(f"Sitemap unreadable: {error}")
        if not self.json_blocks:
            self.error("Missing JSON-LD")
        for block in self.json_blocks:
            try:
                document = json.loads(block)
                nodes = document.get("@graph", [document]) if isinstance(document, dict) else document
                for node in nodes:
                    if node.get("@type") in ("WebSite", "WebPage") and node.get("url") != canonical:
                        self.error(f"{node.get('@type')} URL differs from canonical")
            except (ValueError, TypeError, AttributeError) as error:
                self.error(f"Invalid JSON-LD: {error}")


def main():
    root = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else Path(__file__).resolve().parents[1]
    errors = []
    for page in ["index.html", *SUBPAGES]:
        current = SiteAudit(root, page)
        try:
            current.feed((root / page).read_text(encoding="utf-8-sig"))
            current.close()
            current.finish()
        except (OSError, ValueError) as error:
            current.error(str(error))
        errors += current.errors
        if page == "index.html":
            audit = current
    if errors:
        print("FAIL: static site checks")
        for error in errors:
            print(f"  - {error}")
        return 1
    print(f"PASS: HTML nesting, {len(audit.ids)} unique IDs, internal hash targets, one H1,")
    print(f"      {len(audit.assets)} local runtime assets, CSS/font references, {audit.image_count} image descriptions/dimensions,")
    print("      JSON-LD, canonical URL and sitemap consistency.")
    print("Scope: static checks only; no browser rendering or live search-engine validation.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
