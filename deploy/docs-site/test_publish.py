"""确认正式发布只包含本次构建的文件。"""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


PUBLISH = Path(__file__).with_name("publish.sh").resolve()


class PublishTests(unittest.TestCase):
    def test_main_replaces_all_public_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            repo = root / "checkout"
            remote = root / "origin.git"
            output = root / "output"
            output.mkdir()
            subprocess.run(["git", "init", "--bare", "-q", str(remote)], check=True)
            subprocess.run(["git", "init", "-q", str(repo)], check=True)
            env = dict(os.environ, GIT_AUTHOR_NAME="Test", GIT_AUTHOR_EMAIL="test@example.org",
                       GIT_COMMITTER_NAME="Test", GIT_COMMITTER_EMAIL="test@example.org",
                       DOCS_SOURCE_SHA="1" * 40, DOCS_REMOTE="origin", DOCS_BRANCH="docs-site")

            def run(*args):
                return subprocess.run(args, cwd=repo, env=env, check=True,
                                      capture_output=True, text=True).stdout

            # 两种旧内容曾经被 main 有意保留，升级后都必须删除。
            legacy = output / "sdk/api/kun/kun-sandbox-abstractions/old.html"
            legacy.parent.mkdir(parents=True)
            legacy.write_text("old API")
            (output / "index.html").write_text("previous")
            # 发布脚本使用本地具名远程的跟踪引用。
            run("git", "remote", "add", "origin", str(remote))
            run(str(PUBLISH), "main", str(output))
            run(str(PUBLISH), "preview", "1", str(output))
            legacy.unlink()
            (output / "index.html").write_text("public guide")
            run(str(PUBLISH), "main", str(output))

            files = run("git", "--git-dir", str(remote), "ls-tree", "-r", "--name-only", "docs-site")
            self.assertEqual(files.splitlines(), ["build-info.json", "index.html"])
            self.assertEqual(run("git", "--git-dir", str(remote), "show", "docs-site:index.html"), "public guide")


if __name__ == "__main__":
    unittest.main()
