#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""使用文档的示例（S1-DOCS-012）。只依赖标准库。

网站「开始」里有三篇使用文档：上手（website/docs/start/getting-started.md）、写一个组件
（website/docs/start/guides/write-a-component.md）、在 .NET 里接权限（website/docs/start/guides/authorization-dotnet.md）。
页面上让读者整段写进文件的代码收在 samples/docs/<页面>/ 下，路径与读者照页面做出来的目录一致，说明见 samples/docs/README.md。

  python3 scripts/docs_examples.py check
      不要 .NET。页面上整段的代码块与 samples/docs/ 里的文件逐字一致；页面上节选的 JSON 是仓库里对应文件的子集；
      页面上的每个代码块（顶格的、列表里缩进的，``` 与 ~~~ 围栏都算）要么有示例的步骤用到，要么在本文件里写明不跑的原因；
      三篇页面里的 Kun 版本号处处相同；只在发版后执行的两行（克隆发布标签、下载发布页的 NuGet.config）按版本号核对写法；
      run 要找的命令块、输出块、表格、插入片段的位置与说明里的字面都在。
  python3 scripts/docs_examples.py feed --version <版本> --out <目录>
      用当前源码按 <版本> 打出页面上 dotnet add package 装的包，以及它们依赖的 Kun 包，放进 <目录> 当本地包源。
  python3 scripts/docs_examples.py run --feed local --packages <目录> --version <版本> [--work <目录>] [--only <页面>]
  python3 scripts/docs_examples.py run --feed published [--version <版本>] [--work <目录>] [--only <页面>]
      像读者那样照页面做一遍：在仓库外的空目录里开一个 bash，按顺序执行页面上的命令（页面上的 Kun 版本号换成 <版本>），
      把 samples/docs/ 里的文件放到页面说的位置，页面上的 dotnet run 另起进程，核对页面贴出的状态码、响应头、响应体与错误码。
      local：Kun 的包都从 <目录> 装，清单工具用当前检出构建，页面上克隆发布标签、下载发布页包源映射的两行不执行；
      published：照页面写的，内核档从 nuget.org，平台档用发布页附带的 NuGet.config，读包令牌从环境变量
      KUN_PLATFORM_FEED_USER、KUN_PLATFORM_FEED_TOKEN 取，只在页面上 export 它们的那一步交给终端；清单工具从发布标签构建。
      HOME 与 NuGet 缓存都指向工作目录：用户机密、开发令牌与包缓存不落进本机的用户目录。
      照页面跑的进程一律用中文界面语言（LANG、LC_ALL 设为 zh_CN.UTF-8）：页面上贴的错误文案是中文界面语言下的，
      结果不随机器的语言设置变。
  python3 scripts/docs_examples.py bump --version <版本> --sdk <SDK 版本> [--date <YYYY-MM-DD>]
      把三篇页面里的 Kun 版本号，以及「照着跑过一遍」那句里的日期与 SDK 版本改成给定值。发版后示例跑通了再改。

退出码：0 通过；1 不通过；2 工具出错。
"""
from __future__ import annotations

import argparse
import datetime
import sys
from pathlib import Path
from typing import List, Optional

from kun_doc_examples import settings
from kun_doc_examples.checks import (
    check,
    compare_json,
    insert,
    last_json,
    localized,
    remove,
    subset_problems,
    with_http_endpoint,
)
from kun_doc_examples.guides import (
    ALL,
    AUTHORIZATION,
    AZ_BEHAVIOR,
    AZ_CHECKER,
    AZ_EXPORT,
    AZ_USING,
    GETTING_STARTED,
    GS_BUILD,
    GS_ERRORS,
    Page,
    Ref,
    WRITE_A_COMPONENT,
    command_lines,
    documented_version,
    load_pages,
)
from kun_doc_examples.packages import feed, nuspec, page_packages, project_closure
from kun_doc_examples.reader import Reader, Settings
from kun_doc_examples.run import (
    annotate,
    bump,
    bump_hint,
    platform_ids,
    reader_environment,
    run,
    source_problems,
    version_key,
)
from kun_doc_examples.scenarios import FLOWS
from kun_doc_examples.settings import (
    COMMAND_TIMEOUT,
    EXAMPLES,
    Failed,
    GUID_V7,
    NUGET_ORG,
    PACK_TIMEOUT,
    RELEASE,
    REPOSITORY,
    ROOT,
    SERVER_TIMEOUT,
    TRACE_ID,
    ToolError,
)
from kun_doc_examples.terminal import Response, Server, Terminal, curl_response, locale_setup


# ---------- 入口 ----------

def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("check", help="页面与示例文件逐字一致等不要 .NET 的核对")
    feeding = commands.add_parser("feed", help="用当前源码打出页面上要装的包，当本地包源")
    feeding.add_argument("--version", required=True)
    feeding.add_argument("--out", type=Path, required=True)
    running = commands.add_parser("run", help="照页面建项目、装包、编译、运行并核对输出")
    running.add_argument("--feed", choices=("local", "published"), required=True)
    running.add_argument("--version", help="要装的 Kun 版本；缺省用页面上写的版本")
    running.add_argument("--packages", type=Path, help="local 模式的本地包源目录")
    running.add_argument("--work", type=Path, help="工作目录（仓库外、空的）；缺省用临时目录，通过后删掉")
    running.add_argument("--keep", action="store_true", help="通过后也留着临时工作目录")
    running.add_argument("--only", action="append", choices=[example.slug for example in ALL], help="只跑这篇页面，可以写多次")
    bumping = commands.add_parser("bump", help="把三篇页面里的 Kun 版本、日期与 SDK 版本改成给定值")
    bumping.add_argument("--version", required=True)
    bumping.add_argument("--sdk", required=True)
    bumping.add_argument("--date", default=datetime.date.today().isoformat())
    args = parser.parse_args(argv)
    try:
        if args.command == "check":
            problems = check()
            for problem in problems:
                settings.say(problem)
            if problems:
                return 1
            pages = load_pages()
            blocks = sum(len(page.blocks) for page in pages.values())
            settings.say(f"使用文档的示例核对通过：三篇页面 {blocks} 个代码块，Kun 版本 {documented_version(list(pages.values()))}。")
            return 0
        if args.command == "feed":
            feed(args.version, args.out)
            return 0
        if args.command == "run":
            selected = [example for example in ALL if not args.only or example.slug in args.only]
            return run(selected, args.feed, args.version, args.packages, args.work, args.keep)
        changed = bump(args.version, args.sdk, args.date)
        problems = check()
        for problem in problems:
            settings.say(problem)
        settings.say(f"改了 {len(changed)} 篇页面：{'、'.join(changed) or '无'}。")
        return 1 if problems else 0
    except Failed as error:
        settings.say(str(error))
        return 1
    except ToolError as error:
        print(f"docs_examples：{error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
