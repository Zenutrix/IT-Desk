"""Erzeugt website/wiki/*.html aus docs/wiki/*.md (Quelle bleibt das Markdown im Repository).

    python website/tools/build_wiki.py

Kein Zusatzpaket: Der kleine Umsetzer kennt genau das, was das Wiki nutzt (Überschriften, Absätze, Listen mit
Einrückung und Kontrollkästchen, Tabellen, Codeblöcke, Code, fett, kursiv, Links). Nach jeder Wiki-Änderung neu ausführen.

Umschalter je Betriebssystem (auf GitHub als normaler Text mit Zwischenüberschriften lesbar):

    ::: os
    @@ Linux
    … Markdown für Linux …
    @@ Windows
    … Markdown für Windows …
    :::

Alle Umschalter einer Seite schalten gemeinsam um; die Wahl merkt sich der Browser.

Versionen: `<version>` im Markdown (auch in Befehlen und Link-Adressen) wird zur neuesten Version aus
docs/release-notes. Seiten mit Versionsangaben bekommen eine Auswahl, die alle Stellen auf eine ältere Version umstellt
und auf das passende Release bei GitHub verweist. Tags heißen `v<version>`.
"""
from __future__ import annotations

import html
import json
import posixpath
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SRC = ROOT / "docs" / "wiki"
OUT = ROOT / "website" / "wiki"
SITE = "https://it-desk.at/"
REPO = "https://github.com/Zenutrix/IT-Desk/blob/main/"
RELEASES = "https://github.com/Zenutrix/IT-Desk/releases"
PLACEHOLDER = "&lt;version&gt;"


def version_key(v: str) -> tuple:
    """Semantische Reihenfolge: 0.10 nach 0.9, Vorabversion vor der fertigen."""
    core, _, pre = v.partition("-")
    nums = tuple(int(x) for x in core.split("."))
    pre_key = tuple((0, int(x), "") if x.isdigit() else (1, 0, x) for x in pre.split(".")) if pre else ()
    return nums + ((0, pre_key) if pre else (1, ()),)


def versions() -> list[str]:
    """Veröffentlichte Versionen, neueste zuerst. Jede Version hat Release-Notizen."""
    found = [p.stem for p in (ROOT / "docs" / "release-notes").glob("*.md")
             if re.fullmatch(r"\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?", p.stem)]
    return sorted(found, key=version_key, reverse=True)


def fill_versions(body: str, current: str) -> str:
    """<version> in Adressen und Text durch die aktuelle Version ersetzen, Vorlage für die Auswahl merken."""
    def attr(m: re.Match) -> str:
        template = m.group(1)
        return f'href="{template.replace(PLACEHOLDER, current)}" data-version-href="{template}"'
    body = re.sub(r'href="([^"]*&lt;version&gt;[^"]*)"', attr, body)
    return _fill_text(body, current)


def _fill_text(body: str, current: str) -> str:
    # Attribute (data-version-href) behalten den Platzhalter, sichtbarer Text bekommt die Version.
    parts = re.split(r'(<[^>]+>)', body)
    return "".join(p if p.startswith("<") else p.replace(PLACEHOLDER, f'<span class="v">{current}</span>') for p in parts)


def version_picker(all_versions: list[str]) -> str:
    current = all_versions[0]
    options = "".join(f'<option value="{v}">{v}{" (aktuell)" if v == current else ""}</option>' for v in all_versions)
    return f"""    <div class="wiki-version">
      <label for="wiki-version">Anleitung für Version</label>
      <select id="wiki-version">{options}</select>
      <a href="{RELEASES}/tag/v{current}" data-version-href="{RELEASES}/tag/v{PLACEHOLDER}">Release auf GitHub</a>
      <a href="{RELEASES}">Alle Versionen</a>
    </div>
"""

# Reihenfolge in der Seitenleiste
ORDER = ["README", "Erste-Schritte", "Linux-Server-einrichten", "Windows-Server-einrichten", "Absichern", "Backup-Dienst",
         "Sicherung-und-Notfall"]


