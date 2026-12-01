import shutil
import tempfile
import unittest
from pathlib import Path

import guide_release as guide


class GuideReleaseTests(unittest.TestCase):
    def test_official_hotfix_order_and_beta_exclusion(self):
        self.assertEqual("2026.12.2-hotfix.10", guide.newest_release(
            ["v2026.12.2-hotfix.2", "v2026.12.2-hotfix.10", "v2026.12.2",
             "v2026.12.3-beta.1", "v1.7.2", "scratch"]))
        with self.assertRaises(ValueError):
            guide.newest_release(["v2026.12.3-beta.1"])

    def test_release_changes_only_consumer_references_and_is_repeatable(self):
        with tempfile.TemporaryDirectory() as tmp:
            pages = Path(tmp) / "guides"
            shutil.copytree(guide.GUIDE, pages)
            original = guide.render_guide(pages)
            with self.assertRaises(ValueError):
                guide.render_guide(pages, original, "9999.12.31")
            version = original + "-hotfix.3" if "-" not in original else "9999.12.31"
            fixed = "历史发行记录 [版本](https://github.com/CavaiLAB/kun/releases/tag/v" + original + ")。"
            modules = pages / "modules.md"
            modules.write_text(modules.read_text() + "\n" + fixed + "\n")
            (pages / "unpublished.md").write_text(original)
            for _ in range(2):
                self.assertEqual(version, guide.render_guide(pages, version))
            self.assertIn(fixed, modules.read_text())
            self.assertIn("releases/tag/v" + version, modules.read_text())
            self.assertIn("version: " + version, (pages / "getting-started.md").read_text())
            for name in ("getting-started", "components", "requests", "aspnet-core"):
                self.assertIn("--version " + version, (pages / (name + ".md")).read_text())
            self.assertEqual(original, (pages / "unpublished.md").read_text())
            with self.assertRaises(ValueError):
                guide.render_guide(pages, original)

    def test_source_pin_drift_fails_before_any_write(self):
        with tempfile.TemporaryDirectory() as tmp:
            pages = Path(tmp) / "guides"
            shutil.copytree(guide.GUIDE, pages)
            page = pages / "requests.md"
            page.write_text(guide.PACKAGE.sub(r"\g<1>2010.1.1", page.read_text()))
            before = {p.name: p.read_bytes() for p in pages.iterdir()}
            with self.assertRaises(ValueError):
                guide.render_guide(pages, "9999.12.31")
            self.assertEqual(before, {p.name: p.read_bytes() for p in pages.iterdir()})

    def test_a_late_job_cannot_overwrite_a_new_commit_or_guide_version(self):
        version, newer = "2026.12.2", "2026.12.2-hotfix.1"
        self.assertEqual("publish", guide.publish_action("head", "head", version, version))
        self.assertEqual("refresh", guide.publish_action("old", "head", newer, newer, version))
        self.assertEqual("refresh", guide.publish_action("head", "head", version, newer, newer))
        with self.assertRaises(ValueError):
            guide.publish_action("head", "head", version, version, newer)


if __name__ == "__main__":
    unittest.main()
