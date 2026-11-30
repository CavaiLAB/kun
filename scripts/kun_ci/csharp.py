"""CI 门禁的 C# 和 MSBuild 路径解析。"""
from __future__ import annotations

import bisect
import posixpath
import re
from typing import List, Set, Tuple

from .config import CSHARP_STRING, ESCAPES, MSBUILD_PATH, PATH_CALL, ROOT_LOCATOR
from .repository import repository_path


def skip_char(text: str, index: int) -> int:
    """跳过从 index 起的字符字面量（'a'、'\\''、'\\u0041'）。"""
    end = text.find("'", index + (3 if text.startswith("\\", index + 1) else 2))
    return index + 1 if end < 0 or "\n" in text[index:end] else end + 1


def skip_hole(text: str, index: int, depth: int) -> int:
    """跳过插值洞里的表达式（其中可以嵌套字符串），返回洞的右括号之后。"""
    while index < len(text):
        char = text[index]
        match = CSHARP_STRING.match(text, index) if char in '"@$' else None
        if char == "'":
            index = skip_char(text, index)
            continue
        if match:
            index = read_string(text, match)[0]
            continue
        if char in "({[":
            depth += 1
        elif char in ")}]":
            depth -= 1
            if depth == 0:
                return index + 1
        index += 1
    return len(text)


def read_string(text: str, match: "re.Match[str]") -> Tuple[int, List[str]]:
    """读一个字符串字面量，返回 (结束偏移, 常量段)：插值字符串按洞切段，其余只有一段。"""
    prefix, quotes = match.group(1) or "", match.group(2)
    dollars, verbatim, index = prefix.count("$"), "@" in prefix, match.end()
    segments = [""]
    if len(quotes) >= 3:  # 原始字面量："""…"""，插值时以与 $ 个数相同的 { 开洞
        while index < len(text):
            if text.startswith(quotes, index):
                return index + len(quotes), segments
            if dollars and text.startswith("{" * dollars, index):
                run = dollars
                while text.startswith("{", index + run):
                    run += 1
                segments[-1] += "{" * (run - dollars)  # 多出的 { 是内容
                index = skip_hole(text, index + run, dollars)
                segments.append("")
                continue
            segments[-1] += text[index]
            index += 1
        return len(text), segments
    while index < len(text):
        char = text[index]
        if char == '"':
            if verbatim and text.startswith('"', index + 1):
                segments[-1] += '"'
                index += 2
                continue
            return index + 1, segments
        if char == "\\" and not verbatim:
            escaped = text[index + 1:index + 2]
            segments[-1] += ESCAPES.get(escaped, escaped)
            index += 2
            continue
        if dollars and char in "{}":
            if text.startswith(char * 2, index):
                segments[-1] += char
                index += 2
                continue
            if char == "{":
                index = skip_hole(text, index + 1, 1)
                segments.append("")
                continue
        if char == "\n" and not verbatim:
            return index, segments  # 普通字面量不跨行，没闭合就到行尾为止
        segments[-1] += char
        index += 1
    return len(text), segments


def csharp_strings(text: str) -> Tuple[List[Tuple[int, int, List[str]]], str]:
    """C# 源码里的字符串字面量 (起始偏移, 结束偏移, 常量段)，以及把字面量填成 S、注释填成空格的源码（偏移与换行不变）。"""
    found: List[Tuple[int, int, List[str]]] = []
    masked = list(text)

    def blank(start: int, end: int, fill: str) -> None:
        for position in range(start, end):
            if masked[position] != "\n":
                masked[position] = fill

    index = 0
    while index < len(text):
        char = text[index]
        if text.startswith("//", index):
            end = text.find("\n", index)
            end = len(text) if end < 0 else end
            blank(index, end, " ")
            index = end
        elif text.startswith("/*", index):
            end = text.find("*/", index + 2)
            end = len(text) if end < 0 else end + 2
            blank(index, end, " ")
            index = end
        elif char == "'":
            index = skip_char(text, index)
        elif char in '"@$' and CSHARP_STRING.match(text, index):
            end, segments = read_string(text, CSHARP_STRING.match(text, index))
            found.append((index, end, segments))
            blank(index, end, "S")
            index = end
        else:
            index += 1
    return found, "".join(masked)


def neighbour(masked: str, index: int, step: int) -> str:
    """从 index 起朝 step 方向第一个非空白字符（没有则为空串）。"""
    while 0 <= index < len(masked) and masked[index] in " \t\r\n":
        index += step
    return masked[index] if 0 <= index < len(masked) else ""


def arguments(masked: str, index: int) -> List[Tuple[int, int]]:
    """从左括号之后起，调用的各个顶层实参 (起, 止)，去掉首尾空白。"""
    spans: List[Tuple[int, int]] = []
    depth, start = 0, index
    while index < len(masked):
        char = masked[index]
        if char in "([{":
            depth += 1
        elif char in ")]}" and depth:
            depth -= 1
        elif char == ")" or (char == "," and not depth):
            left = start + len(masked[start:index]) - len(masked[start:index].lstrip())
            right = start + len(masked[start:index].rstrip())
            if right > left:
                spans.append((left, right))
            if char == ")":
                break
            start = index + 1
        index += 1
    return spans


