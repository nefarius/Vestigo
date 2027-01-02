#!/usr/bin/env python3
"""Generate clean Markdown mirrors and validate site/llms.txt."""

from __future__ import annotations

import argparse
import html
import re
import sys
from pathlib import Path

BASE_URL = "https://nefarius.github.io/Vestigo/"
RAW_PREFIX = "https://raw.githubusercontent.com/nefarius/Vestigo/master/"
EXPECTED_H1 = "# Vestigo"
EXPECTED_BASE = "Base URL: https://nefarius.github.io/Vestigo/"

PAGES = (
    ("index.md", "index.md"),
    ("features.md", "features/index.md"),
    ("developers.md", "developers/index.md"),
    ("qa.md", "qa/index.md"),
    ("security.md", "security/index.md"),
    ("tunnel-profile.md", "tunnel-profile/index.md"),
)

SOURCE_TO_MIRROR = {source: dest for source, dest in PAGES}
LINK_RE = re.compile(r"\[([^\]]+)\]\(([^)]+)\)")
FRONT_MATTER_RE = re.compile(r"^---\r?\n.*?\r?\n---\r?\n", re.S)
CARDS_RE = re.compile(r'<div class="cards">.*?</div>', re.S)
ARTICLE_RE = re.compile(r"<article class=\"card\">(.*?)</article>", re.S)
PILLS_RE = re.compile(r'<p class="pills">(.*?)</p>', re.S)
PILL_RE = re.compile(r"<span class=\"pill[^\"]*\">(.*?)</span>", re.S)
H2_RE = re.compile(r"<h2(?:\s[^>]*)?>(.*?)</h2>", re.S)
P_RE = re.compile(r"<p>(.*?)</p>", re.S)
CODE_RE = re.compile(r"<code>(.*?)</code>", re.S)
ANCHOR_RE = re.compile(r'<a href="([^"]+)">(.*?)</a>', re.S)
TAG_RE = re.compile(r"<[^>]+>")
TOOL_INCLUDE = "{% include tunnel-profile-tool.html %}"
TOOL_MIRROR = (
    f"The interactive generator is at <{BASE_URL}tunnel-profile/>. "
    "It builds the profile in the browser and sends no credentials over the network."
)


def strip_front_matter(text: str) -> str:
    return FRONT_MATTER_RE.sub("", text, count=1)


def inline_html_to_md(text: str) -> str:
    text = CODE_RE.sub(lambda m: f"`{html.unescape(m.group(1))}`", text)
    text = ANCHOR_RE.sub(
        lambda m: f"[{html.unescape(TAG_RE.sub('', m.group(2)))}]({m.group(1)})",
        text,
    )
    text = TAG_RE.sub("", text)
    return html.unescape(text).strip()


def convert_article(article: str) -> str:
    pills_match = PILLS_RE.search(article)
    heading_match = H2_RE.search(article)
    if heading_match is None:
        raise ValueError("feature card is missing an <h2>")

    parts: list[str] = [f"## {inline_html_to_md(heading_match.group(1))}"]
    if pills_match is not None:
        labels = [inline_html_to_md(label) for label in PILL_RE.findall(pills_match.group(1))]
        labels = [label for label in labels if label]
        if labels:
            parts.append("")
            parts.append("**" + ". ".join(labels) + "**")

    for paragraph in P_RE.finditer(article):
        if "class=\"pills\"" in paragraph.group(0):
            continue
        body = inline_html_to_md(paragraph.group(1))
        if body:
            parts.append("")
            parts.append(body)
    return "\n".join(parts)


def convert_cards(markdown: str) -> str:
    def replace(match: re.Match[str]) -> str:
        articles = [convert_article(article) for article in ARTICLE_RE.findall(match.group(0))]
        if not articles:
            raise ValueError("feature cards block contained no articles")
        return "\n\n".join(articles) + "\n"

    converted, count = CARDS_RE.subn(replace, markdown, count=1)
    return converted


def rewrite_internal_links(markdown: str) -> str:
    def replace(match: re.Match[str]) -> str:
        label, url = match.group(1), match.group(2)
        if re.match(r"^[a-z][a-z0-9+.-]*:", url, re.I) or url.startswith("/") or url.startswith("#"):
            return match.group(0)

        path, fragment = url, ""
        if "#" in url:
            path, fragment = url.split("#", 1)
            fragment = "#" + fragment

        name = Path(path).name
        dest = SOURCE_TO_MIRROR.get(name)
        if dest is None:
            return match.group(0)
        return f"[{label}]({BASE_URL}{dest}{fragment})"

    return LINK_RE.sub(replace, markdown)


def collapse_blank_lines(text: str) -> str:
    text = text.replace("\r\n", "\n").strip() + "\n"
    return re.sub(r"\n{3,}", "\n\n", text)


