"""文档示例的示例与页面内容核对。"""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path
from typing import Dict, List, Optional, Tuple

from .guides import (
    ALL,
    AZ_CHECKER,
    AZ_EXPORT,
    AZ_USING,
    Block,
    GS_BUILD,
    GS_ERRORS,
    Ref,
    documented_version,
    load_pages,
    release_line_problems,
)
from .settings import EXAMPLES, Failed, RAN, ROOT, tail


# ---------- JSON 比对 ----------

def compact(value: object) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def compare_json(expected: object, actual: object, volatile: Dict[str, "re.Pattern[str]"], path: str = "$") -> List[str]:
    """逐字段相同，对象的键与顺序也相同；volatile 里的键只要求是匹配该式样的字符串（每次不同的编号）。"""
    if isinstance(expected, dict):
        if not isinstance(actual, dict):
            return [f"{path} 是 {compact(actual)}，页面上是对象"]
        if list(expected) != list(actual):
            return [f"{path} 的键是 {list(actual)}，页面上是 {list(expected)}"]
        problems: List[str] = []
        for key, value in expected.items():
            pattern = volatile.get(key)
            if pattern is not None:
                if not isinstance(value, str) or not pattern.fullmatch(value):
                    problems.append(f"页面上 {path}.{key} 的样例值 {compact(value)} 不是这种编号")
                if not isinstance(actual[key], str) or not pattern.fullmatch(actual[key]):
                    problems.append(f"{path}.{key} 是 {compact(actual[key])}，不是页面上那种每次不同的编号")
            else:
                problems += compare_json(value, actual[key], volatile, f"{path}.{key}")
        return problems
    if isinstance(expected, list):
        if not isinstance(actual, list) or len(actual) != len(expected):
            return [f"{path} 是 {compact(actual)}，页面上是 {compact(expected)}"]
        return [problem for index, (item, other) in enumerate(zip(expected, actual))
                for problem in compare_json(item, other, volatile, f"{path}[{index}]")]
    if type(expected) is not type(actual) or expected != actual:
        return [f"{path} 是 {compact(actual)}，页面上是 {compact(expected)}"]
    return []


def subset_problems(part: object, whole: object, path: str = "$") -> List[str]:
    """part 是 whole 的节选：对象只看 part 里有的键，数组一样长、逐项是节选，其余的值相同。"""
    if isinstance(part, dict):
        if not isinstance(whole, dict):
            return [f"{path} 在文件里是 {compact(whole)}，页面上是对象"]
        problems: List[str] = []
        for key, value in part.items():
            if key not in whole:
                problems.append(f"{path}.{key} 在文件里没有")
            else:
                problems += subset_problems(value, whole[key], f"{path}.{key}")
        return problems
    if isinstance(part, list):
        if not isinstance(whole, list) or len(part) != len(whole):
            return [f"{path} 在文件里是 {compact(whole)}，页面上是 {compact(part)}"]
        return [problem for index, (item, other) in enumerate(zip(part, whole))
                for problem in subset_problems(item, other, f"{path}[{index}]")]
    if type(part) is not type(whole) or part != whole:
        return [f"{path} 在文件里是 {compact(whole)}，页面上是 {compact(part)}"]
    return []


def last_json(output: str) -> object:
    """命令输出里最后一行 JSON。"""
    for line in reversed(output.strip().split("\n")):
        line = line.strip()
        if line.startswith(("{", "[")):
            try:
                return json.loads(line)
            except ValueError:
                continue
    raise Failed(f"命令输出里没有 JSON：\n{tail(output)}")


# ---------- 插入片段 ----------

def anchored(text: str, anchor: str) -> int:
    lines = text.split("\n")
    hits = [index for index, line in enumerate(lines) if line.strip().startswith(anchor)]
    if len(hits) != 1:
        raise Failed(f"以「{anchor}」开头的行出现 {len(hits)} 次，应恰好一次。")
    return hits[0]


def insert(text: str, anchor: str, snippet: str, after: bool, blank: bool = False) -> str:
    """在以 anchor 开头的那一行之前或之后插入 snippet，按那一行的缩进；blank 时与原文隔一个空行。"""
    lines = text.split("\n")
    index = anchored(text, anchor)
    indent = re.match(r"\s*", lines[index]).group(0)  # type: ignore[union-attr]
    added = [indent + line if line else line for line in snippet.split("\n")]
    if blank:
        added = [""] + added if after else added + [""]
    position = index + 1 if after else index
    return "\n".join(lines[:position] + added + lines[position:])


def remove(text: str, anchor: str) -> str:
    lines = text.split("\n")
    index = anchored(text, anchor)
    return "\n".join(lines[:index] + lines[index + 1:])


def split_snippet(text: str) -> Tuple[str, str]:
    """「文案的语言」那段：空行前是服务登记，空行后是中间件。"""
    parts = text.split("\n\n")
    if len(parts) != 2:
        raise Failed("「文案的语言」的代码块应是两段（服务登记、中间件），中间隔一个空行。")
    return parts[0], parts[1]


def localized(program: str, snippet: str) -> str:
    services, middleware = split_snippet(snippet)
    return insert(insert(program, GS_BUILD, services, after=False, blank=True), GS_ERRORS, middleware, after=True)


