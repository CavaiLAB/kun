"""文档示例的页面、示例与发布命令。"""
from __future__ import annotations

import re
import shlex
from pathlib import Path
from typing import Dict, List, NamedTuple, Optional, Sequence, Tuple

from .settings import Failed, REPOSITORY, ROOT, ToolError, VERSION_TOKEN


# ---------- 页面 ----------

class Block(NamedTuple):
    section: str
    lang: str
    text: str
    line: int


class Ref(NamedTuple):
    """页面上的一个代码块：所在的二级标题（去掉 {#锚点}）、语言、同一小节同一语言里的第几个（从 0 数）。"""
    section: str
    lang: str
    index: int = 0


def split_row(line: str) -> List[str]:
    body = line.strip()
    body = body[1:] if body.startswith("|") else body
    body = body[:-1] if body.endswith("|") and not body.endswith("\\|") else body
    cells, current, index = [], "", 0
    while index < len(body):
        if body.startswith("\\|", index):
            current, index = current + "|", index + 2
            continue
        if body[index] == "|":
            cells.append(current.strip())
            current = ""
        else:
            current += body[index]
        index += 1
    cells.append(current.strip())
    return cells


FENCE = re.compile(r"(?P<indent>[ \t>]*)(?P<marker>`{3,}|~{3,})(?P<info>.*)")


def dedent(line: str, width: int) -> str:
    """列表里缩进的代码块：每行去掉围栏前那么多的空格，不够就去掉有的。"""
    spaces = len(line) - len(line.lstrip(" "))
    return line[min(width, spaces):]


class Page:
    """一篇页面：按二级标题分节的代码块与表格。

    代码块认顶格的与列表里用空格缩进的，``` 与 ~~~ 两种围栏都认（围栏长度不限，收尾的围栏不短于开头的）。
    引用块里的、用 Tab 缩进的认不出来，记进 problems，由 check 报出来，免得网站照常显示、示例却看不见它。
    """

    def __init__(self, path: Path, root: Path = ROOT) -> None:
        self.path = path
        self.name = path.relative_to(root).as_posix()
        self.text = path.read_text(encoding="utf-8")
        self.blocks: List[Block] = []
        self.tables: Dict[str, List[List[List[str]]]] = {}
        self.sections: List[str] = []
        self.problems: List[str] = []
        lines = self.text.split("\n")
        index, section, table = 0, "", []  # type: Tuple[int, str, List[List[str]]]
        if lines and lines[0] == "---":
            index = lines.index("---", 1) + 1
        while index < len(lines):
            line = lines[index]
            if table and not line.startswith("|"):
                self.tables.setdefault(section, []).append(table)
                table = []
            fence = FENCE.fullmatch(line)
            if fence and fence.group("marker")[0] == "`" and "`" in fence.group("info"):
                fence = None  # 一行里的行内代码，不是围栏
            if fence:
                indent, marker, start, body = fence.group("indent"), fence.group("marker"), index + 1, []
                quoted = bool(indent.strip(" "))
                if quoted:
                    self.problems.append(f"{self.name}:{start} 的代码块在引用块里或用了 Tab 缩进，示例认不出来："
                                         "改成顶格的围栏，在列表里就用空格缩进。")
                closing = re.compile((r"[ \t>]*" if quoted else r" *") + re.escape(marker[0]) + "{%d,}[ \t]*" % len(marker))
                index += 1
                while index < len(lines) and not closing.fullmatch(lines[index]):
                    body.append(dedent(lines[index], len(indent)))
                    index += 1
                if index == len(lines):
                    raise ToolError(f"{self.name}:{start}：代码块没有收尾")
                words = fence.group("info").split()
                self.blocks.append(Block(section, words[0] if words else "", "\n".join(body), start))
            elif line.startswith("|"):
                table.append(split_row(line))
            else:
                heading = re.match(r"^(#{1,2})\s+(.*?)\s*$", line)
                if heading:
                    section = re.sub(r"\s*\{#[^}]*\}$", "", heading.group(2)) if len(heading.group(1)) == 2 else ""
                    if section:
                        self.sections.append(section)
            index += 1
        if table:
            self.tables.setdefault(section, []).append(table)

    def find(self, ref: Ref) -> Block:
        found = [block for block in self.blocks if block.section == ref.section and block.lang == ref.lang]
        if ref.index >= len(found):
            raise Failed(f"{self.name}：小节「{ref.section}」里没有第 {ref.index + 1} 个 {ref.lang} 代码块（现有 {len(found)} 个）。")
        return found[ref.index]

    def table(self, section: str) -> List[List[str]]:
        """小节里唯一的表格，去掉分隔行。"""
        tables = self.tables.get(section, [])
        if len(tables) != 1:
            raise Failed(f"{self.name}：小节「{section}」里应有一张表，现有 {len(tables)} 张。")
        return [row for row in tables[0] if not all(re.fullmatch(r":?-{3,}:?", cell) for cell in row)]