def page_name(stem: str) -> str:
    # Immer mit Dateiname: So klappen Links auch, wenn die Seite direkt von der Festplatte geöffnet wird.
    return "index.html" if stem == "README" else f"{stem}.html"


def slug(text: str) -> str:
    """Anker wie bei GitHub: klein, Satzzeichen weg, Leerzeichen zu Bindestrichen (Umlaute bleiben)."""
    text = re.sub(r"<[^>]+>", "", text).strip().lower()
    text = re.sub(r"[^\w\- ]", "", text)
    return text.replace(" ", "-")


def link_target(href: str) -> str:
    if re.match(r"^[a-z]+:", href) or href.startswith("#"):
        return href
    path, _, anchor = href.partition("#")
    anchor = f"#{anchor}" if anchor else ""
    target = posixpath.normpath(posixpath.join("docs/wiki", path))
    if target.startswith("docs/wiki/") and target.endswith(".md"):
        return page_name(Path(target).stem) + anchor
    return REPO + target + anchor


def inline(text: str) -> str:
    """Code zuerst herausnehmen, damit * und [ darin nicht umgesetzt werden."""
    codes: list[str] = []

    def keep(m: re.Match) -> str:
        codes.append(f"<code>{html.escape(m.group(1))}</code>")
        return f"\x00{len(codes) - 1}\x00"

    text = re.sub(r"`([^`]+)`", keep, text)
    text = html.escape(text, quote=False)
    text = re.sub(r"\[([^\]]+)\]\(([^)\s]+)\)",
                  lambda m: f'<a href="{html.escape(link_target(html.unescape(m.group(2))))}">{m.group(1)}</a>', text)
    text = re.sub(r"\*\*(.+?)\*\*", r"<strong>\1</strong>", text)
    text = re.sub(r"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])", r"<em>\1</em>", text)
    return re.sub(r"\x00(\d+)\x00", lambda m: codes[int(m.group(1))], text)


LIST_ITEM = re.compile(r"^( *)([-*]|\d+\.) (.*)$")


def indent_of(line: str) -> int:
    return len(line) - len(line.lstrip(" "))


