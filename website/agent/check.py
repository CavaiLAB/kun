# /// script
# requires-python = ">=3.10"
# dependencies = ["mcp==2.3.0"]
# ///
"""用独立 Python 进程与官方 MCP 客户端验收已构建的下载文件。"""

import asyncio
from functools import partial
import hashlib
from http.server import HTTPServer, SimpleHTTPRequestHandler
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from threading import Thread

from mcp import ClientSession, StdioServerParameters, stdio_client


def check_llms_example(output, index, cwd):
    page_text = (output / "llms.md").read_text(encoding="utf-8")
    [example] = re.findall(r"^```python[ \t]*\n(.*?)^```[ \t]*$", page_text, re.MULTILINE | re.DOTALL)
    page = next(p for p in index["pages"] if p["route"] == "/aspnet-core")
    base = index["base"]
    markdown = (output / page["md"][len(base):]).read_bytes()

    # 复制两项公开产物，保留预览或正式站的 URL 路径。第二次请求模拟文章已更新。
    web_root = Path(cwd) / "site"
    document = web_root / page["md"].lstrip("/")
    document.parent.mkdir(parents=True)
    document.write_bytes(markdown)
    (web_root / base.lstrip("/") / "kb-index.json").write_bytes((output / "kb-index.json").read_bytes())
    handler = partial(SimpleHTTPRequestHandler, directory=web_root)
    with HTTPServer(("127.0.0.1", 0), handler) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        origin = f"http://127.0.0.1:{server.server_port}"
        command = [sys.executable, "-I", "-S", "-", origin + base + "kb-index.json"]
        # 外站请求也只会抵达本机，确保误用正式地址时由本次验收发现。
        options = dict(input=example, text=True, capture_output=True, timeout=10, cwd=cwd,
                       env={"http_proxy": origin, "https_proxy": origin, "no_proxy": "127.0.0.1"})
        try:
            result = subprocess.run(command, **options, check=True)
            assert result.stdout.split() == [index["kunVersion"], "/aspnet-core", hashlib.sha256(markdown).hexdigest()]
            document.write_bytes(markdown + b"\n")
            stale = subprocess.run(command, **options)
            assert stale.returncode != 0 and "文章在抓取期间已更新" in stale.stderr
        finally:
            server.shutdown()
            thread.join()


def check_cli(script, index, cwd):
    def run(*arguments, check=True):
        # -I -S 禁用用户路径与第三方包，确保离线 CLI 只用标准库。
        return subprocess.run(
            [sys.executable, "-I", "-S", str(script), *arguments],
            cwd=cwd, capture_output=True, check=check, timeout=10,
        )

    expected = []
    for page in index["pages"]:
        assert page["md"].startswith(index["base"])
        markdown = (script.parent / page["md"][len(index["base"]):]).read_bytes()
        assert run("read", page["route"]).stdout == markdown, page["route"]
        expected.append({
            "route": page["route"],
            "title": page["title"],
            "description": page["description"],
            "url": index["siteUrl"].rstrip("/") + page["url"],
        })

    catalog = json.loads(run("list").stdout)
    assert catalog == {"version": index["kunVersion"], "pages": expected}
    assert {"/for-agents", "/design", "/aspnet-core"} <= {p["route"] for p in expected}
    assert run("--version").stdout.decode().strip() == index["kunVersion"]
    query = "kUn.ErrOrs asPnetcore"
    hits = json.loads(run("search", query).stdout)
    assert "/aspnet-core" in {p["route"] for p in hits["pages"]}
    assert not json.loads(run("search", "无匹配的虚构词_xyz_0246").stdout)["pages"]
    assert run("search", "   ", check=False).returncode != 0
    local_file = Path(cwd) / "extra.md"
    local_file.write_text("这不是公开指南。", encoding="utf-8")
    for route in (str(local_file), "./extra.md", "../kb-index.json"):
        response = run("read", route, check=False)
        assert response.returncode != 0 and not response.stdout
    return catalog, query, hits, run("read", "/design").stdout.decode()


async def check_mcp(script, cwd, catalog, query, hits, markdown):
    parameters = StdioServerParameters(command="uv", args=["run", "--script", str(script), "mcp"], cwd=cwd)
    async with stdio_client(parameters) as (reader, writer):
        async with ClientSession(reader, writer) as client:
            hello = await client.initialize()
            assert hello.server_info.name == "Kun Docs" and hello.server_info.version == catalog["version"]
            tools = (await client.list_tools()).tools
            assert {tool.name for tool in tools} == {"list_guides", "search_guides", "read_guide"}
            assert all(tool.annotations.read_only_hint and not tool.annotations.open_world_hint for tool in tools)

            result = await client.call_tool("list_guides", {})
            assert not result.is_error and result.structured_content == catalog
            result = await client.call_tool("search_guides", {"query": query})
            assert not result.is_error and result.structured_content == hits
            result = await client.call_tool("read_guide", {"route": "/design"})
            assert not result.is_error and result.content[0].text == markdown
            for name, args, message in (
                ("read_guide", {"route": "../kb-index.json"}, "找不到该指南"),
                ("search_guides", {"query": " "}, "请输入搜索关键词"),
            ):
                result = await client.call_tool(name, args)
                assert result.is_error and message in result.content[0].text


def main():
    script = Path(sys.argv[1]).resolve(strict=True)
    index = json.loads((script.parent / "kb-index.json").read_bytes())
    with tempfile.TemporaryDirectory() as cwd:
        check_llms_example(script.parent, index, cwd)
        expected = check_cli(script, index, cwd)
        asyncio.run(asyncio.wait_for(check_mcp(script, cwd, *expected), timeout=120))
    print("LLMs.txt 散列示例、离线文档 CLI 和 stdio MCP 已通过验收。")


if __name__ == "__main__":
    main()
