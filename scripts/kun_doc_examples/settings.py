"""文档示例的读者环境与公共设置。"""
from __future__ import annotations

import re
import release_feed
from pathlib import Path




ROOT = Path(__file__).resolve().parents[2]
EXAMPLES = Path("samples/docs")
SOLUTION = Path("Kun.slnx")
NUGET_ORG = "https://api.nuget.org/v3/index.json"
GITHUB_PACKAGES = "nuget.pkg.github.com"
SECRETS = ("KUN_PLATFORM_FEED_USER", "KUN_PLATFORM_FEED_TOKEN")
RELEASE = re.compile(r"^\d{4}\.[1-9]\d?\.[1-9]\d?(?:-(?:hotfix|beta)\.[1-9]\d*)?$")
# 页面里的 Kun 版本号：发布版本（可以带 -hotfix.N），或者程序集版本（版本的数字部分加 .0）。
VERSION_TOKEN = re.compile(r"(?<![\d.])(20\d{2}\.[1-9]\d?\.[1-9]\d?)(\.0|-hotfix\.[1-9]\d*)?(?!\d)(?!\.\d)")
# 每篇页面开头的那句「…在 <日期> 用 .NET SDK <版本>、Kun <版本> 照着跑过一遍」。
RAN = re.compile(r"在 (\d{4}-\d{2}-\d{2}) 用 \.NET SDK (\d+\.\d+\.\d+)、Kun (\S+?) 照着跑过一遍")
GUID_V7 = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}")
TRACE_ID = re.compile(r"[0-9a-f]{32}")
JWT = re.compile(r"[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*")
# 发布页在这个仓库：发版后照页面克隆它的发布标签（release_finish.py 打的 v<版本>）、下载发布页附带的 NuGet.config。
REPOSITORY = "https://github.com/" + release_feed.REPOSITORY
# 照页面跑的进程一律用的界面语言。页面上贴的错误文案是中文界面语言下的；.NET 按 LC_ALL、LC_MESSAGES、LANG 定界面语言，
# 没设或是 C、C.UTF-8 时，Linux 上落到固定区域（Kun 的文案回退到 zh-CN），macOS 上跟着系统语言走，英文环境下文案就是英文。
READER_LOCALE = "zh_CN.UTF-8"
# 单条命令、等服务启动、打本地包源的上限，都远小于 CI 作业的超时：卡住时这一步先失败，摘要与日志还来得及留下。
COMMAND_TIMEOUT = 600
SERVER_TIMEOUT = 600
PACK_TIMEOUT = 600


class ToolError(Exception):
    """输入或环境不对，给不出结论（退出码 2）。"""


class Failed(Exception):
    """核对不通过（退出码 1）。"""


def say(text: str = "") -> None:
    print(text, flush=True)


def tail(text: str, lines: int = 60) -> str:
    rows = text.rstrip("\n").split("\n")
    return "\n".join(rows[-lines:]) if len(rows) > lines else "\n".join(rows)