def blocks(lines: list[str]) -> str:
    out: list[str] = []
    i = 0
    while i < len(lines):
        line = lines[i]
        stripped = line.strip()
        if not stripped:
            i += 1
            continue
        if stripped == "::: os":
            i += 1
            tabs: list[tuple[str, list[str]]] = []
            while i < len(lines) and lines[i].strip() != ":::":
                if m := re.match(r"^@@ (.+)$", lines[i].strip()):
                    tabs.append((m.group(1).strip(), []))
                elif tabs:
                    tabs[-1][1].append(lines[i])
                i += 1
            i += 1
            out.append(os_tabs(tabs))
            continue
        if stripped.startswith("```"):
            lang = stripped[3:].strip()
            base = indent_of(line)
            i += 1
            code: list[str] = []
            while i < len(lines) and not lines[i].strip().startswith("```"):
                code.append(lines[i][base:] if indent_of(lines[i]) >= base else lines[i].lstrip())
                i += 1
            i += 1
            label = f' data-lang="{html.escape(lang)}"' if lang else ""
            out.append(f"<pre{label}><code>{html.escape(chr(10).join(code))}</code></pre>")
            continue
        if m := re.match(r"^(#{1,4}) (.*)$", stripped):
            level = len(m.group(1))
            content = inline(m.group(2))
            anchor = slug(content)
            if level == 1:
                out.append(f"<h1>{content}</h1>")
            else:
                out.append(f'<h{level} id="{anchor}">{content}<a class="anchor" href="#{anchor}" '
                           f'aria-label="Link zu diesem Abschnitt">#</a></h{level}>')
            i += 1
            continue
        if stripped.startswith("|") and i + 1 < len(lines) and re.match(r"^\|[\s:|-]+\|$", lines[i + 1].strip()):
            def cells(row: str) -> list[str]:
                return [c.strip() for c in row.strip().strip("|").split("|")]
            head = cells(stripped)
            i += 2
            rows = []
            while i < len(lines) and lines[i].strip().startswith("|"):
                rows.append(cells(lines[i]))
                i += 1
            thead = "".join(f'<th scope="col">{inline(c)}</th>' for c in head)
            tbody = "".join("<tr>" + "".join(
                (f'<th scope="row">{inline(c)}</th>' if n == 0 else f"<td>{inline(c)}</td>") for n, c in enumerate(r))
                + "</tr>" for r in rows)
            out.append(f'<div class="table-scroll"><table><thead><tr>{thead}</tr></thead><tbody>{tbody}</tbody></table></div>')
            continue
        if m := LIST_ITEM.match(line):
            base = len(m.group(1))
            ordered = m.group(2).endswith(".")
            items: list[list[str]] = []
            while i < len(lines):
                m = LIST_ITEM.match(lines[i])
                if m and len(m.group(1)) == base and m.group(2).endswith(".") == ordered:
                    content_indent = base + len(m.group(2)) + 1
                    items.append([m.group(3)])
                    i += 1
                    # Folgezeilen: eingerückt oder nach Leerzeile weiter eingerückt
                    while i < len(lines):
                        nxt = lines[i]
                        if not nxt.strip():
                            if i + 1 < len(lines) and lines[i + 1].strip() and indent_of(lines[i + 1]) > base:
                                items[-1].append("")
                                i += 1
                                continue
                            break
                        if indent_of(nxt) > base:
                            items[-1].append(nxt[min(content_indent, indent_of(nxt)):])
                            i += 1
                            continue
                        break
                    continue
                break
            rendered = []
            check = False
            for item in items:
                first = item[0]
                box = ""
                if cm := re.match(r"^\[( |x)\] (.*)$", first):
                    check = True
                    done = cm.group(1) == "x"
                    box = f'<span class="box{" done" if done else ""}" aria-hidden="true"></span>'
                    item = [cm.group(2)] + item[1:]
                body = blocks(item)
                # Ein einzelner Absatz ohne <p> (kompakte Liste)
                if body.startswith("<p>") and body.count("<p>") == 1 and body.endswith("</p>"):
                    body = body[3:-4]
                elif body.startswith("<p>"):
                    first_end = body.index("</p>")
                    body = body[3:first_end] + body[first_end + 4:]
                rendered.append(f"<li>{box}<div>{body}</div></li>" if box else f"<li>{body}</li>")
            tag = "ol" if ordered else "ul"
            cls = ' class="checklist"' if check else ""
            out.append(f"<{tag}{cls}>{''.join(rendered)}</{tag}>")
            continue
        # Absatz: bis Leerzeile oder neuer Block
        para = [stripped]
        i += 1
        while i < len(lines) and lines[i].strip() and not re.match(r"^\s*(```|#{1,4} |\||[-*] |\d+\. )", lines[i]):
            para.append(lines[i].strip())
            i += 1
        out.append(f"<p>{inline(' '.join(para))}</p>")
    return "\n".join(out)


def os_tabs(tabs: list[tuple[str, list[str]]]) -> str:
    """Umschalter Linux/Windows. Ohne JavaScript stehen alle Fassungen mit Überschrift untereinander."""
    buttons = "".join(
        f'<button type="button" role="tab" data-os="{slug(name)}" aria-selected="{"true" if n == 0 else "false"}">'
        f'{OS_ICONS.get(slug(name), "")}{html.escape(name)}</button>' for n, (name, _) in enumerate(tabs))
    panels = "".join(
        f'<div class="os-panel" role="tabpanel" data-os="{slug(name)}"><p class="os-label">{html.escape(name)}</p>'
        f'{blocks(body)}</div>' for name, body in tabs)
    return f'<div class="os-tabs"><div class="os-bar" role="tablist" aria-label="Anleitung für">{buttons}</div>{panels}</div>'


