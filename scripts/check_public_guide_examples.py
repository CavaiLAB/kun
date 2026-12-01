#!/usr/bin/env python3
"""用公开包源在临时项目中运行 website/public-guide 的四个完整 C# 示例。"""
from __future__ import annotations

import json
import os
import shlex
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.parse import urlsplit

from kun_doc_examples.guides import Page
from kun_doc_examples.settings import Failed, NUGET_ORG, ROOT, TRACE_ID, ToolError
from kun_doc_examples.terminal import Server, curl_response


GUIDES = ROOT / "website" / "public-guide"
PAGES = ("getting-started", "aspnet-core", "requests", "components")


def run(command: list[str], cwd: Path, env: dict[str, str]) -> str:
    result = subprocess.run(command, cwd=cwd, env=env, stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, text=True, timeout=180)
    if result.returncode:
        raise Failed(f"{shlex.join(command)} 退出码 {result.returncode}\n{result.stdout}")
    return result.stdout.strip()


def check_http(page: Page, project: Path, env: dict[str, str], commands: list[list[str]]) -> None:
    start, success, missing, select_fields = commands
    if start[:5] != ["dotnet", "run", "--no-launch-profile", "--", "--urls"] or len(start) != 6:
        raise Failed(f"{page.name} 的 Web 启动命令应指定本机监听地址")
    if any(cmd[0] != "curl" for cmd in (success, missing)) or select_fields[0] != "jq":
        raise Failed(f"{page.name} 应给出两条 curl 请求以及一条 jq 字段查询")
    address = urlsplit(start[-1])
    paths = [urlsplit(cmd[-1]) for cmd in (success, missing)]
    if address.hostname != "localhost" or any(url.netloc != address.netloc for url in paths):
        raise Failed(f"{page.name} 的启动地址和请求地址应指向同一个本机服务")

    # 由 Kestrel 选择空闲端口，避免并行构建时争用教程中的端口。
    start = [*start[:2], "--no-build", *start[2:-1], "http://127.0.0.1:0"]
    server = Server(shlex.join(start), project, env, project / "server.log")
    try:
        server.start(timeout=45)
        get, get_error = [[*cmd[:-1], server.url + url.path] for cmd, url in zip((success, missing), paths)]
        found = curl_response(shlex.join(get), run(get, project, env))
        if found.status != 200 or json.loads(found.body) != {"id": "B-17", "inspected": 50, "accepted": 45}:
            raise Failed(f"{page.name} 已存在的批次未返回示例中的 200 JSON")
        missing_status = run(get_error, project, env).split(";")[0]
        if missing_status != "404 application/problem+json":
            raise Failed(f"{page.name} 未知批次的状态或 Content-Type 有误")
        example, = [block.text for block in page.blocks if block.lang == "json"]
        expected = json.loads(example)
        selected = json.loads(run(select_fields, project, env))
        if selected != expected:
            raise Failed(f"{page.name} 的错误响应与文中 JSON 不符\n实际：{selected}\n预期：{expected}")
        error = json.loads((project / "batch-error.json").read_text(encoding="utf-8"))
        if (error.get("type") != "https://kun.zcclaw.cn/problems/protocol/NOT_FOUND"
                or error.get("status") != 404 or error.get("code") != "NOT_FOUND"):
            raise Failed(f"{page.name} 未知批次的问题类型 URI、状态或错误码有误")
        if not error.get("message") or not TRACE_ID.fullmatch(error.get("trace_id", "")):
            raise Failed(f"{page.name} 缺少错误文案或有效的追踪标识")
    finally:
        server.stop()


def check_page(slug: str, work: Path, env: dict[str, str]) -> None:
    page = Page(GUIDES / f"{slug}.md")
    if page.problems:
        raise Failed("\n".join(page.problems))
    code, = [block.text for block in page.blocks if block.lang == "csharp"]
    setup, *actions = [block.text for block in page.blocks if block.lang == "bash"]
    create, change_dir, *install = [shlex.split(line) for line in setup.splitlines()]
    if create[:2] != ["dotnet", "new"] or len(change_dir) != 2 or change_dir[0] != "cd":
        raise Failed(f"{page.name} 第一段应创建并进入示例项目")
    project = work / change_dir[1]
    run([*create, "--no-restore"], work, env)
    for command in install:
        if command[:3] != ["dotnet", "add", "package"]:
            raise Failed(f"{page.name} 未识别的安装命令 {shlex.join(command)}")
        run([*command, "--no-restore"], project, env)
    (project / "Program.cs").write_text(code + "\n", encoding="utf-8")
    run(["dotnet", "restore", "--configfile", str(work / "NuGet.Config")], project, env)
    run(["dotnet", "build", "--no-restore"], project, env)

    commands = [shlex.split(line) for block in actions for line in block.splitlines()]
    if slug == "aspnet-core":
        check_http(page, project, env, commands)
    else:
        expected, = [block.text for block in page.blocks if block.lang == "text"]
        if commands != [["dotnet", "run"]]:
            raise Failed(f"{page.name} 应给出 dotnet run 命令")
        actual = run([*commands[0], "--no-build"], project, env)
        if actual != expected:
            raise Failed(f"{page.name} 输出有误\n实际：{actual}\n预期：{expected}")
    print(f"通过 {page.name}", flush=True)


def main() -> None:
    with tempfile.TemporaryDirectory(prefix="kun-public-guide-") as directory:
        work = Path(directory)
        (work / "NuGet.Config").write_text(
            '<configuration><packageSources><clear/>'
            f'<add key="nuget.org" value="{NUGET_ORG}"/>'
            '</packageSources></configuration>\n', encoding="utf-8")
        env = {**os.environ, "NUGET_PACKAGES": str(work / "packages"),
               "NUGET_HTTP_CACHE_PATH": str(work / "http-cache"), "DOTNET_CLI_HOME": str(work),
               "DOTNET_NOLOGO": "true", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
               "DOTNET_CLI_UI_LANGUAGE": "en-US"}
        for slug in PAGES:
            check_page(slug, work, env)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, Failed, ToolError, subprocess.TimeoutExpired) as error:
        sys.exit(str(error))