def clean_page(source: Path) -> str:
    text = strip_front_matter(source.read_text(encoding="utf-8"))
    if source.name == "features.md":
        text = convert_cards(text)
    if source.name == "tunnel-profile.md":
        if TOOL_INCLUDE not in text:
            raise ValueError("tunnel-profile.md is missing the generator include")
        text = text.replace(TOOL_INCLUDE, TOOL_MIRROR)
    text = rewrite_internal_links(text)
    leftover = re.search(r"</?(?:div|article|span)\b", text, re.I)
    if leftover:
        raise ValueError(f"{source.name} still contains raw HTML ({leftover.group(0)})")
    return collapse_blank_lines(text)


def write_utf8(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(text.encode("utf-8"))


def header_from_llms(llms_text: str) -> str:
    lines = llms_text.splitlines()
    kept: list[str] = []
    for line in lines:
        if line.startswith("## "):
            break
        kept.append(line)
    return collapse_blank_lines("\n".join(kept))


def copy_llms_txt(source: Path, destination: Path) -> str:
    text = source.joinpath("llms.txt").read_text(encoding="utf-8")
    if text.startswith("\ufeff"):
        raise ValueError("site/llms.txt must be UTF-8 without BOM")
    write_utf8(destination / "llms.txt", text if text.endswith("\n") else text + "\n")
    return text


def validate_llms(llms_text: str, destination: Path, repo_root: Path) -> None:
    lines = [line for line in llms_text.splitlines() if line.strip() != ""]
    if not lines or lines[0] != EXPECTED_H1:
        raise ValueError(f"llms.txt must start with {EXPECTED_H1!r}")
    if not lines[1].startswith(">"):
        raise ValueError("llms.txt is missing the summary blockquote")
    if EXPECTED_BASE not in llms_text.splitlines():
        raise ValueError(f"llms.txt must contain {EXPECTED_BASE!r}")

    missing: list[str] = []
    for _label, url in LINK_RE.findall(llms_text):
        if url.startswith(RAW_PREFIX):
            repo_path = repo_root / url[len(RAW_PREFIX):]
            if not repo_path.is_file():
                missing.append(f"repo:{url} -> {repo_path}")
            continue
        if re.match(r"^[a-z][a-z0-9+.-]*:", url, re.I):
            missing.append(f"unexpected absolute URL: {url}")
            continue
        path = url.split("#", 1)[0]
        target = destination / path
        if not target.is_file():
            missing.append(f"site:{url} -> {target}")
    if missing:
        raise ValueError("llms.txt has missing targets:\n  " + "\n  ".join(missing))


def build_offline_tool(source: Path) -> str:
    """Inline the generator into one HTML file that works without a network."""
    css = (source / "assets/css/site.css").read_text(encoding="utf-8")
    script = (source / "assets/js/tunnel-profile.js").read_text(encoding="utf-8")
    markup = (source / "_includes/tunnel-profile-tool.html").read_text(encoding="utf-8")
    if re.search(r"\b(fetch|XMLHttpRequest|WebSocket|sendBeacon|localStorage|sessionStorage)\b", script):
        raise ValueError("tunnel-profile.js must not use network or storage APIs")
    if "</script" in script.lower() or "</style" in css.lower():
        raise ValueError("generator assets cannot be inlined safely")
    policy = (
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; "
        "connect-src 'none'; form-action 'none'; base-uri 'none'"
    )
    return (
        '<!DOCTYPE html>\n<html lang="en">\n<head>\n<meta charset="utf-8">\n'
        f'<meta http-equiv="Content-Security-Policy" content="{policy}">\n'
        '<meta name="viewport" content="width=device-width, initial-scale=1">\n'
        "<title>Tunnel profile · Vestigo</title>\n"
        f"<style>\n{css}</style>\n</head>\n<body>\n"
        '<main class="wrap content">\n<h1>Tunnel profile generator</h1>\n'
        f"{markup}</main>\n<script>\n{script}</script>\n</body>\n</html>\n"
    )


def build(source: Path, destination: Path, repo_root: Path) -> None:
    destination.mkdir(parents=True, exist_ok=True)
    cleaned_pages: list[tuple[str, str]] = []
    for src_name, dest_name in PAGES:
        cleaned = clean_page(source / src_name)
        write_utf8(destination / dest_name, cleaned)
        cleaned_pages.append((src_name, cleaned))

    write_utf8(destination / "tunnel-profile/offline.html", build_offline_tool(source))

    llms_text = copy_llms_txt(source, destination)
    full = [header_from_llms(llms_text).rstrip(), ""]
    for src_name, cleaned in cleaned_pages:
        full.append("---")
        full.append("")
        full.append(f"<!-- {src_name} -->")
        full.append("")
        full.append(cleaned.rstrip())
        full.append("")
    write_utf8(destination / "llms-full.txt", collapse_blank_lines("\n".join(full)))
    validate_llms(llms_text, destination, repo_root)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, default=Path("site"))
    parser.add_argument("--destination", type=Path, default=Path("_site"))
    parser.add_argument("--repo-root", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        build(args.source.resolve(), args.destination.resolve(), args.repo_root.resolve())
    except ValueError as exc:
        print(exc, file=sys.stderr)
        return 1
    print(f"Wrote Markdown mirrors and llms-full.txt to {args.destination}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