OS_ICONS = {
    "linux": '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true"><path d="M4 5h16v14H4z"/><path d="m8 10 2.5 2L8 14"/><path d="M12.5 14H16"/></svg>',
    "windows": '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true"><path d="M4 5.5 11 4.5v7H4z"/><path d="M13 4.2 20 3v8.5h-7z"/><path d="M4 12.5h7v7l-7-1z"/><path d="M13 12.5h7V21l-7-1.2z"/></svg>',
}


GROUPS = [
    ("Los geht's", ["Erste-Schritte"]),
    ("Server einrichten", ["Linux-Server-einrichten", "Windows-Server-einrichten"]),
    ("Betrieb und Sicherheit", ["Absichern", "Backup-Dienst", "Sicherung-und-Notfall"]),
]

# Schlichte Linien-Symbole (24er-Raster, currentColor) für Karten und Seitenkopf
ICONS = {
    "Erste-Schritte": '<path d="M5 20V4"/><path d="M5 4h11l-2 4 2 4H5"/>',
    "Linux-Server-einrichten": '<path d="M4 5h16v14H4z"/><path d="m8 10 2.5 2L8 14"/><path d="M12.5 14H16"/>',
    "Windows-Server-einrichten": '<path d="M4 5.5 11 4.5v7H4z"/><path d="M13 4.2 20 3v8.5h-7z"/><path d="M4 12.5h7v7l-7-1z"/><path d="M13 12.5h7V21l-7-1.2z"/>',
    "Absichern": '<path d="M12 3 5 6v5c0 4.5 3 8.3 7 10 4-1.7 7-5.5 7-10V6z"/><path d="m9 12 2 2 4-4"/>',
    "Backup-Dienst": '<path d="M4 7c0-1.7 3.6-3 8-3s8 1.3 8 3-3.6 3-8 3-8-1.3-8-3z"/><path d="M4 7v10c0 1.7 3.6 3 8 3"/><path d="M20 7v4"/><path d="M15 17a3 3 0 1 0 1-2.2"/><path d="M15 13.5v1.6h1.6"/>',
    "Sicherung-und-Notfall": '<circle cx="12" cy="12" r="8.5"/><circle cx="12" cy="12" r="3.5"/><path d="m6 6 3.5 3.5M18 6l-3.5 3.5M6 18l3.5-3.5M18 18l-3.5-3.5"/>',
    "README": '<path d="M5 4h10l4 4v12H5z"/><path d="M15 4v4h4"/><path d="M8 12h8M8 16h6"/>',
}


def icon(stem: str, size: int = 24) -> str:
    return (f'<svg class="ico" width="{size}" height="{size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" '
            f'stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">{ICONS.get(stem, ICONS["README"])}</svg>')


def toc(body: str) -> list[tuple[int, str, str]]:
    return [(int(m.group(1)), m.group(2), re.sub(r"<[^>]+>", "", m.group(3)))
            for m in re.finditer(r'<h([23]) id="([^"]+)">(.*?)<a class="anchor"', body)]


def search_sections(stem: str, title: str, body: str) -> list[dict]:
    """Suchindex: je Abschnitt (h2) Überschrift, Anker und reiner Text."""
    parts = re.split(r'(<h2 id="[^"]+">.*?</h2>)', body)
    sections = [{"page": page_name(stem), "title": title, "heading": "", "anchor": "", "text": parts[0]}]
    for k in range(1, len(parts), 2):
        m = re.match(r'<h2 id="([^"]+)">(.*?)<a class="anchor"', parts[k])
        sections.append({"page": page_name(stem), "title": title, "heading": re.sub(r"<[^>]+>", "", m.group(2)),
                         "anchor": m.group(1), "text": parts[k + 1] if k + 1 < len(parts) else ""})
    for s in sections:
        text = re.sub(r"<h1>.*?</h1>", "", s["text"], flags=re.S)
        text = html.unescape(re.sub(r"<[^>]+>", " ", text))
        s["text"] = re.sub(r"\s+", " ", text).strip()
    return sections


