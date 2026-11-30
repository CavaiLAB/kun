"""CI 门禁的工作流触发范围核查。"""
from __future__ import annotations

import argparse
import fnmatch
import posixpath
import re
import shlex
import types
from collections import Counter
from functools import lru_cache
from typing import Dict, List, Optional, Set, Tuple

from . import config
from .config import CheckFailed, PYTHON_SCRIPT, PYTHON_UNITTEST, ToolError
from .csharp import csharp_references, msbuild_references
from .python_source import PythonSource
from .repository import Repository, tracked
from .workflow import dotnet_steps


# ---------- 触发过滤自检 ----------

def dotnet_paths() -> List[Tuple[str, ...]]:
    """区域表中各组独立匹配，其中一组纳入文件就应触发 .NET 作业。"""
    # 按源码执行，不经字节码缓存：区域表在同一秒里改两次也读到新的。
    module = types.ModuleType("ci_changes")
    module.__file__ = str(config.CI_CHANGES)
    try:
        exec(compile(config.CI_CHANGES.read_text(encoding="utf-8"), str(config.CI_CHANGES), "exec", dont_inherit=True), module.__dict__)
        groups = [tuple(group) for group in module.AREAS["dotnet"].groups]  # type: ignore[attr-defined]
        everything = tuple(module.EVERYTHING)  # type: ignore[attr-defined]
    except (OSError, SyntaxError, AttributeError, KeyError, TypeError) as error:
        raise ToolError(f"读不出区域表 {config.CI_CHANGES.name} 里的 dotnet 区域：{error}") from error
    if not groups or any(not group for group in groups):
        raise ToolError("dotnet 区域必须有非空的路径组。")
    return [*groups, everything] if everything else groups


@lru_cache(maxsize=512)
def glob_regex(pattern: str) -> re.Pattern:
    """GitHub Actions 路径过滤的通配：** 跨目录，* 不跨目录。"""
    parts = []
    index = 0
    while index < len(pattern):
        if pattern.startswith("**/", index):
            parts.append("(?:.*/)?")
            index += 3
        elif pattern.startswith("**", index):
            parts.append(".*")
            index += 2
        elif pattern[index] == "*":
            parts.append("[^/]*")
            index += 1
        else:
            parts.append(re.escape(pattern[index]))
            index += 1
    return re.compile("".join(parts) + r"\Z")


def triggers(patterns: List[str], path: str) -> bool:
    """最后一个匹配的模式说了算：! 开头排除，否则纳入。"""
    result = False
    for pattern in patterns:
        negative = pattern.startswith("!")
        if glob_regex(pattern.lstrip("!")).match(path):
            result = not negative
    return result


def workflow_python(repository: Repository) -> List[Tuple[str, str]]:
    """直接运行的 Python 入口及工作目录，包括 unittest discover 实际找到的模块。"""
    found: Set[Tuple[str, str]] = set()
    for _, cwd, script in dotnet_steps():
        for path in PYTHON_SCRIPT.findall(script):
            path = posixpath.normpath(posixpath.join(cwd, path))
            if path in repository.names:
                found.add((path, cwd))
        for options in PYTHON_UNITTEST.findall(script):
            words = shlex.split(options)
            parser = argparse.ArgumentParser(add_help=False)
            parser.add_argument("-s", "--start-directory", default=".")
            parser.add_argument("-p", "--pattern", default="test*.py")
            parser.add_argument("-t", "--top-level-directory")
            parser.add_argument("positional", nargs="*")
            parsed, _ = parser.parse_known_args(words)
            start = posixpath.normpath(posixpath.join(cwd, parsed.positional[0] if parsed.positional else parsed.start_directory))
            start = "" if start == "." else start
            pattern = parsed.positional[1] if len(parsed.positional) > 1 else parsed.pattern
            for name in repository.files:
                directory = posixpath.dirname(name)
                if not fnmatch.fnmatchcase(posixpath.basename(name), pattern) or start and not (directory + "/").startswith(start + "/"):
                    continue
                parts = directory[len(start):].strip("/").split("/") if directory != start else []
                if all(posixpath.join(start, *parts[:depth], "__init__.py") in repository.names for depth in range(1, len(parts) + 1)):
                    found.add((name, cwd))
    return sorted(found)