def command_lines(text: str) -> List[str]:
    """代码块里的命令：去掉空行与注释，行尾的反斜杠接下一行。"""
    lines, pending = [], ""
    for raw in text.split("\n"):
        line = pending + raw
        if line.rstrip().endswith("\\"):
            pending = line.rstrip()[:-1].rstrip() + " "
            continue
        pending = ""
        if line.strip() and not line.lstrip().startswith("#"):
            lines.append(line.strip())
    return lines


# ---------- 示例 ----------

class Example(NamedTuple):
    slug: str
    page: str
    # samples/docs/<slug>/ 下的文件 ⇔ 页面上整段写进这个文件的代码块，逐字一致。
    files: Dict[str, Ref]
    # 示例的步骤用到的命令块、输出块与插入的片段。
    blocks: Dict[str, Ref]
    # 页面上节选的 JSON ⇔ 仓库里的文件：节选里的每个字段文件里都有、值相同，数组一样长。
    excerpts: Dict[str, Tuple[Ref, str]]
    # 步骤里照说明断言的字面：页面上要有这些字。
    prose: Tuple[str, ...]
    # 插入片段、删行要找的行：(文件, 去掉缩进后的开头)，在文件里恰好出现一次。
    anchors: Tuple[Tuple[str, str], ...]
    # 不跑的小节与原因；这些小节以外的代码块都要有示例的步骤用到。
    skipped: Dict[str, str]


GS_BUILD = "var app = builder.Build();"
GS_ERRORS = "app.UseKunErrors();"
AZ_USING = "using Kun.Authorization;"
AZ_CHECKER = "builder.Services.AddSingleton<IPermissionChecker, DemoPermissionChecker>();"
AZ_EXPORT = 'app.MapPost("/notes/export",'
AZ_BEHAVIOR = "m.AddPermissionBehavior<ExportNotesCommand, Result<ExportResult>>(Result<ExportResult>.Fail);"
AZ_MISSING_BEHAVIOR = "受保护请求未装配权限行为：ExportNotesCommand"
AZ_LIBRARY_MODE = "授权已使用库模式，只检查 IPermissionChecker，不写决策审计、不比对身份修订。"
WAC_TIER_POINTER = ".qian-plugin/plugin.json#/runtime/form"
WAC_IN_SYNC = {"changed": [], "applied": False}
WAC_TOOL_FIELDS = ("inputSchema", "outputSchema", "schemaSha256")

GETTING_STARTED = Example(
    slug="getting-started",
    page="website/docs/start/getting-started.md",
    files={"Hello.Kun/Program.cs": Ref("2 写一个命令", "csharp")},
    blocks={
        "install": Ref("1 建项目，装包", "bash"),
        "run": Ref("3 跑起来", "bash", 0),
        "create": Ref("3 跑起来", "bash", 1),
        "created": Ref("3 跑起来", "json", 0),
        "taken": Ref("3 跑起来", "json", 1),
        "missing": Ref("3 跑起来", "bash", 2),
        "not-found": Ref("3 跑起来", "json", 2),
        "localization": Ref("文案的语言", "csharp"),
    },
    excerpts={},
    prose=("`200`", "`409`", "`Content-Type: application/problem+json`", "`Content-Language: en`", "`Title already exists`"),
    anchors=(("Hello.Kun/Program.cs", GS_BUILD), ("Hello.Kun/Program.cs", GS_ERRORS)),
    skipped={},
)

