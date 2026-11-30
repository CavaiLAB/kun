"""文档示例的验收编排与版本更新。"""
from __future__ import annotations

import datetime
import json
import os
import re
import shutil
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

from . import settings as defaults
from .checks import check
from .guides import AUTHORIZATION, Example, documented_version, load_pages
from .reader import Reader, Settings
from .scenarios import FLOWS
from .settings import (
    Failed,
    GITHUB_PACKAGES,
    NUGET_ORG,
    RAN,
    RELEASE,
    ROOT,
    SECRETS,
    ToolError,
    VERSION_TOKEN,
)
from .terminal import without_locale


# ---------- run ----------

def reader_environment(work: Path) -> Dict[str, str]:
    """读者的环境：HOME 与 NuGet 的目录都在工作目录里；不带读包令牌；构建完不留常驻进程；
    不带机器的语言设置与 .NET 的全球化开关（界面语言由终端与服务进程固定，页面假定 ICU 正常可用）。"""
    dropped = ("MSBUILD", "MSBuild", "NUGET_", "ASPNETCORE_", "DOTNET_ENVIRONMENT", "DOTNET_USER_SECRETS", "APPDATA",
               "DOTNET_SYSTEM_GLOBALIZATION_")
    env = without_locale({key: value for key, value in os.environ.items() if key not in SECRETS and not key.startswith(dropped)})
    nuget = work / ".nuget"
    env.update({
        "HOME": str(work / "home"),
        "NUGET_PACKAGES": str(nuget / "packages"),
        "NUGET_HTTP_CACHE_PATH": str(nuget / "http-cache"),
        "NUGET_SCRATCH": str(nuget / "scratch"),
        "NUGET_PLUGINS_CACHE_PATH": str(nuget / "plugins-cache"),
        "DOTNET_NOLOGO": "1",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
        "MSBUILDDISABLENODEREUSE": "1",
        "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER": "1",
        "UseSharedCompilation": "false",
        "TERM": "dumb",
    })
    (work / "home").mkdir(parents=True, exist_ok=True)
    # 读者在终端里跑 curl 看不到进度条；这里的输出接的是管道，curl 会把进度条写进标准错误，与响应混在一起。
    (work / "home" / ".curlrc").write_text("--no-progress-meter\n", encoding="utf-8")
    return env


def local_config(packages: Path) -> str:
    root = ET.Element("configuration")
    sources = ET.SubElement(root, "packageSources")
    ET.SubElement(sources, "clear")
    ET.SubElement(sources, "add", key="kun-local", value=str(packages))
    ET.SubElement(sources, "add", key="nuget.org", value=NUGET_ORG)
    mapping = ET.SubElement(root, "packageSourceMapping")
    ET.SubElement(ET.SubElement(mapping, "packageSource", key="kun-local"), "package", pattern="Kun.*")
    ET.SubElement(ET.SubElement(mapping, "packageSource", key="nuget.org"), "package", pattern="*")
    ET.indent(root) if hasattr(ET, "indent") else None
    return ET.tostring(root, encoding="unicode") + "\n"


def platform_ids(config: Path) -> List[str]:
    """发布页 NuGet.config 里映射到 GitHub Packages 的包。"""
    if not config.is_file():
        return []
    document = ET.parse(config).getroot()
    keys = {item.get("key") for item in document.iter("add") if GITHUB_PACKAGES in (item.get("value") or "")}
    return sorted((item.get("pattern") or "").lower() for source in document.iter("packageSource") if source.get("key") in keys
                  for item in source.iter("package"))


def source_problems(settings: Settings, platform: Sequence[str]) -> Tuple[List[str], int]:
    """装进缓存的 Kun 包：版本是这次的版本，来源与页面写的一致。"""
    problems: List[str] = []
    cache = Path(settings.env["NUGET_PACKAGES"])
    metadata = sorted(cache.glob("kun.*/*/.nupkg.metadata"))
    for path in metadata:
        identity, version = path.parent.parent.name, path.parent.name
        source = (json.loads(path.read_text(encoding="utf-8")).get("source") or "").rstrip("/")
        if version != settings.version.lower():
            problems.append(f"{identity} 装的是 {version}，应为 {settings.version}")
        if settings.feed == "local":
            wanted = str(settings.packages).rstrip("/")
        elif identity in platform:
            wanted = "GitHub Packages"
            if GITHUB_PACKAGES not in source:
                problems.append(f"平台档的 {identity} 来自 {source}，页面上写的是 GitHub Packages")
            continue
        else:
            wanted = NUGET_ORG
        if source != wanted.rstrip("/"):
            problems.append(f"{identity} 来自 {source}，应来自 {wanted}")
    return problems, len(metadata)