def head(title: str, description: str, url: str, kind: str) -> str:
    return f"""<!DOCTYPE html>
<html lang="de">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{html.escape(title)}</title>
<meta name="description" content="{html.escape(description)}">
<link rel="canonical" href="{url}">
<meta name="robots" content="index, follow">
<meta property="og:title" content="{html.escape(title)}">
<meta property="og:description" content="{html.escape(description)}">
<meta property="og:url" content="{url}">
<meta property="og:type" content="{kind}">
<meta property="og:site_name" content="IT-Desk">
<meta property="og:locale" content="de_AT">
<meta property="og:image" content="{SITE}assets/brand/social.png">
<meta name="theme-color" content="#0C1828">
<link rel="icon" type="image/png" href="../assets/brand/favicon-64.png">
<link rel="apple-touch-icon" href="../assets/brand/apple-touch-icon.png">
<link rel="preload" href="../assets/fonts/inter-regular.woff" as="font" type="font/woff" crossorigin>
<!-- Erzeugt von website/tools/build_wiki.py aus docs/wiki. Nicht von Hand ändern. -->
<link rel="stylesheet" href="../assets/base.css">
<link rel="stylesheet" href="../assets/design.css">
<link rel="stylesheet" href="../assets/wiki.css">
<script src="../assets/interactions.js" defer></script>
<script src="search-index.js" defer></script>
<script src="../assets/wiki.js" defer></script>
</head>
<body class="wiki">
<a class="skip" href="#inhalt">Zum Inhalt springen</a>

<header class="top">
  <div class="wrap">
    <a class="logo" href="../index.html"><img src="../assets/brand/IT-Desk-horizontal-hell.svg" alt="IT-Desk" width="600" height="152"></a>
    <button class="menu-toggle" type="button" aria-expanded="false" aria-controls="main-nav" hidden>Menü <span aria-hidden="true">☰</span></button>
    <nav id="main-nav" aria-label="Hauptnavigation">
      <a href="../index.html#teams">Für Teams</a>
      <a href="../index.html#funktionen">Funktionen</a>
      <a href="../index.html#sicherheit">Sicherheit</a>
      <a href="../index.html#fragen">Fragen</a>
      <a href="index.html" aria-current="true">Wiki</a>
      <a class="gh" href="https://github.com/Zenutrix/IT-Desk">GitHub</a>
      <a class="nav-dl" href="../download.html">Download</a>
    </nav>
  </div>
</header>
"""


def search_box() -> str:
    return """      <div class="wiki-search" role="search">
        <label for="wiki-search-input" class="sr-only">Wiki durchsuchen</label>
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg>
        <input id="wiki-search-input" type="search" placeholder="Wiki durchsuchen, z. B. Firewall, Zertifikat, SFTP" autocomplete="off"
               aria-controls="wiki-search-results" aria-expanded="false" aria-autocomplete="list" role="combobox">
        <kbd aria-hidden="true">/</kbd>
        <ul id="wiki-search-results" role="listbox" hidden></ul>
      </div>
"""


FOOT = """<footer>
  <div class="wrap">
    <img src="../assets/brand/IT-Desk-horizontal-hell.svg" alt="IT-Desk" width="102" height="26">
    <span class="made-in"><a href="https://schoepf-tirol.at">By Thomas Schöpf <span class="heart" aria-hidden="true">❤️</span> Tirol</a><span>Ein Produkt aus Österreich. Von IT für IT.</span><span>Quelloffen unter der GPL-3.0 auf <a href="https://github.com/Zenutrix/IT-Desk">GitHub</a>. Wünsche und Fehler: <a href="https://github.com/Zenutrix/IT-Desk/issues/new/choose">Issue anlegen</a>.</span></span>
  </div>
</footer>
</body>
</html>
"""


