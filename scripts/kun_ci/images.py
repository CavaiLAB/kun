"""CI 门禁的容器镜像与预拉。"""
from __future__ import annotations

import os
import re
import subprocess
import time
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Set

from . import config
from .config import IMAGE_DEFAULT, IMAGE_PROPERTY, IMAGE_USE, IMAGE_VARIABLE, TOP_LEVEL_TYPE, ToolError
from .projects import shard_projects, test_projects
from .repository import shown, sources


# ---------- 测试镜像 ----------


class Fixtures:
    """通用与平台测试夹具的镜像声明与夹具类型，以及夹具之间的引用（如 InfrastructureFixture 组合四个夹具）。"""

    def __init__(self) -> None:
        if not config.CONTAINERS.is_dir():
            raise ToolError(f"容器夹具目录 {shown(config.CONTAINERS)} 不在：夹具搬了位置或改了名，要同步改 dotnet_ci.py 的 CONTAINERS。")
        if not config.PLATFORM_FIXTURES.is_dir():
            raise ToolError(f"平台测试夹具目录 {shown(config.PLATFORM_FIXTURES)} 不在。")
        self.defaults: Dict[str, str] = {}
        self.properties: Dict[str, str] = {}
        texts: Dict[str, str] = {}
        for directory in (config.CONTAINERS, config.PLATFORM_FIXTURES):
            defaults: Dict[str, str] = {}
            for path in sources(directory):
                text = path.read_text(encoding="utf-8")
                for variable, image in IMAGE_DEFAULT.findall(text):
                    defaults.setdefault(variable, image)
                self.properties.update(IMAGE_PROPERTY.findall(text))
                # 只认顶层类型（文件范围命名空间里顶格声明）：夹具里的嵌套类型（如 User）名字太泛，不单独算。
                # ContainerImages 的属性逐个按 ContainerImages.X 解析，不能整类算作「用了全部镜像」。
                for name in TOP_LEVEL_TYPE.findall(text):
                    if name != "ContainerImages":
                        texts[name] = texts.get(name, "") + text
            if not defaults:
                raise ToolError(f"{shown(directory)} 里没有解析出 QIAN_TEST_IMAGE_* 缺省镜像。")
            self.defaults.update(defaults)
        self.direct = {name: self.variables(text) for name, text in texts.items()}
        self.references = {name: {other for other in texts if other != name and mentions(text, other)}
                           for name, text in texts.items()}

    def variables(self, text: str) -> Set[str]:
        found = set(IMAGE_VARIABLE.findall(text))
        found.update(self.properties[name] for name in IMAGE_USE.findall(text) if name in self.properties)
        return found

    def used_by(self, text: str) -> Set[str]:
        """一段源码会拉的镜像变量：直接写到的，加上引用的夹具（连同夹具再引用的夹具）的。"""
        found = self.variables(text)
        pending = [name for name in self.direct if mentions(text, name)]
        seen: Set[str] = set()
        while pending:
            name = pending.pop()
            if name not in seen:
                seen.add(name)
                found |= self.direct[name]
                pending.extend(self.references[name])
        return found

    def image(self, variable: str) -> str:
        override = os.environ.get(variable, "").strip()
        return override or self.defaults[variable]


def mentions(text: str, name: str) -> bool:
    return re.search(r"\b" + re.escape(name) + r"\b", text) is not None


def project_references(path: Path) -> List[Path]:
    """项目文件里 ProjectReference 指向的项目文件（解析成绝对路径）。"""
    return [path.parent.joinpath((item.get("Include") or "").replace("\\", "/")).resolve()
            for item in ET.parse(path).getroot().iter("ProjectReference")]


def project_sources(project: str, seen: Optional[Set[Path]] = None) -> List[Path]:
    """项目目录下的源码、Compile Include 链进来的共享源码，以及 tests/ 下被引用的测试宿主项目的源码。"""
    path = (config.ROOT / project).resolve()
    seen = seen if seen is not None else set()
    if path in seen:
        return []
    seen.add(path)
    files = sources(path.parent)
    document = ET.parse(path).getroot()
    for item in document.iter("Compile"):
        include = (item.get("Include") or "").replace("\\", "/")
        if include:
            files.extend(sorted(match.resolve() for match in path.parent.joinpath(include).parent.glob(Path(include).name)))
    tests = (config.ROOT / "tests").resolve()
    fixtures = {config.CONTAINERS.resolve(), config.PLATFORM_FIXTURES.resolve()}
    for reference in project_references(path):
        if tests in reference.parents and not fixtures.intersection(reference.parents):
            files.extend(project_sources(os.path.relpath(reference, config.ROOT.resolve()), seen))
    return files