def annotate(kind: str, title: str, message: str) -> None:
    """GitHub Actions 的运行注记（error、notice），显示在运行的摘要页上。"""
    escaped = message.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
    defaults.say(f"::{kind} title={title}::{escaped}")


def summary(lines: Sequence[str]) -> None:
    target = os.environ.get("GITHUB_STEP_SUMMARY")
    if target:
        with open(target, "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")


def version_key(version: str) -> Tuple[int, int, int, int, int]:
    """发布版本的先后：按日期；同一天 beta 在前、正式版居中、hotfix 在后，编号按数字比。"""
    match = re.fullmatch(r"(\d{4})\.(\d{1,2})\.(\d{1,2})(?:-(beta|hotfix)\.(\d+))?", version)
    if not match:
        raise ToolError(f"版本 {version} 不是发布版本的写法。")
    stage = {"beta": 0, None: 1, "hotfix": 2}[match.group(4)]
    return int(match.group(1)), int(match.group(2)), int(match.group(3)), stage, int(match.group(5) or 0)


def bump_hint(version: str, documented: str, sdk: str, today: str) -> List[str]:
    """发版后照页面跑通了：这次的版本比页面上写的新，给出把页面改过去的命令；更旧的不建议往回改；相同的什么也不说。"""
    if version_key(version) > version_key(documented):
        return ["", f"示例用 {version} 照页面跑通了，页面上写的还是 {documented}。把页面改到 {version}：", "",
                f"`python3 scripts/docs_examples.py bump --version {version} --sdk {sdk} --date {today}`", "",
                "再跑一遍 check，提 PR。"]
    if version_key(version) < version_key(documented):
        return ["", f"这次的版本 {version} 比页面上写的 {documented} 旧，页面不用改。"]
    return []