def side_nav(stem: str, titles: dict[str, str]) -> str:
    groups = "".join(
        f'      <p>{html.escape(g)}</p>\n      <ul>\n' + "".join(
            f'        <li><a href="{page_name(s)}"{" aria-current=\"page\"" if s == stem else ""}>{icon(s, 18)}{html.escape(titles[s])}</a></li>\n'
            for s in pages if s in titles) + "      </ul>\n"
        for g, pages in GROUPS)
    home = ' aria-current="page"' if stem == "README" else ""
    return (f'    <nav class="wiki-nav" aria-label="Wiki-Seiten">\n      <ul><li><a href="index.html"{home}>{icon("README", 18)}Übersicht</a></li></ul>\n'
            f"{groups}    </nav>\n")


def article_page(stem: str, title: str, description: str, body: str, titles: dict[str, str], order: list[str],
                 picker: str = "") -> str:
    url = SITE + "wiki/" + page_name(stem)
    body = re.sub(r"<h1>.*?</h1>\n?", "", body, count=1, flags=re.S)
    entries = toc(body)
    toc_html = "".join(f'<li class="l{lvl}"><a href="#{a}">{html.escape(t)}</a></li>' for lvl, a, t in entries)
    idx = order.index(stem)
    prev_s = order[idx - 1] if idx > 1 else None
    next_s = order[idx + 1] if idx + 1 < len(order) else None
    pager = '    <nav class="wiki-pager" aria-label="Weitere Seiten">\n'
    pager += (f'      <a class="prev" href="{page_name(prev_s)}"><span>Zurück</span>{html.escape(titles[prev_s])}</a>\n' if prev_s
              else '      <a class="prev" href="index.html"><span>Zurück</span>Übersicht</a>\n')
    if next_s:
        pager += f'      <a class="next" href="{page_name(next_s)}"><span>Weiter</span>{html.escape(titles[next_s])}</a>\n'
    pager += "    </nav>\n"
    group = next((g for g, pages in GROUPS if stem in pages), "Wiki")
    return head(f"{title} | IT-Desk-Wiki", description, url, "article") + f"""
<section class="wiki-hero">
  <div class="wrap">
    <nav class="crumbs" aria-label="Brotkrümel"><a href="index.html">Wiki</a><span aria-hidden="true">/</span><span>{html.escape(group)}</span></nav>
    <div class="hero-row">
      <div class="hero-title">{icon(stem, 40)}<h1>{html.escape(title)}</h1></div>
{search_box()}    </div>
{picker}  </div>
</section>

<div class="wrap wiki-layout">
{side_nav(stem, titles)}  <main id="inhalt" class="wiki-article">
{body}
    <p class="edit"><a href="{REPO}docs/wiki/{stem}.md">Diese Seite auf GitHub ansehen oder verbessern</a></p>
{pager}  </main>
  <aside class="wiki-toc" aria-label="Auf dieser Seite">
    <p>Auf dieser Seite</p>
    <ul>{toc_html}</ul>
  </aside>
</div>

""" + FOOT


def home_page(body: str, description: str, titles: dict[str, str], descs: dict[str, str]) -> str:
    url = SITE + "wiki/index.html"
    body = re.sub(r"<h1>.*?</h1>\n?", "", body, count=1, flags=re.S)
    cards = "".join(
        f'    <section class="wiki-group" aria-labelledby="g{n}">\n      <h2 id="g{n}">{html.escape(g)}</h2>\n      <div class="wiki-cards">\n'
        + "".join(f'        <a class="wiki-card" href="{page_name(s)}">{icon(s, 30)}<b>{html.escape(titles[s])}</b>'
                  f'<span>{descs.get(s, "")}</span></a>\n' for s in pages if s in titles)
        + "      </div>\n    </section>\n"
        for n, (g, pages) in enumerate(GROUPS))
    # Die Tabelle aus README.md ersetzen die Karten; übrige Absätze bleiben
    body = re.sub(r'<div class="table-scroll">.*?</div>', "", body, count=1, flags=re.S)
    # Erster Absatz (mit Links) wird zum Vorspann im Kopfbereich
    lead = re.search(r"<p>(.*?)</p>\n?", body, re.S)
    lead_html = html.escape(description)
    if lead:
        lead_html = lead.group(1)
        body = body.replace(lead.group(0), "", 1)
    return head("IT-Desk-Wiki: Team-Server einrichten, absichern und sichern", description, url, "website") + f"""
<section class="wiki-hero home">
  <div class="wrap">
    <nav class="crumbs" aria-label="Brotkrümel"><a href="../index.html">IT-Desk</a><span aria-hidden="true">/</span><span>Wiki</span></nav>
    <h1>Wiki</h1>
    <p class="lead">{lead_html}</p>
{search_box()}  </div>
</section>

<main id="inhalt" class="wrap wiki-home">
{cards}    <div class="wiki-home-more">
{body}
    </div>
</main>

""" + FOOT


