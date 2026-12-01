# /// script
# requires-python = ">=3.10"
# dependencies = ["mcp==2.3.0"]
# ///
"""查询本文件收录的 Kun 公开指南。命令行只需 Python 标准库。"""

import argparse
import json
import sys

GUIDE = None  # EMBED_PUBLIC_GUIDE


def catalog(pages):
    fields = ("route", "title", "description", "url")
    return {
        "version": GUIDE["version"],
        "pages": [{key: page[key] for key in fields} for page in pages],
    }


def list_guides() -> dict[str, object]:
    """列出这份快照的 Kun 版本和全部公开指南。用返回的 route 读取正文。"""
    return catalog(GUIDE["pages"])


def search_guides(query: str) -> dict[str, object]:
    """按关键词检索标题、路由、摘要和正文。多个词用空格分隔，优先返回标题和摘要匹配的指南。"""
    words = query.casefold().split()
    if not words:
        raise ValueError("请输入搜索关键词。")
    hits = []
    for page in GUIDE["pages"]:
        title = page["title"].casefold()
        overview = " ".join((title, page["route"], page["description"])).casefold()
        full_text = overview + "\n" + page["markdown"].casefold()
        if all(word in full_text for word in words):
            rank = sum((word in title) + (word in overview) for word in words)
            hits.append((rank, page))
    hits.sort(key=lambda hit: hit[0], reverse=True)
    return catalog(page for _, page in hits)


def read_guide(route: str) -> str:
    """读取指定 route 的公开指南 Markdown 正文，route 取自 list_guides 或 search_guides。"""
    for page in GUIDE["pages"]:
        if route == page["route"]:
            return page["markdown"]
    raise ValueError("找不到该指南。请从指南目录选择 route。")


def serve():
    from functools import wraps

    try:
        from mcp.server import MCPServer
        from mcp.server.mcpserver.exceptions import ToolError
        from mcp.types import ToolAnnotations
    except ImportError:
        raise SystemExit("请用 uv run --script kun-docs.py mcp 启动文档服务。") from None

    def checked(function):
        @wraps(function)
        def call(**arguments):
            try:
                return function(**arguments)
            except ValueError as error:
                raise ToolError(str(error)) from None

        return call

    server = MCPServer("Kun Docs", version=GUIDE["version"])
    readonly = ToolAnnotations(read_only_hint=True, open_world_hint=False)
    server.add_tool(list_guides, annotations=readonly)
    server.add_tool(checked(search_guides), annotations=readonly)
    server.add_tool(checked(read_guide), annotations=readonly, structured_output=False)
    server.run(transport="stdio")


def main():
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    if GUIDE is None:
        raise SystemExit("请使用 Kun 公开指南网站构建的 kun-docs.py。")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", action="version", version=GUIDE["version"])
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("list", help="列出公开指南")
    commands.add_parser("search", help="按关键词搜索指南").add_argument("query")
    commands.add_parser("read", help="读取一篇 Markdown 正文").add_argument("route")
    commands.add_parser("mcp", help="启动本地 stdio 文档服务")
    args = parser.parse_args()
    try:
        if args.command == "mcp":
            serve()
        elif args.command == "read":
            sys.stdout.write(read_guide(args.route))
        else:
            result = list_guides() if args.command == "list" else search_guides(args.query)
            print(json.dumps(result, ensure_ascii=False, indent=2))
    except ValueError as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
