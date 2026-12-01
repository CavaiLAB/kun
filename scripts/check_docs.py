#!/usr/bin/env python3
"""检查仓库 Markdown 的禁用词、表格和链接，以及公开指南的站内路由和站点源码的禁用词。

用法：python3 scripts/check_docs.py [路径...]（默认见 DEFAULT_TARGETS）
"""
from __future__ import annotations

import re
import sys
from pathlib import Path
from urllib.parse import unquote

ROOT = Path(__file__).resolve().parents[1]
# 已作废项目的名字按整词匹配：前后不能紧挨英文字母，避免误伤 prefixing、mixing 这类英文单词
BANNED = re.compile(r"jnpf|引迈|(?<![a-z])xing(?![a-z])", re.I)
# 对标项目只能写「对标项目」，不写名字（ADR-020 §8）
REFERENCE_NAMES = re.compile(r"claude-code-templates|deepseek|openai/plugins|aitmpl|davila7|codex-plugin", re.I)

DEFAULT_TARGETS = [
    "docs",
    "contracts",
    "README.md",
    "AGENTS.md",
    "pm/README.md",
    "pm/tasks",
    "tests/README.md",
    "deploy",
    "website/README.md",
    "website/AGENTS.md",
    "website/public-guide",
]
# 界面文字与脚本注释只查禁用词。
SITE_SOURCE_TARGETS = ["website/theme", "website/scripts", "website/rspress.config.ts"]
SITE_SOURCE_SUFFIXES = {".js", ".mjs", ".ts", ".tsx", ".css", ".json"}

SITE_DOCS = ROOT / "website" / "public-guide"
GENERATED_SITE_FILES = {"llms.txt", "llms-full.txt", "sitemap.xml", "kb-index.json", "build-info.json"}
ASSET_SUFFIXES = {".avif", ".gif", ".ico", ".jpeg", ".jpg", ".mp4", ".pdf", ".png", ".svg", ".webm", ".webp"}


def md_files(args: list[str]) -> list[Path]:
    out: list[Path] = []
    for target in args or DEFAULT_TARGETS:
        path = ROOT / target
        if path.is_dir():
            out += sorted(f for f in path.rglob("*") if f.suffix in {".md", ".mdx"} and "node_modules" not in f.parts)
        elif path.is_file():
            out.append(path)
    return out


def source_files() -> list[Path]:
    out: list[Path] = []
    for t in SITE_SOURCE_TARGETS:
        p = ROOT / t
        if p.is_dir():
            out += sorted(f for f in p.rglob("*") if f.suffix in SITE_SOURCE_SUFFIXES and "node_modules" not in f.parts)
        elif p.exists():
            out.append(p)
    return out


def link_exists(path: Path, target: str) -> bool:
    if not path.is_relative_to(SITE_DOCS):
        return (path.parent / target).resolve().exists()

    target = unquote(target)
    base = SITE_DOCS if target.startswith("/") else path.parent
    dest = (base / target.lstrip("/")).resolve()
    if not dest.is_relative_to(SITE_DOCS):
        return False
    rel = dest.relative_to(SITE_DOCS)
    if rel.parts[:1] == ("public",):
        return False
    if rel.as_posix() in GENERATED_SITE_FILES:
        return True

    public_asset = (SITE_DOCS / "public" / rel).resolve()
    if public_asset.is_relative_to(SITE_DOCS / "public") and public_asset.is_file():
        return True
    if dest.suffix in {".html", ".md"}:
        return dest.with_suffix(".md").is_file()
    if dest.suffix:
        return dest.suffix.lower() in ASSET_SUFFIXES and dest.is_file()
    return (dest / "index.md").is_file() or dest.with_suffix(".md").is_file()


def check(path: Path) -> list[str]:
    errs: list[str] = []
    text = path.read_text(encoding="utf-8")
    rel = path.relative_to(ROOT)
    for i, line in enumerate(text.splitlines(), 1):
        if BANNED.search(line):
            errs.append(f"{rel}:{i}: 含禁用关键字")
        if REFERENCE_NAMES.search(line):
            errs.append(f"{rel}:{i}: 对标项目请写「对标项目」，不写名字")
        if "[](" in line:
            errs.append(f"{rel}:{i}: 空链接 [](...)")
    # 表格列数
    lines = text.split("\n")
    i = 0
    fence = False
    while i < len(lines):
        l = lines[i]
        if l.startswith("```"):
            fence = not fence
        if not fence and l.lstrip().startswith("|") and i + 1 < len(lines) and re.match(r"^\s*\|?\s*:?-{2,}", lines[i + 1]):
            h = len(re.split(r"(?<!\\)\|", l.strip().strip("|")))
            j = i + 2
            while j < len(lines) and lines[j].lstrip().startswith("|"):
                c = len(re.split(r"(?<!\\)\|", lines[j].strip().strip("|")))
                if c != h:
                    errs.append(f"{rel}:{j + 1}: 表格列数 {c} 与表头 {h} 不一致（反引号内的竖线请写 \\|）")
                j += 1
            i = j
            continue
        i += 1
    # 相对链接与站内路由（代码块外）
    no_fence = re.sub(r"```.*?```", "", text, flags=re.S)
    for m in re.finditer(r"\]\(([^)\s]+)\)", no_fence):
        href = m.group(1)
        if href.startswith(("http://", "https://", "//", "mailto:", "#")):
            continue
        target = href.partition("#")[0].partition("?")[0]
        if target and not link_exists(path, target):
            errs.append(f"{rel}: 链接指向不存在的文件 {href}")
    return errs


def check_source(path: Path) -> list[str]:
    rel = path.relative_to(ROOT)
    errs: list[str] = []
    for i, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        if BANNED.search(line):
            errs.append(f"{rel}:{i}: 含禁用关键字")
        if REFERENCE_NAMES.search(line):
            errs.append(f"{rel}:{i}: 对标项目请写「对标项目」，不写名字")
    return errs


def main() -> None:
    args = sys.argv[1:]
    files = md_files(args)
    sources = [] if args else source_files()
    errs: list[str] = []
    for f in files:
        errs += check(f)
    for f in sources:
        errs += check_source(f)
    if errs:
        print("\n".join(errs))
        sys.exit(1)
    extra = f"，另查文档站源码 {len(sources)} 个" if sources else ""
    print(f"文档门禁通过（{len(files)} 个文件{extra}）")


if __name__ == "__main__":
    main()