def with_http_endpoint(program: str, using: str, register: str, endpoint: str) -> str:
    program = insert(program, AZ_USING, using, after=True)
    program = insert(program, AZ_CHECKER, register, after=True)
    return insert(program, AZ_EXPORT, endpoint, after=False, blank=True)


# ---------- check ----------

def check(root: Path = ROOT) -> List[str]:
    """不要 .NET 的那部分核对，返回发现的问题。"""
    problems: List[str] = []
    try:
        pages = load_pages(root)
        documented = documented_version(list(pages.values()))
    except Failed as error:
        return [str(error)]
    mapped = set()
    for example in ALL:
        page = pages[example.slug]
        problems.extend(page.problems)
        problems.extend(release_line_problems(example, page, documented))
        used = set()

        def find(ref: Ref) -> Optional[Block]:
            try:
                block = page.find(ref)
            except Failed as error:
                problems.append(str(error))
                return None
            used.add(block)
            return block

        for relative, ref in example.files.items():
            path = root / EXAMPLES / example.slug / relative
            mapped.add(path)
            block = find(ref)
            if block is None:
                continue
            if not path.is_file():
                problems.append(f"{page.name}:{block.line} 的代码块应有对应的文件 {path.relative_to(root).as_posix()}，现在没有。")
                continue
            text = path.read_text(encoding="utf-8")
            if text != block.text + "\n":
                expected, actual = block.text.split("\n"), text.rstrip("\n").split("\n")
                differ = next((index for index, (left, right) in enumerate(zip(expected, actual)) if left != right),
                              min(len(expected), len(actual)))
                left = expected[differ] if differ < len(expected) else "（页面上到此为止）"
                right = actual[differ] if differ < len(actual) else "（文件到此为止）"
                problems.append(f"{page.name}:{block.line} 的代码块与 {path.relative_to(root).as_posix()} 不一致，"
                                f"从第 {differ + 1} 行起：页面「{left}」，文件「{right}」。页面与文件要一起改。")
        for name, ref in example.blocks.items():
            block = find(ref)
            if block is not None and ref.lang == "json":
                try:
                    json.loads(block.text)
                except ValueError as error:
                    problems.append(f"{page.name}:{block.line} 的 JSON（{name}）读不了：{error}")
        for name, (ref, target) in example.excerpts.items():
            block = find(ref)
            if block is None:
                continue
            try:
                part = json.loads(block.text)
                whole = json.loads((root / target).read_text(encoding="utf-8"))
            except (OSError, ValueError) as error:
                problems.append(f"{page.name}:{block.line} 的节选（{name}）或 {target} 读不了：{error}")
                continue
            for problem in subset_problems(part, whole):
                problems.append(f"{page.name}:{block.line} 节选自 {target}，{problem}。")
        for literal in example.prose:
            if literal not in page.text:
                problems.append(f"{page.name} 里找不到「{literal}」：示例照这句断言，说明改了，示例的断言也要跟着改。")
        for relative, anchor in example.anchors:
            path = root / EXAMPLES / example.slug / relative
            if path.is_file():
                try:
                    anchored(path.read_text(encoding="utf-8"), anchor)
                except Failed as error:
                    problems.append(f"{path.relative_to(root).as_posix()}：{error}")
        for section in example.skipped:
            if section not in page.sections:
                problems.append(f"{page.name} 里没有小节「{section}」：不跑的小节改名或删了，scripts/docs_examples.py 跟着改。")
        for block in page.blocks:
            if block not in used and block.section not in example.skipped:
                problems.append(f"{page.name}:{block.line} 的 {block.lang} 代码块（小节「{block.section}」）没有示例的步骤用到："
                                "在 scripts/docs_examples.py 里给它加步骤，或者写明不跑的原因。")
        ran = RAN.findall(page.text)
        if len(ran) != 1:
            problems.append(f"{page.name} 里应有一句「在 <日期> 用 .NET SDK <版本>、Kun <版本> 照着跑过一遍」，现有 {len(ran)} 句。")
        elif ran[0][2] != documented:
            problems.append(f"{page.name} 里「照着跑过一遍」那句的 Kun 版本是 {ran[0][2]}，页面上装的是 {documented}。")
    folder = root / EXAMPLES
    for path in example_files(root):
        if path not in mapped and path != folder / "README.md":
            problems.append(f"{path.relative_to(root).as_posix()} 不对应页面上的代码块：删掉，或者在 scripts/docs_examples.py 里登记。")
    return problems


def example_files(root: Path) -> List[Path]:
    """samples/docs/ 下的文件：在 git 检出里取跟踪的与没被忽略的（编辑器、系统留下的忽略文件不算），不在检出里就逐个列出。"""
    folder = root / EXAMPLES
    result = subprocess.run(["git", "-C", str(root), "ls-files", "-co", "--exclude-standard", "-z", "--", EXAMPLES.as_posix()],
                            capture_output=True, text=True)
    if result.returncode == 0 and (root / ".git").exists():
        return sorted(root / name for name in result.stdout.split("\0") if name and (root / name).is_file())
    return sorted(path for path in folder.rglob("*") if path.is_file()) if folder.is_dir() else []
