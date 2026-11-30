"""文档示例的三篇指南的验收步骤。"""
from __future__ import annotations

import json
import re
from typing import Callable, Dict

from . import settings as defaults
from .checks import compare_json, last_json, localized, remove, subset_problems, with_http_endpoint
from .guides import (
    AUTHORIZATION,
    AZ_BEHAVIOR,
    AZ_LIBRARY_MODE,
    AZ_MISSING_BEHAVIOR,
    GETTING_STARTED,
    WAC_IN_SYNC,
    WAC_TIER_POINTER,
    WAC_TOOL_FIELDS,
    WRITE_A_COMPONENT,
)
from .reader import Reader
from .settings import COMMAND_TIMEOUT, Failed, GUID_V7, JWT, TRACE_ID, tail
from .terminal import curl_response, expect, request


# ---------- 三篇页面的步骤 ----------

def run_getting_started(reader: Reader) -> None:
    defaults.say("1 建项目，装包")
    reader.commands("install")
    defaults.say("2 写一个命令")
    reader.place("Hello.Kun/Program.cs")
    defaults.say("3 跑起来")
    reader.use_port("127.0.0.1:5199")
    with reader.serve("run"):
        command, response = reader.http("create")
        expect(response, reader.json("created"), f"`{command}`", status=200, volatile={"id": GUID_V7})
        command, response = reader.http("create")
        expect(response, reader.json("taken"), f"同一个标题再发一次 `{command}`", volatile={"trace_id": TRACE_ID},
               content_type="application/problem+json")
        command, response = reader.http("missing")
        expect(response, reader.json("not-found"), f"`{command}`", volatile={"trace_id": TRACE_ID})
    defaults.say("文案的语言：装上请求本地化，带 Accept-Language: en 再发一次重复的标题")
    program = reader.read("Hello.Kun/Program.cs")
    reader.write("Hello.Kun/Program.cs", localized(program, reader.block("localization").text))
    with reader.serve("run") as server:
        headers = {"Content-Type": "application/json", "Accept": "application/json"}
        payload = json.dumps({"title": "周报"}, ensure_ascii=False).encode("utf-8")
        first = request("POST", server.url + "/notes", headers, payload)
        if first.status != 200:
            raise Failed(f"装上请求本地化后新建笔记：状态码 {first.status}，应为 200。\n{first.body}")
        second = request("POST", server.url + "/notes", {**headers, "Accept-Language": "en"}, payload)
        title = json.loads(second.body).get("title") if second.body.startswith("{") else None
        if (second.status, second.headers.get("content-language"), title) != (409, "en", "Title already exists"):
            raise Failed("带 Accept-Language: en 发重复的标题：应是 409、Content-Language: en、title 为 Title already exists，"
                         f"实际是 {second.status}、{second.headers.get('content-language')!r}、{title!r}。\n{second.body}")


def run_write_a_component(reader: Reader) -> None:
    manifest = "notes-demo/notes/.qian-plugin/plugin.json"
    defaults.say("1 建类库，装包")
    reader.commands("install")
    defaults.say("2 写入口与能力")
    reader.place("notes-demo/Acme.Notes/NotesPlugin.cs")
    defaults.say("3 手写清单")
    reader.commands("folders")
    reader.place(manifest)
    defaults.say("4 用清单工具派生")
    reader.commands("build")
    first = reader.commands("check", expect_codes={2: 1})
    problems = compare_json(reader.json("drift"), last_json(first[2].output), {})
    sync = reader.commands("sync")
    problems += [f"第二次 check：{problem}" for problem in compare_json(WAC_IN_SYNC, last_json(sync[1].output), {})]
    synced = json.loads(reader.read(manifest))
    for key, value in dict(reader.json("synced")).items():  # type: ignore[call-overload]
        problems += [f"同步后的清单：{problem}" for problem in compare_json(value, synced.get(key), {}, f"$.{key}")]
    tool = json.loads(reader.read("notes-demo/notes/tools/note.create.json"))
    problems += [f"tools/note.create.json：{problem}" for problem in subset_problems(reader.json("tool"), tool)]
    problems += [f"tools/note.create.json 没有 {field}" for field in WAC_TOOL_FIELDS if field not in tool]
    if problems:
        raise Failed("清单工具派生的结果与页面不符：" + "；".join(problems) + "。")
    defaults.say("  信任等级写成别的（private）时 check 退出 2，报 " + WAC_TIER_POINTER)
    original = reader.read(manifest)
    changed = json.loads(original)
    changed["policy"]["tier"] = "private"
    reader.write(manifest, json.dumps(changed, ensure_ascii=False, indent=2) + "\n")
    command = first[2].command
    assert command is not None
    code, output = reader.terminal.run(command, COMMAND_TIMEOUT)
    if code != 2 or WAC_TIER_POINTER not in output:
        raise Failed(f"信任等级写成 private 时 `{command}` 应退出 2 并报 {WAC_TIER_POINTER}，实际退出码 {code}：\n{tail(output)}")
    reader.write(manifest, original)
    defaults.say("5 装进宿主")
    reader.commands("host")
    reader.place("notes-demo/NotesHost/Program.cs")
    result, = reader.commands("run-host")
    expected = reader.block("host-output").text.strip()
    if result.output.strip() != expected:
        raise Failed(f"宿主的输出与页面不符。\n页面：\n{expected}\n实际：\n{tail(result.output)}")