def python_references(repository: Repository) -> List[Tuple[str, List[Tuple[int, str, bool]]]]:
    """工作流运行的每个 Python 文件及其仓库路径引用。只被测试按名字加载、又被该测试换掉模块级名字的模块（如
    test_check_docs.py 把 check_docs.ROOT 换成临时目录），函数里用到这些名字的路径不算读取仓库。"""
    entries = set(workflow_python(repository))
    sources: Dict[Tuple[str, str], PythonSource] = {}
    loaders: Dict[Tuple[str, str], List[Tuple[Tuple[str, str], Optional[str]]]] = {}
    pending = sorted(entries)
    while pending:
        key = pending.pop()
        if key in sources:
            continue
        path, cwd = key
        source = PythonSource(path, (config.ROOT / path).read_text(encoding="utf-8", errors="replace"), cwd)
        sources[key] = source
        for module, alias in source.loads(repository):
            target = (module, cwd)
            loaders.setdefault(target, []).append((key, alias))
            pending.append(target)
    # 分模块后，读取点可能通过模块别名或 from 导入使用另一个模块公开的路径。
    for (_, cwd), source in sources.items():
        for alias, (module, member) in source.imports.items():
            names = sources[(module, cwd)].names
            if member is None:
                source.names.update({alias + "." + name: value for name, value in names.items() if name.isidentifier()})
            elif member in names:
                source.names.setdefault(alias, names[member])
    result = []
    for key, source in sorted(sources.items()):
        users = loaders.get(key, [])
        rebound: Set[str] = set()
        if key not in entries and users and all(alias for _, alias in users):
            rebound = set.intersection(*(sources[user].rebound(alias) for user, alias in users))  # type: ignore[arg-type]
        result.append((key[0], source.references(rebound)))
    return result


ADD_TO_AREA = "把{what}加进仓库根 scripts/ci_changes.py 里的 dotnet 区域（路径相对仓库根）。"


def paths_check() -> Counter:
    """返回各类来源里对得上仓库文件的引用数，以及其中落在排除区、已被重新纳入的引用数（键「重新纳入」）。"""
    groups = dotnet_paths()
    excluded = [glob_regex(pattern[1:]) for group in groups for pattern in group if pattern.startswith("!")]
    repository = Repository(tracked())
    problems: List[str] = []
    counts: Counter = Counter()

    def check(kind: str, place: str, shown: str, covered: List[str]) -> None:
        if not covered:
            return
        counts[kind] += 1
        missed = [name for name in covered if not any(triggers(group, name) for group in groups)]
        if not missed:
            counts["重新纳入"] += any(regex.match(name) for name in covered for regex in excluded)
        elif len(missed) == 1:
            problems.append(f"{place} 读取 {missed[0]}，但只改它的 PR 不触发 dotnet 区域的作业；{ADD_TO_AREA.format(what='它')}")
        else:
            problems.append(f"{place} 读取 {shown}，其中 {len(missed)} 个文件只改它们的 PR 不触发 dotnet 区域的作业（如 "
                            f"{'、'.join(missed[:3])}）；{ADD_TO_AREA.format(what='它们')}")

    def shown(path: str, complete: bool) -> str:
        return path if complete else path + "…"

    for source in tracked("*.cs"):
        text = (config.ROOT / source).read_text(encoding="utf-8", errors="replace")
        for line, path, complete in csharp_references(text, repository.top):
            check(".NET 源码", f"{source}:{line}", shown(path, complete), repository.covered(path, complete))
    for source in tracked("*.csproj", "*.props", "*.targets"):
        text = (config.ROOT / source).read_text(encoding="utf-8", errors="replace")
        for line, path in msbuild_references(source, text):
            resolved = repository.matching(path) if re.search(r"[*?]", path) else repository.covered(path)
            check("MSBuild 项", f"{source}:{line}", path, resolved)
    for source, references in python_references(repository):
        counts["Python 文件"] += 1
        for line, path, complete in references:
            check("Python", f"{source}:{line}", shown(path, complete), repository.covered(path, complete))
    if counts[".NET 源码"] < 1:
        problems.append("没有找到读取仓库文件的 .NET 源码，请核对扫描范围。")
    if problems:
        raise CheckFailed("\n".join(problems))
    return counts
