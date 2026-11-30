"""CI 门禁的项目清单和筛选文件。"""
from __future__ import annotations

import json
import os
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Dict, List, Optional, Tuple

from . import config
from .config import KUN_SHARD, NOT_TEST_PROJECT, TEST_PROJECT, TEST_RUNNER, TEST_SDK, ToolError


# ---------- 解决方案与分片 ----------

def filter_document(source: Path) -> Tuple[Path, List[str]]:
    """读取分片筛选文件。项目路径统一相对仓库根的 Kun.slnx。"""
    try:
        document = json.loads(source.read_text(encoding="utf-8-sig"))
        solution = (source.parent / document["solution"]["path"].replace("\\", "/")).resolve()
        listed = [str(project).replace("\\", "/") for project in document["solution"]["projects"]]
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        raise ToolError(f"读不了 {source.name}：{error}") from error
    repo = config.ROOT.resolve()
    if solution != repo / "Kun.slnx":
        raise ToolError(f"{source.name} 应筛选仓库根 Kun.slnx。")
    if not listed:
        raise ToolError(f"{source.name} 里没有测试项目。")
    projects = []
    for raw in listed:
        path = (repo / raw).resolve()
        if repo not in path.parents:
            raise ToolError(f"{source.name} 列出的 {raw} 不在仓库里。")
        projects.append(path.relative_to(repo).as_posix())
    if len(set(projects)) != len(projects):
        raise ToolError(f"{source.name} 里有重复项目。")
    return solution, projects


def platform_projects() -> List[str]:
    """仓库根分片清单中的测试项目，路径相对仓库根。"""
    source = config.ROOT / "tests/kun-platform.slnf"
    _, listed = filter_document(source)
    for project in listed:
        target = (config.ROOT / project).resolve()
        if not target.is_relative_to((config.ROOT / "tests").resolve()) or not target.is_file() or not is_test_project(project, config.ROOT):
            raise ToolError(f"{source.name} 的 {project} 不是现有的仓库根测试项目。")
    return listed


def assembly_name(project: str, root: Optional[Path] = None) -> str:
    return ET.parse((root or config.ROOT) / project).getroot().findtext(".//AssemblyName") or Path(project).stem


def is_test_project(project: str, root: Optional[Path] = None) -> bool:
    """测试项目：引用了测试运行器的包（TEST_RUNNER）、用 MSTest.Sdk，或写了 IsTestProject=true；写了 IsTestProject=false 的不算。
    本仓库的测试项目都引用 xunit.v3，Directory.Build.* 里不加测试框架，所以只看项目文件本身。project 相对 root（缺省是本目录）。"""
    text = ((root or config.ROOT) / project).read_text(encoding="utf-8")
    if NOT_TEST_PROJECT.search(text):
        return False
    return bool(TEST_RUNNER.search(text) or TEST_SDK.search(text) or TEST_PROJECT.search(text))


def test_projects() -> Dict[str, str]:
    """kun-platform.slnf 里的测试项目：程序集名 → 项目路径。"""
    found = {assembly_name(project): project for project in platform_projects()}
    if not found:
        raise ToolError("kun-platform.slnf 里没有识别出测试项目。")
    return found


def assignment() -> Dict[str, str]:
    """项目路径 → 分片。登记的名字必须是 kun-platform.slnf 里的项目，且只能登记一次。"""
    projects = platform_projects()
    by_name = {Path(project).stem: project for project in projects}
    if len(by_name) != len(projects):
        raise ToolError("分片项目清单含有同名项目。")
    rest = [shard for shard, names in config.SHARDS.items() if names is None]
    if len(rest) != 1:
        raise ToolError("SHARDS 必须恰好有一个收下其余项目的分片（值为 None）。")
    result: Dict[str, str] = {}
    for shard, names in config.SHARDS.items():
        for name in names or []:
            if name not in by_name:
                raise ToolError(f"分片 {shard} 登记的 {name} 不在 kun-platform.slnf 里。")
            if by_name[name] in result:
                raise ToolError(f"{name} 同时登记在分片 {result[by_name[name]]} 与 {shard}。")
            result[by_name[name]] = shard
    for project in projects:
        result.setdefault(project, rest[0])
    return result


def kun_projects() -> Tuple[Path, List[str]]:
    """分片 k：tests/kun-unit.slnf 筛选的解决方案（仓库根的 Kun.slnx），与分片要跑的项目——它列出的单元测试项目在前、
    KUN_INTEGRATION 的集成测试项目在后，路径相对仓库根。"""
    solution, projects = filter_document(config.KUN_UNIT)
    for project in [*projects, *config.KUN_INTEGRATION]:
        if not (config.ROOT / project).is_file():
            raise ToolError(f"分片 {KUN_SHARD} 登记的 {project} 不存在。")
        if not is_test_project(project, config.ROOT):
            raise ToolError(f"分片 {KUN_SHARD} 登记的 {project} 不是测试项目（没有引用测试运行器的包）。")
    return solution, [*projects, *(project for project in config.KUN_INTEGRATION if project not in projects)]


def kun_test_projects() -> Dict[str, str]:
    """分片 k 的测试项目：程序集名 → 项目路径（相对仓库根）。"""
    _, projects = kun_projects()
    return {assembly_name(project, config.ROOT): project for project in projects}


def kun_unit_projects() -> List[str]:
    """tests/kun-unit.slnf 列出的单元测试项目名（MSBuildProjectName，即项目文件名去掉扩展名）。覆盖率按它核对份数。"""
    _, projects = kun_projects()
    return [Path(project).stem for project in projects if project not in config.KUN_INTEGRATION]


def expected_shards() -> Dict[str, str]:
    """每个测试模块（程序集名）应在的分片：kun-platform.slnf 的测试项目照 SHARDS，分片 k 的照 kun_projects。"""
    owners = assignment()
    result = {module: owners[project] for module, project in test_projects().items()}
    for module in kun_test_projects():
        if module in result:
            raise ToolError(f"测试模块 {module} 既在 kun-platform.slnf 里，又登记在分片 {KUN_SHARD}。")
        result[module] = KUN_SHARD
    return result


def shard_projects(shard: str) -> List[str]:
    if shard not in config.SHARDS:
        raise ToolError(f"没有分片 {shard}，可选：{'、'.join(config.SHARDS)}。")
    owners = assignment()
    return [project for project in platform_projects() if owners[project] == shard]


def write_kun_filter(out: Path) -> None:
    """分片 k 的筛选文件：筛选仓库根的 Kun.slnx，列出 kun_projects 的项目，供还原与构建。"""
    solution, projects = kun_projects()
    out.parent.mkdir(parents=True, exist_ok=True)
    listed = [Path(os.path.relpath(config.ROOT.resolve() / project, solution.parent)).as_posix() for project in projects]
    document = {"solution": {"path": str(solution), "projects": listed}}
    out.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"分片 {KUN_SHARD}：{len(projects)} 个测试项目 → {out}")
    for project in projects:
        print("  " + Path(project).stem)


def write_filter(shard: str, out: Path) -> None:
    if shard == KUN_SHARD:
        write_kun_filter(out)
        return
    projects = shard_projects(shard)
    tests = set(test_projects().values())
    out.parent.mkdir(parents=True, exist_ok=True)
    solution = (config.ROOT / "Kun.slnx").resolve()
    listed = projects
    document = {"solution": {"path": str(solution), "projects": listed}}
    out.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    names = [Path(project).stem for project in projects if project in tests]
    print(f"分片 {shard}：{len(names)} 个测试项目（筛选文件共 {len(projects)} 个项目）→ {out}")
    for name in names:
        print("  " + name)
