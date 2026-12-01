"""检查公开指南的页面、资源，以及仓库文档和源码的通用门禁。"""
from __future__ import annotations

import importlib.util
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
_spec = importlib.util.spec_from_file_location("check_docs", ROOT / "scripts" / "check_docs.py")
assert _spec and _spec.loader
check_docs = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(check_docs)


class DocsTests(unittest.TestCase):
    def setUp(self) -> None:
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.site = self.root / "website/public-guide"
        patches = patch.multiple(check_docs, ROOT=self.root, SITE_DOCS=self.site)
        patches.start()
        self.addCleanup(patches.stop)

    def write(self, path: Path, text: str = "") -> Path:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        return path

    def test_existing_public_links(self) -> None:
        self.write(self.site / "index.md")
        self.write(self.site / "modules.md")
        self.write(self.site / "guide/index.md")
        self.write(self.site / "public/images/logo.svg")
        self.write(self.site / "guide/example.png")
        links = [
            "/", "/modules", "/modules.html", "../modules.md", "../modules?view=all#packages",
            "/guide/", "/images/logo.svg", "example.png", "/kb-index.json", "#more", "https://example.com",
        ]
        page = self.write(self.site / "guide/start.md", "\n".join(f"[参考]({href})" for href in links))
        self.assertEqual(check_docs.check(page), [])

    def test_missing_private_and_old_targets(self) -> None:
        self.write(self.root / "docs/internal.md")
        self.write(self.site / "_nav.json")
        self.write(self.site / "public/logo.svg")
        links = ["/design/internal", "/sdk/missing", "/missing.html", "absent.png",
                 "../../docs/internal.md", "/_nav.json", "/public/logo.svg"]
        page = self.write(self.site / "index.md", "\n".join(f"[参考]({href})" for href in links))
        errors = check_docs.check(page)
        self.assertEqual(len(errors), len(links))
        for href in links:
            self.assertTrue(any(e.endswith(href) for e in errors), href)

    def test_generic_markdown_and_repo_relative_links(self) -> None:
        self.write(self.root / "README.md")
        page = self.write(self.root / "docs/guide.md", """[入口](../README.md)
[](#more)
| 一 | 二 |
| --- | --- |
| 三 |
[缺失](absent.md)
```
[代码示例](ignore.md)
```
""")
        errors = check_docs.check(page)
        self.assertEqual(len(errors), 3, errors)
        for message in ["空链接", "表格列数", "absent.md"]:
            self.assertTrue(any(message in e for e in errors), message)

    def test_word_matching_and_default_file_selection(self) -> None:
        word = "xi" + "ng"
        text = f"prefixing and mixing\n{word} 单词\n"
        site = self.write(self.site / "modules.md", text)
        doc = self.write(self.root / "docs/example.mdx", text)
        source = self.write(self.root / "website/theme/main.ts", text)
        ignored = self.write(self.root / "website/doc_build/modules.md", text)
        self.assertEqual(set(check_docs.md_files([])), {site, doc})
        self.assertNotIn(ignored, check_docs.md_files([]))
        self.assertIn(source, check_docs.source_files())
        for path in [site, doc, source]:
            errors = check_docs.check_source(path) if path == source else check_docs.check(path)
            self.assertEqual(len(errors), 1)
            self.assertIn(":2: 含禁用关键字", errors[0])


if __name__ == "__main__":
    unittest.main()
