"""文档示例的终端、HTTP 和进程管理。"""
from __future__ import annotations

import contextlib
import json
import os
import re
import select
import shlex
import signal
import socket
import subprocess
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Dict, List, NamedTuple, Optional, Tuple

from . import settings as defaults
from .checks import compare_json
from .settings import Failed, SERVER_TIMEOUT, ToolError, tail


# ---------- 终端、服务、请求 ----------

def without_locale(env: Dict[str, str]) -> Dict[str, str]:
    """去掉机器的语言设置（LANG、LANGUAGE、LC_*）；照页面跑的进程用的语言由 locale_setup 在 bash 里设。"""
    return {key: value for key, value in env.items() if key not in ("LANG", "LANGUAGE") and not key.startswith("LC_")}


def locale_setup() -> str:
    """在读者的 bash 里设界面语言，标准错误丢掉。

    机器上没有这个区域时（比如 CI 的 runner 没生成 zh_CN），bash 从环境变量继承它会往标准错误打 cannot change locale 的警告，
    混进要比对的输出；在 bash 里设、把这一句的标准错误丢掉就不会。.NET 不靠系统的区域数据，照样按这个名字定界面语言。
    """
    return f"{{ export LANG={defaults.READER_LOCALE} LC_ALL={defaults.READER_LOCALE}; }} 2>/dev/null"


class Terminal:
    """读者的终端：一直开着的 bash，cd 与变量在命令之间保留；标准错误并进标准输出；每条命令的标准输入是 /dev/null。
    界面语言固定为 READER_LOCALE，不随机器的语言设置变。"""

    MARK = "__KUN_DOCS_EXAMPLES_EXIT__"

    def __init__(self, cwd: Path, env: Dict[str, str], log: Path) -> None:
        log.parent.mkdir(parents=True, exist_ok=True)
        self.log = log.open("w", encoding="utf-8")
        self.process = subprocess.Popen(["bash", "--noprofile", "--norc"], cwd=str(cwd), env=without_locale(env),
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                        start_new_session=True)
        self.pending = b""
        code, output = self.run(locale_setup(), 30)
        if code:
            self.close()
            raise ToolError(f"读者的终端设不了界面语言（退出码 {code}）：{output}")

    def run(self, command: str, timeout: float) -> Tuple[int, str]:
        self.log.write(f"$ {command}\n")
        self.log.flush()
        script = "{ " + command + "\n} < /dev/null\nprintf '\\n%s %d\\n' '" + self.MARK + "' \"$?\"\n"
        assert self.process.stdin is not None and self.process.stdout is not None
        self.process.stdin.write(script.encode("utf-8"))
        self.process.stdin.flush()
        marker = ("\n" + self.MARK + " ").encode("utf-8")
        deadline = time.monotonic() + timeout
        descriptor = self.process.stdout.fileno()
        while True:
            at = self.pending.find(marker)
            end = self.pending.find(b"\n", at + len(marker)) if at >= 0 else -1
            if end >= 0:
                output = self.pending[:at].decode("utf-8", "replace")
                code = int(self.pending[at + len(marker):end])
                self.pending = self.pending[end + 1:]
                self.log.write(output + ("" if output.endswith("\n") or not output else "\n") + f"[退出码 {code}]\n")
                self.log.flush()
                return code, output
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                self.close()
                raise Failed(f"`{command}` 超过 {int(timeout)} 秒没有结束。")
            ready, _, _ = select.select([descriptor], [], [], min(remaining, 5.0))
            if ready:
                chunk = os.read(descriptor, 65536)
                if not chunk:
                    raise ToolError("终端里的 bash 意外退出。")
                self.pending += chunk

    def close(self) -> None:
        if self.process.poll() is None:
            with contextlib.suppress(OSError, ValueError):
                assert self.process.stdin is not None
                self.process.stdin.write(b"exit\n")
                self.process.stdin.flush()
            with contextlib.suppress(subprocess.TimeoutExpired):
                self.process.wait(10)
        # 终端里起的进程（构建节点等）与它同一个进程组，一并结束。
        with contextlib.suppress(ProcessLookupError, PermissionError):
            os.killpg(self.process.pid, signal.SIGKILL)
        with contextlib.suppress(subprocess.TimeoutExpired):
            self.process.wait(10)
        for stream in (self.process.stdin, self.process.stdout):
            with contextlib.suppress(OSError):
                if stream is not None:
                    stream.close()
        self.log.close()