def run_authorization(reader: Reader) -> None:
    program = "Notes.Authz/Program.cs"
    defaults.say("1 建项目，装包")
    reader.commands("install")
    defaults.say("2 写命令与判定器")
    reader.place(program)
    base = reader.read(program)
    defaults.say("3 签本机测试令牌")
    tokens: Dict[str, str] = {}
    for result in reader.commands("tokens"):
        match = re.search(r"user-jwts create --name (\S+)", result.line)
        if match:
            token = result.output.strip().split("\n")[-1].strip()
            if not JWT.fullmatch(token):
                raise Failed(f"`{result.line}` 没有打印出令牌：\n{tail(result.output)}")
            tokens[match.group(1)] = token
    defaults.say("4 跑起来")
    with reader.serve("run") as server:
        values = {"BASE": server.url, **{name.upper(): token for name, token in tokens.items()}}
        reader.assign("variables", values)
        results = reader.commands("requests")
        expected = [("unauthenticated", None, {"trace_id": TRACE_ID}), ("denied", None, {"trace_id": TRACE_ID}),
                    ("exported", 200, {})]
        if len(results) != len(expected):
            raise Failed(f"「4 跑起来」应有 {len(expected)} 条请求，现有 {len(results)} 条。")
        for result, (name, status, volatile) in zip(results, expected):
            assert result.command is not None
            expect(curl_response(result.command, result.output), reader.json(name), f"`{result.line}`", status=status,
                   volatile=volatile)
    defaults.say("忘了接执行点：删掉 AddPermissionBehavior 那一行再请求")
    reader.write(program, remove(base, AZ_BEHAVIOR))
    with reader.serve("run") as server:
        response = request("POST", server.url + "/notes/export", {"Authorization": "Bearer " + tokens["alice"]})
        code = json.loads(response.body).get("code") if response.body.startswith("{") else None
        if (response.status, code) != (500, "INTERNAL"):
            raise Failed(f"漏装执行点时应是 500 的 INTERNAL，实际是 {response.status}、{code!r}。\n{response.body}")
        server.wait_for(re.compile(re.escape(AZ_MISSING_BEHAVIOR)), 30)
    reader.write(program, base)
    defaults.say("5 再接 HTTP 端点")
    reader.commands("platform-package")
    reader.write(program, with_http_endpoint(base, reader.block("using").text, reader.block("register").text,
                                             reader.block("endpoint").text))
    with reader.serve("run") as server:
        server.wait_for(re.compile(re.escape(AZ_LIBRARY_MODE)), 30)
        table = reader.page.table("5 再接 HTTP 端点")
        endpoints = [re.search(r"`(GET|POST|PUT|DELETE) (/\S*)`", cell) for cell in table[0][1:]]
        if not table[1:] or not all(endpoints):
            raise Failed(f"「5 再接 HTTP 端点」的表头应是「调用方 | `方法 路径`…」：{table[0]}")
        problems = []
        for row in table[1:]:
            caller = re.split(r"[（(\s]", row[0])[0]
            if caller != "不带令牌" and caller not in tokens:
                raise Failed(f"「5 再接 HTTP 端点」的表里有调用方 {row[0]}，第 3 步没有给它签令牌。")
            headers = {} if caller == "不带令牌" else {"Authorization": "Bearer " + tokens[caller]}
            for match, cell in zip(endpoints, row[1:]):
                assert match is not None
                method, route = match.group(1), match.group(2)
                response = request(method, server.url + route, headers)
                if str(response.status) != cell:
                    problems.append(f"{row[0]} {method} {route} 是 {response.status}，表里是 {cell}")
        if problems:
            raise Failed("接上 HTTP 端点后的四种身份：" + "；".join(problems) + "。")


FLOWS: Dict[str, Callable[[Reader], None]] = {
    GETTING_STARTED.slug: run_getting_started,
    WRITE_A_COMPONENT.slug: run_write_a_component,
    AUTHORIZATION.slug: run_authorization,
}
