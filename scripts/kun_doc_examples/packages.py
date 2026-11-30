"""文档示例的依赖闭包与本地包源。"""
from __future__ import annotations

import json
import os
import re
import shlex
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from typing import Dict, List, Sequence, Tuple

from . import settings as defaults
from .guides import Page, load_pages
from .settings import PACK_TIMEOUT, RELEASE, ROOT, SOLUTION, ToolError


# ---------- feed ----------

def page_packages(pages: Sequence[Page]) -> List[str]:
    """页面上 dotnet add package 装的包。"""
    found = set()
    for page in pages:
        for block in page.blocks:
            for match in re.finditer(r"dotnet add package (\S+) --version (\S+)", block.text):
                found.add(match.group(1))
    return sorted(found)


def project_closure(packages: Sequence[str], root: Path = ROOT) -> List[Path]:
    """这些包的项目与它们的项目引用（递归），都是相对仓库根的路径。"""
    pending: List[Path] = []
    for package in packages:
        project = Path("src") / package / f"{package}.csproj"
        if not (root / project).is_file():
            raise ToolError(f"页面上装的包 {package} 在仓库里找不到项目 {project.as_posix()}。")
        pending.append(project)
    seen: Dict[Path, None] = {}
    while pending:
        project = pending.pop()
        if project in seen:
            continue
        seen[project] = None
        for item in ET.parse(root / project).getroot().iter("ProjectReference"):
            include = (item.get("Include") or "").replace("\\", "/")
            target = Path(os.path.normpath((project.parent / include).as_posix()))
            if not (root / target).is_file():
                raise ToolError(f"{project.as_posix()} 引用的 {include} 不存在。")
            pending.append(target)
    return sorted(seen)


def nuspec(package: Path) -> Tuple[str, str, List[str]]:
    """包的 id、版本与依赖的包 id。"""
    with zipfile.ZipFile(package) as archive:
        name = next(entry for entry in archive.namelist() if entry.endswith(".nuspec") and "/" not in entry)
        document = ET.fromstring(archive.read(name))
    space = document.tag[:document.tag.index("}") + 1] if document.tag.startswith("{") else ""
    metadata = document.find(f"{space}metadata")
    if metadata is None:
        raise ToolError(f"{package.name} 的 nuspec 没有 metadata。")
    dependencies = [item.get("id") or "" for item in metadata.iter(f"{space}dependency")]
    return metadata.findtext(f"{space}id") or "", metadata.findtext(f"{space}version") or "", dependencies


def feed(version: str, out: Path, root: Path = ROOT) -> List[str]:
    if not RELEASE.fullmatch(version):
        raise ToolError(f"版本 {version} 不是发布版本的写法（YYYY.M.D，可带 -hotfix.N 或 -beta.N）。")
    pages = load_pages(root)
    packages = page_packages(list(pages.values()))
    projects = project_closure(packages, root)
    out = out.resolve()
    if out.exists() and any(out.iterdir()):
        raise ToolError(f"{out} 不是空目录。")
    out.mkdir(parents=True, exist_ok=True)
    defaults.say(f"页面上装的包：{'、'.join(packages)}；连同依赖的 Kun 项目共 {len(projects)} 个，按版本 {version} 打包到 {out}。")
    with tempfile.TemporaryDirectory(prefix="kun-docs-feed-") as folder:
        solution_filter = Path(folder) / "docs-examples.slnf"
        solution_filter.write_text(json.dumps({"solution": {"path": str(root / SOLUTION),
                                                            "projects": [project.as_posix() for project in projects]}},
                                              ensure_ascii=False, indent=2), encoding="utf-8")
        command = ["dotnet", "pack", str(solution_filter), "-c", "Release", f"-p:Version={version}",
                   "-p:WarningsNotAsErrors=NU5104", "--disable-build-servers", "-o", str(out)]
        defaults.say("$ " + " ".join(shlex.quote(word) for word in command))
        try:
            result = subprocess.run(command, cwd=root, timeout=PACK_TIMEOUT)
        except subprocess.TimeoutExpired:
            raise ToolError(f"dotnet pack 超过 {PACK_TIMEOUT} 秒没有结束。") from None
        if result.returncode:
            raise ToolError(f"dotnet pack 失败（退出码 {result.returncode}）。")
    produced: Dict[str, List[str]] = {}
    for package in sorted(out.glob("*.nupkg")):
        identity, actual, dependencies = nuspec(package)
        if actual != version:
            raise ToolError(f"{package.name} 的版本是 {actual}，应为 {version}。")
        produced[identity] = dependencies
    missing = sorted({dependency for dependencies in produced.values() for dependency in dependencies
                      if dependency.startswith("Kun.") and dependency not in produced} | (set(packages) - set(produced)))
    if missing:
        raise ToolError(f"本地包源缺 {'、'.join(missing)}：项目引用的闭包没算全，改 scripts/docs_examples.py 的 project_closure。")
    defaults.say(f"本地包源就绪：{len(produced)} 个包。")
    return sorted(produced)