class Server:
    """页面上的 dotnet run：另起的进程（界面语言与读者的终端相同），等它打印监听地址。"""

    READY = re.compile(r"Now listening on: (https?://\S+)")

    def __init__(self, command: str, cwd: Path, env: Dict[str, str], log: Path) -> None:
        self.command = command
        self.lines: List[str] = []
        self.lock = threading.Lock()
        self.log_path = log
        self.process = subprocess.Popen(["bash", "--noprofile", "--norc", "-c", locale_setup() + "\nexec " + command],
                                        cwd=str(cwd), env=without_locale(env),
                                        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                        start_new_session=True)
        self.thread = threading.Thread(target=self._pump, daemon=True)
        self.thread.start()
        self.url = ""

    def _pump(self) -> None:
        assert self.process.stdout is not None
        with self.log_path.open("w", encoding="utf-8") as log:
            for raw in iter(self.process.stdout.readline, b""):
                text = raw.decode("utf-8", "replace").rstrip("\n")
                with self.lock:
                    self.lines.append(text)
                log.write(text + "\n")
                log.flush()

    def output(self) -> str:
        with self.lock:
            return "\n".join(self.lines)

    def wait_for(self, pattern: "re.Pattern[str]", timeout: float) -> "re.Match[str]":
        deadline = time.monotonic() + timeout
        while True:
            match = pattern.search(self.output())
            if match:
                return match
            if self.process.poll() is not None:
                self.thread.join(5)
                raise Failed(f"`{self.command}` 提前退出（退出码 {self.process.returncode}）：\n{tail(self.output())}")
            if time.monotonic() > deadline:
                raise Failed(f"`{self.command}` 等了 {int(timeout)} 秒没有输出「{pattern.pattern}」：\n{tail(self.output())}")
            time.sleep(0.2)

    def start(self, timeout: float = SERVER_TIMEOUT) -> None:
        self.url = self.wait_for(self.READY, timeout).group(1)

    def stop(self) -> None:
        if self.process.poll() is None:
            with contextlib.suppress(ProcessLookupError, PermissionError):
                os.killpg(self.process.pid, signal.SIGTERM)
            try:
                self.process.wait(20)
            except subprocess.TimeoutExpired:
                with contextlib.suppress(ProcessLookupError, PermissionError):
                    os.killpg(self.process.pid, signal.SIGKILL)
                self.process.wait(10)
        with contextlib.suppress(ProcessLookupError, PermissionError):
            os.killpg(self.process.pid, signal.SIGKILL)
        self.thread.join(10)
        if self.process.stdout is not None:
            with contextlib.suppress(OSError):
                self.process.stdout.close()


class Response(NamedTuple):
    status: Optional[int]
    headers: Dict[str, str]
    body: str


def request(method: str, url: str, headers: Optional[Dict[str, str]] = None, body: Optional[bytes] = None) -> Response:
    """不走代理的 HTTP 请求；4xx、5xx 也照常返回。"""
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    message = urllib.request.Request(url, data=body, method=method, headers=headers or {})
    try:
        with opener.open(message, timeout=60) as response:
            return Response(response.status, {key.lower(): value for key, value in response.headers.items()},
                            response.read().decode("utf-8", "replace"))
    except urllib.error.HTTPError as error:
        return Response(error.code, {key.lower(): value for key, value in error.headers.items()},
                        error.read().decode("utf-8", "replace"))
    except (urllib.error.URLError, OSError) as error:
        raise Failed(f"{method} {url} 没有连上：{error}") from error


def curl_response(command: str, output: str) -> Response:
    """页面上的 curl 命令的输出：-i 时带状态行与响应头，-w 写了 %{http_code} 时末尾有一行 HTTP <状态码>。"""
    words = shlex.split(command)
    status: Optional[int] = None
    headers: Dict[str, str] = {}
    text = output
    if any("%{http_code}" in word for word in words):
        match = re.search(r"\nHTTP (\d{3})\s*$", text)
        if not match:
            raise Failed(f"`{command}` 的输出末尾没有状态码：\n{tail(text)}")
        status, text = int(match.group(1)), text[:match.start()]
    if "-i" in words or "--include" in words:
        text = text.replace("\r\n", "\n")
        start = re.search(r"(?m)^HTTP/\S+ \d{3}", text)
        head, separator, body = text[start.start() if start else 0:].partition("\n\n")
        lines = head.split("\n")
        match = re.match(r"HTTP/\S+ (\d{3})", lines[0])
        if not separator or not match:
            raise Failed(f"`{command}` 的输出不是「状态行、响应头、空行、响应体」：\n{tail(text)}")
        status = int(match.group(1))
        for line in lines[1:]:
            key, _, value = line.partition(":")
            headers[key.strip().lower()] = value.strip()
        text = body
    return Response(status, headers, text.strip())


def expect(response: Response, expected: object, where: str, status: Optional[int] = None,
           volatile: Optional[Dict[str, "re.Pattern[str]"]] = None, content_type: Optional[str] = None) -> None:
    problems: List[str] = []
    if status is not None and response.status != status:
        problems.append(f"状态码 {response.status}，应为 {status}")
    if isinstance(expected, dict) and isinstance(expected.get("status"), int) and response.status is not None \
            and response.status != expected["status"]:
        problems.append(f"状态码 {response.status}，页面上的响应体写的是 {expected['status']}")
    if content_type and not response.headers.get("content-type", "").startswith(content_type):
        problems.append(f"Content-Type 是 {response.headers.get('content-type')!r}，页面上是 {content_type}")
    try:
        actual = json.loads(response.body)
    except ValueError:
        problems.append("响应体不是 JSON")
    else:
        problems += compare_json(expected, actual, volatile or {})
    if problems:
        raise Failed(f"{where}：{'；'.join(problems)}。\n响应体：{response.body}")


def free_port(preferred: int) -> int:
    for port in (preferred, 0):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                continue
            return probe.getsockname()[1]
    raise ToolError("找不到空闲端口。")