WRITE_A_COMPONENT = Example(
    slug="write-a-component",
    page="website/docs/start/guides/write-a-component.md",
    files={
        "notes-demo/Acme.Notes/NotesPlugin.cs": Ref("2 写入口与能力", "csharp"),
        "notes-demo/notes/.qian-plugin/plugin.json": Ref("3 手写清单", "json"),
        "notes-demo/NotesHost/Program.cs": Ref("5 装进宿主", "csharp"),
    },
    blocks={
        "install": Ref("1 建类库，装包", "bash"),
        "folders": Ref("3 手写清单", "bash"),
        "build": Ref("4 用清单工具派生", "bash", 0),
        "check": Ref("4 用清单工具派生", "bash", 1),
        "drift": Ref("4 用清单工具派生", "json", 0),
        "sync": Ref("4 用清单工具派生", "bash", 2),
        "synced": Ref("4 用清单工具派生", "json", 1),
        "tool": Ref("4 用清单工具派生", "json", 2),
        "host": Ref("5 装进宿主", "bash", 0),
        "run-host": Ref("5 装进宿主", "bash", 1),
        "host-output": Ref("5 装进宿主", "text"),
    },
    excerpts={},
    prose=("退出码是 1", "`sync` 退出码 0", '`{"changed":[],"applied":false}`', *(f"`{field}`" for field in WAC_TOOL_FIELDS),
           f"`{WAC_TIER_POINTER}`", "退出 2"),
    anchors=(),
    skipped={"无代码的组件": "命令行 qian 没有发布成包，要从仓库构建，装前端依赖要 GitHub Packages 的令牌；"
                            "skill-only 模板由 packages/qian-cli 的测试覆盖（CI 的「声明式表面」）"},
)

AUTHORIZATION = Example(
    slug="authorization-dotnet",
    page="website/docs/start/guides/authorization-dotnet.md",
    files={"Notes.Authz/Program.cs": Ref("2 写命令与判定器", "csharp")},
    blocks={
        "install": Ref("1 建项目，装包", "bash"),
        "tokens": Ref("3 签本机测试令牌", "bash"),
        "run": Ref("4 跑起来", "bash", 0),
        "variables": Ref("4 跑起来", "bash", 1),
        "requests": Ref("4 跑起来", "bash", 2),
        "unauthenticated": Ref("4 跑起来", "json", 0),
        "denied": Ref("4 跑起来", "json", 1),
        "exported": Ref("4 跑起来", "json", 2),
        "platform-package": Ref("5 再接 HTTP 端点", "bash"),
        "using": Ref("5 再接 HTTP 端点", "csharp", 0),
        "register": Ref("5 再接 HTTP 端点", "csharp", 1),
        "endpoint": Ref("5 再接 HTTP 端点", "csharp", 2),
    },
    excerpts={
        "permissions": (Ref("6 平台模式：权限引擎", "json", 0), "samples/Kun.Sample.Crm/metadata/permissions.json"),
        "roles": (Ref("6 平台模式：权限引擎", "json", 1), "samples/Kun.Sample.Crm/metadata/roles.json"),
    },
    prose=("不带令牌是 401", "alice 有导出权限是 200", AZ_MISSING_BEHAVIOR, "500 的 `INTERNAL`", AZ_LIBRARY_MODE),
    anchors=(("Notes.Authz/Program.cs", AZ_USING), ("Notes.Authz/Program.cs", AZ_CHECKER),
             ("Notes.Authz/Program.cs", AZ_EXPORT), ("Notes.Authz/Program.cs", AZ_BEHAVIOR)),
    skipped={"gRPC 方法": "页面上写明没有单独演示；客户参考应用的测试覆盖 gRPC 与 HTTP 对同一权限点判定一致"},
)

ALL: Tuple[Example, ...] = (GETTING_STARTED, WRITE_A_COMPONENT, AUTHORIZATION)


def load_pages(root: Path = ROOT) -> Dict[str, Page]:
    return {example.slug: Page(root / example.page, root) for example in ALL}


def documented_version(pages: Sequence[Page]) -> str:
    """三篇页面里的 Kun 版本号：发布版本处处相同，程序集版本是它的数字部分加 .0。"""
    releases: Dict[str, List[str]] = {}
    assemblies: Dict[str, List[str]] = {}
    for page in pages:
        for match in VERSION_TOKEN.finditer(page.text):
            place = f"{page.name}:{page.text.count(chr(10), 0, match.start()) + 1}"
            if match.group(2) == ".0":
                assemblies.setdefault(match.group(1), []).append(place)
            else:
                releases.setdefault(match.group(0), []).append(place)
    if len(releases) != 1:
        shown = "；".join(f"{version}（{'、'.join(places[:3])}{' 等' if len(places) > 3 else ''}）" for version, places in sorted(releases.items()))
        raise Failed(f"三篇页面里的 Kun 版本号应处处相同，现在是：{shown or '一个也没有'}。")
    documented = next(iter(releases))
    numeric = documented.split("-")[0]
    for version, places in assemblies.items():
        if version != numeric:
            raise Failed(f"程序集版本 {version}.0（{'、'.join(places)}）与页面上的 Kun 版本 {documented} 对不上，应为 {numeric}.0。")
    return documented


