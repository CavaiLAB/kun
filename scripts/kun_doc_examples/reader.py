"""文档示例的读者执行环境。"""
from __future__ import annotations

import contextlib
import json
import re
import shlex
import shutil
import time
from pathlib import Path
from typing import Dict, Iterator, List, NamedTuple, Optional, Tuple

from . import settings as defaults
from .guides import Block, Example, Page, clones_release, command_lines, downloads_release_config
from .settings import COMMAND_TIMEOUT, EXAMPLES, Failed, ROOT, ToolError, tail
from .terminal import Response, Server, Terminal, curl_response, free_port


# ---------- 读者 ----------

class Settings(NamedTuple):
    feed: str                  # local 或 published
    version: str               # 这次装的版本
    documented: str            # 页面上写的版本
    packages: Optional[Path]   # local 的本地包源
    work: Path
    env: Dict[str, str]
    secrets: Dict[str, str]


class Result(NamedTuple):
    line: str
    command: Optional[str]  # 实际执行的命令；没执行的是 None
    code: int
    output: str


class Reader:
    """照一篇页面做一遍：终端执行页面上的命令，文件取自 samples/docs/，dotnet run 另起进程。"""

    def __init__(self, example: Example, page: Page, settings: Settings) -> None:
        self.example, self.page, self.settings = example, page, settings
        self.root = settings.work / example.slug
        self.root.mkdir(parents=True)
        self.logs = settings.work / "logs"
        self.exports: Dict[str, str] = {}
        self.replacements: List[Tuple[str, str]] = []
        if settings.documented != settings.version:
            self.replacements.append((settings.documented, settings.version))
        self.servers = 0
        self.holders: List[Path] = []
        self.terminal = Terminal(self.root, settings.env, self.logs / f"{example.slug}.terminal.log")

    def close(self) -> None:
        self.terminal.close()
        for holder in self.holders:
            holder.unlink(missing_ok=True)

    def block(self, name: str) -> Block:
        return self.page.find(self.example.blocks[name])

    def json(self, name: str) -> object:
        return json.loads(self.block(name).text)

    def path(self, relative: str) -> Path:
        return self.root / relative

    def place(self, relative: str) -> None:
        """把 samples/docs/<页面>/<relative> 放到读者目录的同一位置。"""
        target = self.path(relative)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / EXAMPLES / self.example.slug / relative, target)
        defaults.say(f"  写入 {relative}（samples/docs/{self.example.slug}/{relative}）")

    def write(self, relative: str, text: str) -> None:
        self.path(relative).write_text(text, encoding="utf-8")

    def read(self, relative: str) -> str:
        return self.path(relative).read_text(encoding="utf-8")

    def use_port(self, address: str) -> None:
        """页面上写死的本机端口被占用时换一个空闲端口，页面上的命令跟着换。"""
        host, _, port = address.rpartition(":")
        actual = free_port(int(port))
        if actual != int(port):
            self.replacements.append((address, f"{host}:{actual}"))
            defaults.say(f"  端口 {port} 被占用，页面上的 {address} 换成 {host}:{actual}")

    def secret(self, name: str) -> str:
        """页面上 export 读包令牌的那一行：值经临时文件交给终端，不进命令行与日志。"""
        value = self.settings.secrets.get(name)
        if not value:
            raise ToolError(f"缺环境变量 {name}：published 模式装平台档的包要它。")
        holder = self.settings.work / f".{name.lower()}"
        holder.touch(mode=0o600)
        holder.write_text(value, encoding="utf-8")
        self.holders.append(holder)
        self.exports[name] = value
        quoted = shlex.quote(str(holder))
        return f'export {name}="$(cat {quoted})"; rm -f {quoted}'

    def prepare(self, line: str) -> Optional[str]:
        """页面上的一行命令换成这次执行的；None 是这一行在本模式下不执行。"""
        for old, new in self.replacements:
            line = line.replace(old, new)
        words = shlex.split(line)
        local = self.settings.feed == "local"
        if local and clones_release(words):
            defaults.say(f"  （本地包源：不克隆发布标签，清单工具用当前检出构建）{line}")
            return None
        if local and downloads_release_config(words):
            defaults.say(f"  （本地包源：不下载发布页的包源映射，用工作目录的 NuGet.config）{line}")
            return None
        if local:
            line = line.replace(f"kun-v{self.settings.version}/", shlex.quote(str(ROOT)) + "/")
        export = re.fullmatch(r"export (KUN_PLATFORM_FEED_USER|KUN_PLATFORM_FEED_TOKEN)=<[^>]+>", line)
        if export:
            if local:
                defaults.say(f"  （本地包源：不要读包令牌）{line}")
                return None
            defaults.say(f"  {line}（值取自同名环境变量）")
            return self.secret(export.group(1))
        if re.search(r"=<[^>]*>|(?:^|\s)<[^>\s/][^>]*>", line):
            raise Failed(f"`{line}` 里有占位符，示例给不出它的值。")
        return line

    def execute(self, command: str, timeout: float) -> Tuple[int, str]:
        attempts = 4 if self.settings.feed == "published" and command.startswith("dotnet add package") else 1
        for attempt in range(1, attempts + 1):
            code, output = self.terminal.run(command, timeout)
            if code == 0 or attempt == attempts or not re.search(r"NU110[123]|NU1301", output):
                return code, output
            defaults.say(f"  包源还没有这个包或连不上（第 {attempt} 次），30 秒后重试")
            time.sleep(30)
        raise AssertionError("unreachable")

    def commands(self, name: str, expect_codes: Optional[Dict[int, int]] = None, timeout: float = COMMAND_TIMEOUT) -> List[Result]:
        """按顺序执行页面上一块命令；expect_codes 按命令的序号给出不为 0 的退出码。"""
        block = self.block(name)
        results: List[Result] = []
        for number, line in enumerate(command_lines(block.text)):
            command = self.prepare(line)
            if command is None:
                results.append(Result(line, None, 0, ""))
                continue
            if not command.startswith("export "):
                defaults.say(f"  $ {command}")
            code, output = self.execute(command, timeout)
            wanted = (expect_codes or {}).get(number, 0)
            if code != wanted:
                raise Failed(f"{self.page.name}:{block.line} 的 `{line}` 退出码 {code}，应为 {wanted}：\n{tail(output)}")
            results.append(Result(line, command, code, output))
        return results

    def assign(self, name: str, values: Dict[str, str]) -> None:
        """页面上「把地址和令牌放进变量」的那块：换成实际的值。"""
        block = self.block(name)
        names = []
        for line in command_lines(block.text):
            match = re.fullmatch(r"([A-Z_][A-Z0-9_]*)=(.*)", line)
            if not match:
                raise Failed(f"{self.page.name}:{block.line} 这块应只有变量赋值，却有 `{line}`。")
            if match.group(1) not in values:
                raise Failed(f"{self.page.name}:{block.line} 的变量 {match.group(1)} 示例给不出值。")
            names.append(match.group(1))
            defaults.say(f"  {match.group(1)}=…（{line}）")
            self.terminal.run(f"{match.group(1)}={shlex.quote(values[match.group(1)])}", 30)
        if set(values) - set(names):
            raise Failed(f"{self.page.name}:{block.line} 少了变量 {'、'.join(sorted(set(values) - set(names)))}。")

    def http(self, name: str) -> Tuple[str, Response]:
        """执行页面上的一条 curl，读出状态码、响应头与响应体。"""
        result, = self.commands(name)
        assert result.command is not None
        return result.command, curl_response(result.command, result.output)

    @contextlib.contextmanager
    def serve(self, name: str) -> Iterator[Server]:
        block = self.block(name)
        lines = command_lines(block.text)
        if len(lines) != 1:
            raise Failed(f"{self.page.name}:{block.line} 应只有一条启动命令。")
        command = self.prepare(lines[0])
        assert command is not None
        code, cwd = self.terminal.run("pwd", 30)
        self.servers += 1
        log = self.logs / f"{self.example.slug}.server-{self.servers}.log"
        defaults.say(f"  $ {command}（另一个终端，日志 logs/{log.name}）")
        server = Server(command, Path(cwd.strip()), {**self.settings.env, **self.exports}, log)
        try:
            server.start()
            defaults.say(f"    监听 {server.url}")
            yield server
        finally:
            server.stop()