def run(selected: Sequence[Example], feed_kind: str, version: Optional[str], packages: Optional[Path],
        work: Optional[Path], keep: bool) -> int:
    problems = check()
    if problems:
        for problem in problems:
            defaults.say(problem)
        defaults.say("页面与示例对不上，先改好再跑（python3 scripts/docs_examples.py check）。")
        return 1
    pages = load_pages()
    documented = documented_version(list(pages.values()))
    version = version or documented
    if not RELEASE.fullmatch(version):
        raise ToolError(f"版本 {version} 不是发布版本的写法。")
    if feed_kind == "local":
        if packages is None or not packages.is_dir():
            raise ToolError("local 模式要 --packages <本地包源目录>（先跑 feed）。")
        packages = packages.resolve()
        if not list(packages.glob(f"Kun.*.{version}.nupkg")):
            raise ToolError(f"{packages} 里没有版本 {version} 的 Kun 包。")
    secrets = {key: os.environ[key] for key in SECRETS if os.environ.get(key)}
    if feed_kind == "published" and AUTHORIZATION in selected and len(secrets) != len(SECRETS):
        raise ToolError("published 模式要环境变量 KUN_PLATFORM_FEED_USER 与 KUN_PLATFORM_FEED_TOKEN（在 .NET 里接权限第 5 步装平台档的包）。")
    created = work is None
    work = Path(tempfile.mkdtemp(prefix="kun-docs-examples-")) if work is None else work.resolve()
    if work == ROOT or ROOT in work.parents:
        raise ToolError("工作目录要在仓库外面：仓库里的 NuGet.config、构建基线会影响读者的项目。")
    if work.exists() and any(work.iterdir()) and not created:
        raise ToolError(f"{work} 不是空目录。")
    work.mkdir(parents=True, exist_ok=True)
    env = reader_environment(work)
    if feed_kind == "local":
        assert packages is not None
        (work / "NuGet.config").write_text(local_config(packages), encoding="utf-8")
    shutil.copyfile(ROOT / "global.json", work / "global.json")
    sdk = subprocess.run(["dotnet", "--version"], cwd=work, env=env, capture_output=True, text=True).stdout.strip()
    settings = Settings(feed_kind, version, documented, packages, work, env, secrets)
    origin = (f"本地包源 {packages}（当前源码，版本 {version}）" if feed_kind == "local"
              else f"已发布的包（版本 {version}：内核档 nuget.org，平台档 GitHub Packages）")
    defaults.say(f"照页面跑示例：{origin}；页面上写的版本 {documented}；.NET SDK {sdk or '?'}；工作目录 {work}")
    outcomes: List[Tuple[Example, Optional[str], float]] = []
    for example in selected:
        defaults.say()
        defaults.say(f"== {example.slug}（{example.page}）")
        started = time.monotonic()
        reader = Reader(example, pages[example.slug], settings)
        try:
            FLOWS[example.slug](reader)
            outcomes.append((example, None, time.monotonic() - started))
            defaults.say(f"== {example.slug}：通过")
        except Failed as error:
            outcomes.append((example, str(error), time.monotonic() - started))
            defaults.say(f"== {example.slug}：不通过\n{error}")
            if os.environ.get("GITHUB_ACTIONS"):
                annotate("error", f"使用文档示例 {example.slug}", str(error).splitlines()[0])
        finally:
            reader.close()
    platform = platform_ids(work / AUTHORIZATION.slug / "Notes.Authz" / "NuGet.config")
    sources, count = source_problems(settings, platform)
    if sources:
        outcomes.append((Example("包来源", "", {}, {}, {}, (), (), {}), "；".join(sources), 0.0))
    failed = [outcome for outcome in outcomes if outcome[1]]
    lines = ["## 使用文档的示例", "", f"包：{origin}；页面上写的版本：{documented}；.NET SDK：{sdk or '?'}。", "",
             "| 示例 | 页面 | 结果 | 用时 |", "|---|---|---|---|"]
    for example, error, elapsed in outcomes:
        result = ("不通过：" + error.splitlines()[0]).replace("|", "\\|") if error else "通过"
        lines.append(f"| {example.slug} | `{example.page}` | {result} | {elapsed:.0f} 秒 |")
    lines += ["", f"缓存里的 Kun 包 {count} 个，版本与来源{'有问题' if sources else '都对'}。"]
    if failed and feed_kind == "published":
        lines += ["", "发布已经完成，这一步不撤回它，也不要因此重跑整个发布。按上面失败的那一步改页面与示例（samples/docs/），"
                      "或者出补丁版本。"]
    elif not failed and feed_kind == "published":
        hint = bump_hint(version, documented, sdk, datetime.date.today().isoformat())
        lines += hint
        if version_key(version) > version_key(documented) and os.environ.get("GITHUB_ACTIONS"):
            annotate("notice", "使用文档示例", f"示例用 {version} 照页面跑通了，页面上写的还是 {documented}；运行摘要里有把页面改过去的命令。")
    defaults.say()
    for line in lines:
        defaults.say(line)
    summary(lines)
    if not failed and created and not keep:
        shutil.rmtree(work, ignore_errors=True)
    elif created:
        defaults.say(f"工作目录留着：{work}")
    return 1 if failed else 0


# ---------- bump ----------

def bump(version: str, sdk: str, date: str, root: Path = ROOT) -> List[str]:
    """把三篇页面改到 version；返回改过的页面。"""
    if not RELEASE.fullmatch(version) or "-beta." in version:
        raise ToolError(f"{version} 不是能写进页面的版本（YYYY.M.D 或 YYYY.M.D-hotfix.N；beta 不发 nuget.org）。")
    if not re.fullmatch(r"\d+\.\d+\.\d+", sdk):
        raise ToolError(f"SDK 版本 {sdk} 的写法不对，应像 10.0.404。")
    datetime.date.fromisoformat(date)
    pages = load_pages(root)
    documented = documented_version(list(pages.values()))
    old, new = documented.split("-")[0], version.split("-")[0]

    def replace(match: "re.Match[str]") -> str:
        return new + ".0" if match.group(2) == ".0" else version

    changed = []
    for page in pages.values():
        text = VERSION_TOKEN.sub(replace, page.text)
        text, count = RAN.subn(lambda match: f"在 {date} 用 .NET SDK {sdk}、Kun {version} 照着跑过一遍", text)
        if count != 1:
            raise Failed(f"{page.name} 里应有一句「照着跑过一遍」，现有 {count} 句。")
        text = re.sub(r"\A(---\n(?:.*\n)*?)updated: .*\n", lambda match: f"{match.group(1)}updated: {date}\n", text, count=1)
        if text != page.text:
            page.path.write_text(text, encoding="utf-8")
            changed.append(page.name)
    defaults.say(f"页面上的 Kun 版本 {documented} → {version}（程序集版本 {old}.0 → {new}.0），日期 {date}，SDK {sdk}。")
    return changed
