#!/usr/bin/env python3
"""dotnet 区域的测试分片、镜像预拉、结果汇总与触发过滤自检（S1-QA-018）。只依赖标准库。

仓库根的 .github/workflows/ci.yml 依次调用（S1-KUN-020）：

  python3 scripts/dotnet_ci.py shard <分片> --out <文件.slnf>
      写出分片的解决方案筛选文件，交给 dotnet test --solution。分片清单见 SHARDS；
      tests/kun-platform.slnf 的平台测试按 SHARDS 分到 a、b、c。分片 k 运行
      tests/kun-unit.slnf 的单元测试与 KUN_INTEGRATION 的集成测试。
  python3 scripts/dotnet_ci.py coverage <目录>
      分片 k 上传覆盖率之前核对：tests/kun-unit.slnf 里每个测试项目在目录下恰好一份
      <项目名>.coverage.cobertura.<时间戳>.xml（文件名前缀见仓库根 tests/Directory.Build.props），且是 Cobertura 格式；
      核对通过后去掉文件名里的时间戳，改成 <项目名>.coverage.cobertura.xml。
  python3 scripts/dotnet_ci.py images [<分片>]
      列出分片里的测试项目会拉的容器镜像，不给分片则列出全部。镜像名取通用夹具和平台测试夹具里
      QIAN_TEST_IMAGE_* 变量的缺省值；环境变量已覆盖的取覆盖值，与测试实际拉的一致。列不出即工具出错：夹具目录（CONTAINERS）
      不在、解析不出缺省镜像、项目文件读不了，或者分片里有项目引用了夹具项目、却一个镜像也没解析出来（扫描器漏看了它们）。
      分片里没有容器测试、解析出 0 个镜像不算错。工作流在后台预拉之前先在前台跑它，列不出这一步就失败。
  python3 scripts/dotnet_ci.py prefetch [<分片>] --state <目录>
      顺序 docker pull 上面列出的镜像，逐个记录结果与耗时，结束时写 done 标记。工作流在后台运行它；
      拉取失败只记录，Testcontainers 启动容器前会自己补拉。
  python3 scripts/dotnet_ci.py wait-prefetch --state <目录> [--timeout 秒]
      有界等待后台预拉结束并打印记录；超时或预拉进程已退出都照常返回 0。
  python3 scripts/dotnet_ci.py latest-attempts <下载目录> <结果目录>
      各分片与门禁作业上传的结果构件名带尝试号（test-results-<分片>-attempt-<尝试号>），汇总作业按模式全部下载，
      每个构件一个子目录。「重跑失败的作业」之后，重跑过的分片每次尝试各有一份，没重跑的只有第 1 次的。
      这里每个分片取尝试号最大的那份，挪到 <结果目录>/test-results-<分片>，交给 verify；认不出的子目录即失败。
      不按构件 ID 取：download-artifact 对同名构件只留 ID 最大的一份，而重跑后的 ID 不一定更大。
  python3 scripts/dotnet_ci.py verify <结果目录>
      按两个筛选文件及集成测试清单核对 TRX。每个模块应在所属分片运行一次，失败或缺失都会拦截。
  python3 scripts/dotnet_ci.py registration
      逐个核对登记到平台分片、单元与集成分片、专属作业的项目，并检查已标明原因的豁免。
  python3 scripts/dotnet_ci.py paths-check
      从仓库根扫描 .NET 项目及工作流的 Python 入口，按真实工作目录核对区域表。
      dotnet 区域的作业读到的这些文件必须被重新纳入，否则只改它们的 PR 会漏跑读取它们的测试。核对 .NET 源码的字符串、
      MSBuild 项的路径与 ci.yml 运行的 Python 写成的仓库路径，识别的写法见 tests/README.md §5.1。

退出码：0 通过；1 核对不通过；2 工具出错。
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import List, Optional

from kun_ci import config
from kun_ci.config import COVERAGE, CheckFailed, KUN_SHARD, NOT_IN_CI, ToolError
from kun_ci.images import prefetch, shard_images, wait_prefetch
from kun_ci.paths import dotnet_paths, paths_check
from kun_ci.projects import expected_shards, kun_projects, platform_projects, test_projects, write_filter
from kun_ci.results import coverage, latest_attempts, verify
from kun_ci.workflow import ROOT_KINDS, dedicated_tests, registration


# ---------- 入口 ----------

def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="ci.yml 里 dotnet 区域的测试分片、镜像预拉、结果汇总、覆盖率核对与触发过滤自检")
    commands = parser.add_subparsers(dest="command", required=True)
    shard_parser = commands.add_parser("shard", help="写出分片的解决方案筛选文件")
    shard_parser.add_argument("shard", choices=[*config.SHARDS, KUN_SHARD])
    shard_parser.add_argument("--out", type=Path, required=True)
    images_parser = commands.add_parser("images", help="列出分片会拉的测试镜像")
    images_parser.add_argument("shard", nargs="?", choices=list(config.SHARDS))
    prefetch_parser = commands.add_parser("prefetch", help="顺序拉取分片的测试镜像")
    prefetch_parser.add_argument("shard", nargs="?", choices=list(config.SHARDS))
    prefetch_parser.add_argument("--state", type=Path, required=True)
    wait_parser = commands.add_parser("wait-prefetch", help="有界等待后台预拉结束")
    wait_parser.add_argument("--state", type=Path, required=True)
    wait_parser.add_argument("--timeout", type=float, default=180)
    latest_parser = commands.add_parser("latest-attempts", help="每个分片只取最新一次尝试的结果（按构件名里的尝试号）")
    latest_parser.add_argument("downloads", type=Path)
    latest_parser.add_argument("results", type=Path)
    verify_parser = commands.add_parser("verify", help="汇总核对各分片的 TRX")
    verify_parser.add_argument("results", type=Path)
    verify_parser.add_argument("--summary", type=Path, default=os.environ.get("GITHUB_STEP_SUMMARY") or None)
    coverage_parser = commands.add_parser("coverage", help="核对分片 k 的覆盖率文件：kun-unit.slnf 里每个测试项目恰好一份；通过后去掉文件名里的时间戳")
    coverage_parser.add_argument("directory", type=Path)
    commands.add_parser("paths-check", help="核对 dotnet 区域的路径匹配没有漏掉作业读取的文档")
    commands.add_parser("registration", help="核对每个测试项目都有着落：核对两个根筛选文件、集成测试名单、专属作业和显式豁免")
    args = parser.parse_args(argv)

    try:
        if args.command == "shard":
            write_filter(args.shard, args.out)
        elif args.command == "images":
            for image in shard_images(args.shard):
                print(image)
        elif args.command == "prefetch":
            prefetch(args.shard, args.state)
        elif args.command == "wait-prefetch":
            wait_prefetch(args.state, args.timeout)
        elif args.command == "latest-attempts":
            rows = latest_attempts(args.downloads, args.results)
            print("\n".join(rows))
            print(f"每个分片取最新一次尝试的结果：{len(rows)} 份，在 {args.results}。")
        elif args.command == "verify":
            summary, problems, warnings = verify(args.results)
            for warning in warnings:
                print("::warning::" + warning)
            print("\n".join(summary))
            if args.summary:  # 不通过也写摘要，便于对照
                with Path(args.summary).open("a", encoding="utf-8") as out:
                    out.write("\n".join(summary) + "\n")
            if problems:
                raise CheckFailed("\n".join(problems))
            print("汇总核对通过。")
        elif args.command == "coverage":
            rows, problems = coverage(args.directory, rename=True)
            print("\n".join(rows))
            if problems:
                raise CheckFailed("\n".join(problems))
            print(f"覆盖率核对通过：{len(rows)} 个测试项目各一份，已改名为 {COVERAGE.format(module='<项目名>')}。")
        elif args.command == "paths-check":
            counts = paths_check()
            print(f"触发过滤自检通过：对得上仓库文件的路径引用 .NET 源码 {counts['.NET 源码']} 处、MSBuild 项 {counts['MSBuild 项']} 处、"
                  f"dotnet 区域的作业运行的 {counts['Python 文件']} 个 Python 文件 {counts['Python']} 处，只改这些文件的 PR 都会触发 dotnet 区域的作业；"
                  f"其中 {counts['重新纳入']} 处落在 dotnet 区域排除的 pm/、docs/ 或根目录 Markdown 里、已被重新纳入。")
        elif args.command == "registration":
            rows, problems, counts = registration()
            print(f"仓库根的测试项目（_import/ 之外，tests/gates 除外）{len(rows)} 个，各自的着落：")
            for project, place in rows:
                print(f"  {project}：{place}")
            if problems:
                raise CheckFailed("测试项目着落核对不通过：\n" + "\n".join(problems))
            kinds = "、".join(f"{kind} {counts[kind]}" for kind in ROOT_KINDS if counts[kind])
            print(f"测试项目着落核对通过：仓库根 {sum(counts.values())} 个（{kinds}），过渡目录 0 个。")
        return 0
    except CheckFailed as error:
        print(str(error), file=sys.stderr)
        return 1
    except (ToolError, OSError, ET.ParseError, json.JSONDecodeError) as error:
        print(f"工具出错：{error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