def fixture_users(projects: Iterable[str]) -> List[str]:
    """projects 里引用了容器夹具项目（CONTAINERS 下的项目文件）的项目，经 tests/ 下的测试宿主项目间接引用的也算。"""
    tests = (config.ROOT / "tests").resolve()
    fixtures = {config.CONTAINERS.resolve(), config.PLATFORM_FIXTURES.resolve()}

    def uses(path: Path, seen: Set[Path]) -> bool:
        if path in seen:
            return False
        seen.add(path)
        return any(fixtures.intersection(reference.parents) or (tests in reference.parents and uses(reference, seen))
                   for reference in project_references(path))

    return [project for project in projects if uses((config.ROOT / project).resolve(), set())]


def shard_images(shard: Optional[str]) -> List[str]:
    fixtures = Fixtures()
    if shard is None:
        variables = set(fixtures.defaults)
    else:
        projects = sorted(set(shard_projects(shard)) & set(test_projects().values()))
        variables = set()
        for project in projects:
            text = "\n".join(path.read_text(encoding="utf-8") for path in project_sources(project))
            variables |= fixtures.used_by(text)
        # 分片里没有容器测试时 0 个镜像是对的；有项目引用了夹具却一个也没解析出来，是扫描器漏看了它们。
        users = fixture_users(projects) if not variables else []
        if users:
            raise ToolError(f"分片 {shard} 里 {'、'.join(Path(project).stem for project in users)} 引用了容器夹具项目"
                            f"（{shown(config.CONTAINERS)}），却一个镜像也没解析出来：扫描器漏看了它们用到的夹具。核对 dotnet_ci.py 的"
                            " Fixtures 与 project_sources 认不认得这些项目的写法（夹具类型名、ContainerImages.X、链进来的源码与测试宿主项目）。")
    images: List[str] = []
    for variable in fixtures.defaults:  # 按声明顺序，结果稳定
        if variable in variables and fixtures.image(variable) not in images:
            images.append(fixtures.image(variable))
    return images


def prefetch(shard: Optional[str], state: Path) -> None:
    state.mkdir(parents=True, exist_ok=True)
    (state / "pid").write_text(str(os.getpid()), encoding="utf-8")
    try:
        with (state / "pulls.log").open("a", encoding="utf-8") as log:
            def note(line: str) -> None:
                log.write(line + "\n")
                log.flush()
            scope = f"分片 {shard}" if shard else "全部测试"
            try:
                images = shard_images(shard)
            except (ToolError, OSError, ET.ParseError) as error:
                note(f"无法列出{scope}的镜像：{error}")
                return
            note(f"{scope}顺序预拉 {len(images)} 个镜像：{' '.join(images)}")
            for image in images:
                began = time.monotonic()
                result = subprocess.run(["docker", "pull", "--quiet", image], capture_output=True, text=True)
                elapsed = time.monotonic() - began
                if result.returncode == 0:
                    note(f"已拉取 {image}（{elapsed:.0f} 秒）")
                else:
                    reason = (result.stderr.strip().splitlines() or ["没有输出"])[-1]
                    note(f"拉取失败 {image}（{elapsed:.0f} 秒）：{reason}")
    finally:
        (state / "done").write_text("", encoding="utf-8")


def alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    return True


def wait_prefetch(state: Path, timeout: float) -> None:
    began = time.monotonic()
    pid_file = state / "pid"
    while not (state / "done").exists():
        pid = pid_file.read_text(encoding="utf-8").strip() if pid_file.exists() else ""
        if not pid and time.monotonic() - began > 10:
            print("::warning::没有找到后台预拉进程，测试照常开始，镜像由 Testcontainers 拉取。")
            break
        if pid.isdigit() and not alive(int(pid)) and not (state / "done").exists():
            print("::warning::后台预拉进程已退出但没有写完成标记，测试照常开始。")
            break
        if time.monotonic() - began >= timeout:
            print(f"::warning::镜像预拉 {timeout:.0f} 秒内没有结束，测试照常开始，没拉完的由 Testcontainers 补拉。")
            break
        time.sleep(2)
    print(f"等待 {time.monotonic() - began:.0f} 秒。")
    log = state / "pulls.log"
    if log.exists():
        print(log.read_text(encoding="utf-8"), end="")