# ---------- 只在发版后执行的两行 ----------

# 平时用本地包源跑，这两行不执行（清单工具用当前检出构建，包源映射用工作目录里的）；check 按页面上的版本号核对写法，
# 免得地址写错、标签漏了 v、目录名对不上，要等包发布以后才发现。
RELEASE_LINES = {WRITE_A_COMPONENT.slug: "克隆发布标签", AUTHORIZATION.slug: "下载发布页的 NuGet.config"}


def clones_release(words: Sequence[str]) -> bool:
    return list(words[:2]) == ["git", "clone"]


def downloads_release_config(words: Sequence[str]) -> bool:
    return words[:1] == ["curl"] and any(word.startswith("https://") and word.endswith("/NuGet.config") for word in words)


def clone_arguments(words: Sequence[str]) -> Tuple[Optional[str], List[str]]:
    """git clone 后面的参数：--branch 的值，与位置参数（仓库地址、目录）。"""
    branch, positional, index = None, [], 0
    while index < len(words):
        word = words[index]
        if word in ("--branch", "-b", "--depth", "--origin", "-o", "--filter", "--reference", "--config", "-c", "--jobs", "-j"):
            if word in ("--branch", "-b") and index + 1 < len(words):
                branch = words[index + 1]
            index += 2
            continue
        if word.startswith("--branch="):
            branch = word.split("=", 1)[1]
        elif not word.startswith("-"):
            positional.append(word)
        index += 1
    return branch, positional


def release_line_problems(example: Example, page: Page, documented: str) -> List[str]:
    """克隆发布标签、下载发布页 NuGet.config 的写法，与后面的命令找清单工具用的目录。"""
    problems: List[str] = []
    tag = "v" + documented
    folder = "kun-" + tag
    found = set()
    for block in page.blocks:
        if block.lang != "bash":
            continue
        for line in command_lines(block.text):
            try:
                words = shlex.split(line)
            except ValueError:
                continue
            where = f"{page.name}:{block.line} 的 `{line}`"
            if clones_release(words):
                found.add("克隆发布标签")
                branch, positional = clone_arguments(words[2:])
                if branch != tag:
                    now = f"现在是 {branch}" if branch else "现在没写，克隆的是缺省分支"
                    problems.append(f"{where}：要克隆发布标签 {tag}（--branch {tag}），{now}。")
                if positional[:1] != [REPOSITORY + ".git"]:
                    problems.append(f"{where}：仓库地址应是 {REPOSITORY}.git。")
                if positional[1:] != [folder]:
                    problems.append(f"{where}：要写明克隆到 {folder}，后面的命令按这个目录找清单工具。")
            elif downloads_release_config(words):
                found.add("下载发布页的 NuGet.config")
                url = next(word for word in words if word.startswith("https://"))
                expected = f"{REPOSITORY}/releases/download/{tag}/NuGet.config"
                if url != expected:
                    problems.append(f"{where}：下载地址应是 {expected}。")
                flags = "".join(word[1:] for word in words if re.fullmatch(r"-[A-Za-z]+", word))
                if "f" not in flags and "--fail" not in words:
                    problems.append(f"{where}：要带 -f，下载失败时报错，不然 404 的页面会被存成 NuGet.config。")
                option = next((word for word in ("-o", "--output") if word in words[:-1]), None)
                saved = words[words.index(option) + 1] if option else ("NuGet.config" if "O" in flags or "--remote-name" in words else None)
                if saved != "NuGet.config":
                    problems.append(f"{where}：要存成项目目录里的 NuGet.config（-o NuGet.config）。")
        for match in re.finditer(r"(?:^|[\s=\"'])([^\s=\"']+)/tools/Kun\.Plugin\.Tool\b", block.text, re.MULTILINE):
            if match.group(1) != folder:
                problems.append(f"{page.name}:{block.line} 按 {match.group(1)}/ 找清单工具，克隆发布标签的目录是 {folder}。")
            elif "克隆发布标签" not in found:
                problems.append(f"{page.name}:{block.line} 按 {folder}/ 找清单工具，在这之前却没有克隆发布标签的那一行。")
    wanted = RELEASE_LINES.get(example.slug)
    if wanted and wanted not in found:
        problems.append(f"{page.name} 里应有一行{wanted}：发版后照页面跑要用它。")
    return problems
