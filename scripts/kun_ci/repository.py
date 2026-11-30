"""CI 门禁的仓库文件查询。"""
from __future__ import annotations

import bisect
import re
import subprocess
from pathlib import Path
from typing import Iterable, List, Optional, Tuple

from . import config
from .config import ToolError


def sources(directory: Path) -> List[Path]:
    return [path for path in sorted(directory.rglob("*.cs"))
            if not {"bin", "obj"} & set(path.relative_to(directory).parts)]


def shown(path: Path) -> str:
    """报错里的路径：写成相对仓库根的。"""
    try:
        return path.resolve().relative_to(config.ROOT.resolve()).as_posix()
    except ValueError:
        return str(path)


def tracked(*patterns: str, cwd: Optional[Path] = None) -> List[str]:
    """git 跟踪的文件，路径相对 cwd（缺省是本目录）。"""
    output = subprocess.run(["git", "ls-files", "-z", "--", *patterns], cwd=cwd or config.ROOT, capture_output=True, text=True)
    if output.returncode:
        raise ToolError("git ls-files 失败：" + output.stderr.strip())
    return [name for name in output.stdout.split("\0") if name]


class Repository:
    """git 跟踪的文件，按路径或前缀查。"""

    def __init__(self, files: Iterable[str]) -> None:
        self.files = sorted(files)
        self.names = set(self.files)
        self.top = {name for name in self.files if "/" not in name}

    def covered(self, path: str, complete: bool = True) -> List[str]:
        """完整路径对得上文件本身或目录下的全部文件；不完整的路径（前缀）对得上以它起头的全部文件。"""
        if not path:
            return []
        if complete and path in self.names:
            return [path]
        prefix = path + "/" if complete else path
        start = end = bisect.bisect_left(self.files, prefix)
        while end < len(self.files) and self.files[end].startswith(prefix):
            end += 1
        return self.files[start:end]

    def matching(self, pattern: str) -> List[str]:
        """MSBuild 通配：** 跨目录（可以是零层），* 与 ? 不跨目录。"""
        regex = re.compile(re.escape(pattern).replace(r"\*\*/", "(?:.*/)?").replace(r"\*\*", ".*")
                           .replace(r"\*", "[^/]*").replace(r"\?", "[^/]") + r"\Z")
        return [name for name in self.files if regex.match(name)]


def repository_path(raw: str, complete: bool) -> Optional[Tuple[str, bool]]:
    """把字符串当相对路径读：反斜杠也是分隔符，消去 . 与 ..，返回 (路径, 是否往上爬出了起点)。
    绝对路径、盘符与 URL 返回 None。不完整的路径（前缀）最后一段原样保留，为空即以 / 结尾的目录前缀。"""
    path = raw.replace("\\", "/")
    if not path or path.startswith("/") or ":" in path.split("/", 1)[0]:
        return None
    *segments, last = path.split("/")
    if complete:
        segments.append(last)
    stack: List[str] = []
    climbed = False
    for segment in segments:
        if segment == "..":
            climbed |= not stack
            stack = stack[:-1]
        elif segment not in ("", "."):
            stack.append(segment)
    if not complete:
        stack.append(last)
    return "/".join(stack), climbed


# C# 源码：先词法切出字符串字面量（跳过注释与字符字面量），再按调用与运算符的上下文读成路径。