def csharp_references(text: str, top: Set[str]) -> List[Tuple[int, str, bool]]:
    """一个 C# 源文件里写成仓库路径的字符串：(行号, 仓库相对路径, 是否完整)，不完整的是路径前缀。top 是仓库根目录下的文件名。

    - 含 / 或 \\ 的字面量，开头的 ./、../ 去掉（相对某个子目录往上爬回仓库根），如 "docs/x.md"、"../docs/x.md"；
    - Path.Combine / Path.Join 里从第一个实参或紧跟第一个实参起的连续字面量段，拼成一条路径（如 root, "docs", "x.md"）；
      后面还有非字面量实参时只得到前缀，更靠后的字面量段相对未知的子目录，不算；
    - 插值字符串的常量前缀（$"docs/{x}.md"），以及插值洞后以 / 起头的段（$"{root}/docs/x.md"）；字面量后紧跟 + 时也只是前缀，
      前面紧跟 + 时去掉开头的 /（root + "/docs/x.md"）；
    - 单写一个根目录文件名（"AGENTS.md"、Path.Combine(root, "README.md")）只在本文件定位了仓库根（写到 "Kun.slnx"，
      或用到 RepositoryRoot / RepoRoot）时算：README.md 这类常见文件名在别处多半指临时目录或包里的文件。"""
    literals, masked = csharp_strings(text)
    anchored = ROOT_LOCATOR.search(text) is not None
    newlines = [position for position, char in enumerate(text) if char == "\n"]
    found: List[Tuple[int, str, bool]] = []

    def add(offset: int, raw: str, complete: bool, chain: bool) -> None:
        resolved = repository_path(raw, complete)
        if resolved is None or not resolved[0]:
            return
        path, _ = resolved
        if "/" not in raw and "\\" not in raw and (path in top and not anchored or path not in top and not chain):
            return  # 单写一个名字：根目录文件要本文件定位了仓库根；其他名字只在 Path.Combine 的路径段里算
        found.append((bisect.bisect_left(newlines, offset) + 1, path, complete))

    by_span = {(start, end): position for position, (start, end, _) in enumerate(literals)}
    consumed: Set[int] = set()
    for call in PATH_CALL.finditer(masked):
        positions = [by_span.get(span) for span in arguments(masked, call.end())]
        consumed.update(position for position in positions if position is not None)
        first = 0 if positions and positions[0] is not None else 1
        run: List[int] = []
        for position in positions[first:]:
            if position is None:
                break
            run.append(position)
        if not run:
            continue
        values, complete = [], True
        for position in run:
            segments = literals[position][2]
            values.append(segments[0])
            if len(segments) > 1:
                complete = False
                break
        raw = "/".join(values)
        if complete and first + len(run) < len(positions):
            raw, complete = raw + "/", False
        add(literals[run[0]][0], raw, complete, True)

    for position, (start, end, segments) in enumerate(literals):
        if position in consumed:
            continue
        before, after = neighbour(masked, start - 1, -1), neighbour(masked, end, 1)
        head = segments[0][1:] if before == "+" and segments[0][:1] in ("/", "\\") else segments[0]
        add(start, head, len(segments) == 1 and after != "+", False)
        for index, segment in enumerate(segments[1:], 1):
            if segment[:1] in ("/", "\\"):
                add(start, segment[1:], index == len(segments) - 1 and after != "+", False)
    return found


def msbuild_references(source: str, text: str) -> List[Tuple[int, str]]:
    """MSBuild 文件里 Include、Update、Project 属性指向的仓库路径（可以带通配）：(行号, 路径)。
    $(MSBuildThisFileDirectory) 与 $(MSBuildProjectDirectory) 取本文件所在目录，含其他属性、项或元数据引用的跳过。"""
    directory = posixpath.dirname(source)
    found: List[Tuple[int, str]] = []
    for match in MSBUILD_PATH.finditer(text):
        line = text.count("\n", 0, match.start()) + 1
        for item in match.group(1).split(";"):
            item = item.strip().replace("$(MSBuildThisFileDirectory)", "./").replace("$(MSBuildProjectDirectory)", ".")
            if not item or re.search(r"[$@%]\(", item):
                continue
            resolved = repository_path(posixpath.join(directory, item) if directory else item, True)
            if resolved and resolved[0] and not resolved[1]:
                found.append((line, resolved[0]))
    return found


# 工作流运行的 Python：ci.yml 里 dotnet 区域的作业直接运行的脚本与 unittest discover 收集的测试模块，加上它们导入、按路径加载或当脚本运行的
# 本仓库模块。用语法树判断路径以什么为锚，见 PythonSource。