def main() -> int:
    sources = {p.stem: p.read_text(encoding="utf-8-sig").replace("\r\n", "\n") for p in SRC.glob("*.md")}
    unknown = sorted(set(sources) - set(ORDER))
    if unknown:
        print(f"Neue Wiki-Seiten in ORDER und GROUPS eintragen: {', '.join(unknown)}", file=sys.stderr)
        return 1
    stems = [s for s in ORDER if s in sources]
    titles = {}
    for s in stems:
        m = re.search(r"^# (.+)$", sources[s], re.M)
        titles[s] = re.sub(r"[`*]", "", m.group(1)) if m else s
    # Kurzbeschreibungen aus der Tabelle in README.md: | [Titel](Seite.md) | Beschreibung |
    descs = {Path(m.group(1)).stem: inline(m.group(2).strip())
             for m in re.finditer(r"^\| \[[^\]]+\]\(([^)]+\.md)\) \| (.+?) \|$", sources.get("README", ""), re.M)}

    OUT.mkdir(parents=True, exist_ok=True)
    for old in list(OUT.glob("*.html")) + list(OUT.glob("*.js")):
        old.unlink()
    index: list[dict] = []
    all_versions = versions()
    if not all_versions:
        print("Keine Versionen in docs/release-notes gefunden.", file=sys.stderr)
        return 1
    for s in stems:
        body = blocks(sources[s].split("\n"))
        picker = version_picker(all_versions) if PLACEHOLDER in body else ""
        body = fill_versions(body, all_versions[0])
        first_p = re.search(r"<p>(.*?)</p>", body, re.S)
        desc = html.unescape(re.sub(r"<[^>]+>", "", first_p.group(1))) if first_p else titles[s]
        if len(desc) > 160:
            desc = desc[:157].rsplit(" ", 1)[0] + " …"
        if s == "README":
            text = home_page(body, desc, titles, descs)
        else:
            text = article_page(s, titles[s], desc, body, titles, stems, picker)
            index += search_sections(s, titles[s], body)
        (OUT / page_name(s)).write_text(text, encoding="utf-8", newline="\n")

    # Suchindex als Skript, damit die Suche auch ohne Webserver (Datei direkt geöffnet) funktioniert
    (OUT / "search-index.js").write_text(
        "// Erzeugt von website/tools/build_wiki.py\nwindow.WIKI_INDEX = "
        + json.dumps(index, ensure_ascii=False, separators=(",", ":")) + ";\n", encoding="utf-8", newline="\n")

    urls = [SITE, SITE + "download.html"] + [SITE + "wiki/" + page_name(s) for s in stems]
    sitemap = ('<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n'
               + "".join(f"  <url><loc>{u}</loc></url>\n" for u in urls) + "</urlset>\n")
    (ROOT / "website" / "sitemap.xml").write_text(sitemap, encoding="utf-8", newline="\n")
    print(f"{len(stems)} Wiki-Seiten erzeugt, Suchindex mit {len(index)} Abschnitten, Sitemap mit {len(urls)} Adressen.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
