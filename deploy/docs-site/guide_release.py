"""在 CI 临时检出中选择、渲染并验证公开使用指南的 Kun 版本。"""
import argparse
import json
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))
from release_feed import REPOSITORY, release_order
from release_version import release_info


GUIDE = ROOT / "website/public-guide"
PACKAGE = re.compile(r"^(dotnet add package Kun\.[A-Za-z0-9_.-]+ --version )(\S+)$", re.MULTILINE)
METADATA = re.compile(r"^(version: )(\S+)$", re.MULTILINE)
# 只替换标为当前版本的链接。文章中的历史版本号和固定版本链接保留原文。
LINK = re.compile(r'\[Kun ([0-9.\w-]+)\]\(https://github\.com/CavaiLAB/kun/releases/tag/v([0-9.\w-]+) "当前验证版本"\)')
VERSIONED_PAGES = {
    "index.md": (LINK,),
    "getting-started.md": (METADATA, PACKAGE),
    "aspnet-core.md": (PACKAGE,),
    "requests.md": (PACKAGE,),
    "components.md": (PACKAGE,),
    "modules.md": (LINK,),
    "troubleshooting.md": (LINK,),
}


def run(*args):
    return subprocess.check_output(args, text=True).strip()


def official(version):
    if release_info(version)["prerelease"]:
        raise ValueError(f"公开指南需要正式版或 hotfix，收到 {version}")
    return version


def newest_release(tags):
    versions = []
    for tag in tags:
        try:
            info = release_info(tag, tag=True)
        except ValueError:
            continue  # 仓库中也保存旧的非日历版本。
        if not info["prerelease"]:
            versions.append(info["version"])
    if not versions:
        raise ValueError("找不到已发布的 Kun 正式版")
    return max(versions, key=release_order)


def published_version():
    tags = run("gh", "api", "--paginate", f"repos/{REPOSITORY}/releases?per_page=100",
               "--jq", ".[] | select(.draft == false and .prerelease == false) | .tag_name")
    return newest_release(tags.splitlines())


def render_guide(directory, target=None, minimum=None):
    for page in directory.glob("*.md"):
        if page.is_symlink() or not page.is_file():
            raise ValueError(f"{page.name} 应为普通 Markdown 文件")
        if page.name not in VERSIONED_PAGES and any(p.search(page.read_text()) for p in (PACKAGE, LINK, METADATA)):
            raise ValueError(f"请登记 {page.name} 中需要验证的发行版本引用")
    quickstart = (directory / "getting-started.md").read_text()
    match = METADATA.search(quickstart)
    if not match:
        raise ValueError("入门页缺少 version 元数据")
    declared = official(match[2])
    version = official(target) if target else declared
    if minimum and release_order(version) < release_order(official(minimum)):
        raise ValueError(f"最新公开版本 {version} 尚未包含触发本次构建的 {minimum}")
    if release_order(version) < release_order(declared):
        raise ValueError(f"正式版 {version} 早于源码要求的版本 {declared}")
    edits = {}
    for page, patterns in VERSIONED_PAGES.items():
        path = directory / page
        text = path.read_text()
        for pattern in patterns:
            matches = list(pattern.finditer(text))
            if not matches or (pattern is not PACKAGE and len(matches) != 1):
                raise ValueError(f"{page} 缺少或重复声明了教程版本")
            for match in reversed(matches):
                if match[2] != declared or (pattern is LINK and match[1] != declared):
                    raise ValueError(f"{page} 的版本引用应与入门页 {declared} 一致")
                if pattern is LINK:
                    value = f'[Kun {version}](https://github.com/{REPOSITORY}/releases/tag/v{version} "当前验证版本")'
                else:
                    value = match[1] + version
                text = text[:match.start()] + value + text[match.end():]
        edits[path] = text
    if version != declared:
        for path, text in edits.items():
            path.write_text(text)
    return version


def publish_action(source, main, candidate, latest, current=None):
    """过时的候选交给最新主干重新构建，已上线的版本不允许回退。"""
    if current and release_order(official(latest)) < release_order(official(current)):
        raise ValueError(f"最新 Release {latest} 早于在服版本 {current}，已保留现网产物")
    return "publish" if source == main and official(candidate) == latest else "refresh"


def deployment_action(output, source):
    main = run("git", "ls-remote", "--exit-code", "origin", "refs/heads/main").split()[0]
    latest = published_version()
    if run("git", "ls-remote", "origin", "refs/heads/docs-site"):
        run("git", "fetch", "--quiet", "--depth=1", "origin", "refs/heads/docs-site")
        current = json.loads(run("git", "show", "FETCH_HEAD:kb-index.json"))["kunVersion"]
    else:
        current = None
    candidate = json.loads((output / "kb-index.json").read_text())["kunVersion"]
    return publish_action(source, main, candidate, latest, current)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(required=True, dest="command")
    prepare = commands.add_parser("prepare")
    prepare.add_argument("--released", action="store_true")
    prepare.add_argument("--minimum-version", help="触发本次刷新的已发布版本")
    deploy = commands.add_parser("deployment-action")
    deploy.add_argument("directory", type=Path)
    deploy.add_argument("--source", required=True)
    args = parser.parse_args()
    if args.command == "prepare":
        print(render_guide(GUIDE, published_version() if args.released else None, args.minimum_version))
    else:
        print(deployment_action(args.directory, args.source))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(str(error))
