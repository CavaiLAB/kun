"""CI 门禁的工作流作业与项目登记。"""
from __future__ import annotations

import posixpath
import re
import types
from collections import Counter
from typing import Dict, Iterable, List, Tuple

from . import config
from .config import CI_YAML, DOTNET_JOB, DOTNET_TEST, KUN_SHARD, PROJECT_ARGUMENT, ToolError
from .projects import is_test_project, kun_projects, platform_projects
from .repository import shown, tracked


# ---------- 测试项目的着落 ----------

HOW_TO_REGISTER = ("登记办法任选其一：单元测试加进 tests/kun-unit.slnf；集成测试加进 scripts/dotnet_ci.py 的 KUN_INTEGRATION；平台测试加进 tests/kun-platform.slnf；"
                   "要专门环境的在 ci.yml 里由 dotnet 区域的作业 dotnet test --project 运行。明知不在 CI 跑的，写进同一文件的 NOT_IN_CI 并写明原因。")
ROOT_KINDS = ("单元", "集成", "平台分片", "专属作业", "不进 CI")


def workflow_document() -> Dict[str, object]:
    """用 CI_YAML 读 ci.yml。按源码执行，不经字节码缓存，也不往仓库里写 __pycache__。"""
    module = types.ModuleType("ci_yaml")
    module.__file__ = str(CI_YAML)
    try:
        exec(compile(CI_YAML.read_text(encoding="utf-8"), str(CI_YAML), "exec", dont_inherit=True), module.__dict__)
        document = module.load(config.WORKFLOW.read_text(encoding="utf-8"))  # type: ignore[attr-defined]
    except (OSError, SyntaxError, ValueError, AttributeError) as error:  # ci_yaml.YamlError 是 ValueError
        raise ToolError(f"读不了 {config.WORKFLOW.name}（用 {shown(CI_YAML)}）：{error}") from error
    if not isinstance(document, dict) or not isinstance(document.get("jobs"), dict):
        raise ToolError(f"{config.WORKFLOW.name} 里没有 jobs。")
    return document


def mapping(value: object) -> Dict[str, object]:
    return value if isinstance(value, dict) else {}


def dotnet_steps() -> Iterable[Tuple[str, str, str]]:
    """按 CI 各作业和步骤的实际工作目录返回构建命令。"""
    for job_id, job in mapping(workflow_document()["jobs"]).items():
        job = mapping(job)
        if not DOTNET_JOB.search(str(job.get("if", ""))):
            continue
        default = mapping(mapping(job.get("defaults")).get("run")).get("working-directory", "")
        for step in job.get("steps") or []:
            step = mapping(step)
            if not isinstance(step.get("run"), str):
                continue
            directory = str(step.get("working-directory", default) or "")
            script = re.sub(r"\\\r?\n", " ", str(step["run"]))
            yield job_id, directory, script


def dedicated_tests() -> Dict[str, List[str]]:
    """ci.yml 里 dotnet 区域的作业（条件含 needs.changes.outputs.dotnet == 'true'）用 dotnet test --project 运行的项目：
    路径（相对仓库根，按那一步的 working-directory 或作业的 defaults 换算；是项目文件或它所在的目录）→ 作业 id。
    run 是 | 块时认反斜杠续行，是 > 块时由读取器折成一行；路径里带 $ 的（变量、表达式）认不出，不算。"""
    found: Dict[str, List[str]] = {}
    for job_id, directory, script in dotnet_steps():
        for command in DOTNET_TEST.finditer(script):
            for argument in PROJECT_ARGUMENT.finditer(command.group("arguments")):
                raw = argument.group("double") or argument.group("single") or argument.group("plain")
                if "$" in raw or "$" in directory:
                    continue
                path = posixpath.normpath(posixpath.join(directory, raw.replace("\\", "/")))
                jobs = found.setdefault(path, [])
                if job_id not in jobs:
                    jobs.append(job_id)
    return found


def runs_in(project: str, dedicated: Dict[str, List[str]]) -> List[str]:
    """dedicated（dedicated_tests() 的结果）里运行 project（相对仓库根的项目文件）的作业：--project 写的是项目文件或它所在的目录。"""
    return list(dict.fromkeys([*dedicated.get(project, []), *dedicated.get(posixpath.dirname(project), [])]))


def repository_projects() -> List[str]:
    """仓库根这边 git 跟踪的项目文件（相对仓库根）：_import/ 之外的全部，门禁样例 tests/gates 除外。"""
    return [project for project in tracked("*.csproj", cwd=config.ROOT)
            if not project.startswith("_import/") and not project.startswith("tests/gates/")]


def registration() -> Tuple[List[Tuple[str, str]], List[str], Counter]:
    """每个测试项目都有着落。返回仓库根每个测试项目一行 (路径, 着落)、发现的问题，以及各类着落的个数；
    没有问题才算通过。一个项目有几处着落时按 ROOT_KINDS 的顺序计入第一处（如 KUN_INTEGRATION 的项目也由分片 k 的一步运行）。"""
    dedicated = dedicated_tests()
    _, kun = kun_projects()
    unit = {project for project in kun if project not in config.KUN_INTEGRATION}
    platform = set(platform_projects())
    projects = repository_projects()
    rows: List[Tuple[str, str]] = []
    problems: List[str] = []
    counts: Counter = Counter()
    for project in projects:
        if not is_test_project(project, config.ROOT):
            continue
        places: List[Tuple[str, str]] = []
        if project in platform:
            places.append(("平台分片", "平台测试分片（kun-platform.slnf）"))
            if project in kun:
                problems.append(f"{project} 同时登记在平台分片与分片 {KUN_SHARD}。")
        if project in unit:
            places.append(("单元", f"分片 {KUN_SHARD} 的单元测试（{config.KUN_UNIT.name}）"))
        if project in config.KUN_INTEGRATION:
            places.append(("集成", f"分片 {KUN_SHARD} 的集成测试（KUN_INTEGRATION）"))
        places += [("专属作业", f"作业 {job} 的 dotnet test --project") for job in runs_in(project, dedicated)]
        if project in config.NOT_IN_CI:
            if places:
                problems.append(f"{project} 写在 NOT_IN_CI 里，却已经登记在{'、'.join(text for _, text in places)}：表过期了，"
                                "从 NOT_IN_CI 去掉。")
            else:
                places.append(("不进 CI", f"不进 CI（NOT_IN_CI）：{config.NOT_IN_CI[project]}"))
        if not places:
            problems.append(f"{project} 是测试项目，却没有着落，CI 不跑它。{HOW_TO_REGISTER}")
            continue
        counts[places[0][0]] += 1
        rows.append((project, "；".join(text for _, text in places)))
    for project in tracked("_import/**/*.csproj", cwd=config.ROOT):
        problems.append(f"过渡目录内仍有 .NET 项目：{project}")
    known = set(projects)
    for project in config.NOT_IN_CI:
        if project not in known:
            problems.append(f"NOT_IN_CI 里的 {project} 不是 git 跟踪的项目文件（_import/ 与 tests/gates 不在核对范围）：表过期了，"
                            "改成项目现在的路径或去掉。")
        elif not is_test_project(project, config.ROOT):
            problems.append(f"NOT_IN_CI 里的 {project} 不是测试项目：从 NOT_IN_CI 去掉。")
    return rows, problems, counts
