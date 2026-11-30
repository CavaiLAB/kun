"""CI 门禁的路径与分片设置。"""
from __future__ import annotations

import re
from pathlib import Path
from typing import Dict, List, Optional

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = ROOT / ".github" / "workflows" / "ci.yml"
CI_CHANGES = ROOT / "scripts" / "ci_changes.py"
CONTAINERS = ROOT / "src" / "Kun.Testing.Containers"
PLATFORM_FIXTURES = ROOT / "tests" / "Kun.Testing.PlatformFixtures"

# 按基线运行 40034799307 的模块壁钟配平。每个分片同时跑 4 个模块，模块启动顺序由 dotnet test 决定、每次不同，
# 所以重模块（Config、Scheduler、Platform.Acceptance、Identity.Server，各 250–400 秒）所在分片的轻模块越少，重模块越早开跑。
# S1-QA-021 第 2 条曾把 Scheduler 与 Events 互换（#284），因 main 运行 40216295478 里分片 b 的 Scheduler 失败回退；
# 配平待 S1-QA-023 / S1-QA-019 的 runner 分组数据后重做。
# 值为 None 的分片收下其余全部项目。改分片只改这里；工作流的矩阵只列分片名。
SHARDS: Dict[str, Optional[List[str]]] = {
    # 真实 Apollo 与调度两个重模块都以等待为主，另配一批不起容器或只起 PostgreSQL 的轻模块。
    "a": [
        "Kun.Configuration.Platform.Tests", "Kun.Scheduler.Tests", "Kun.Lifecycle.Tests", "Kun.Profiles.Tests", "Kun.Gateway.IntegrationTests", "Kun.Common.Tests", "Kun.Docs.Tests", "Kun.Capabilities.Tests", "Kun.Tenancy.Tests", "Kun.Surfaces.Tests", "Kun.ModelGateway.Tests", "Kun.Platform.Host.Tests",
    ],
    # 跨组件验收沿用原 CRM 重型验收的分片，和身份服务分开。CRM 与 Registry 也在这里运行真实 qian CLI。
    "b": ["Kun.Platform.AcceptanceTests", "Kun.Sample.Crm.Tests", "Kun.Registry.Tests", "Kun.EventBus.IntegrationTests", "Kun.Files.Tests"],
    # 身份、鉴权、审计、数据、容器夹具自测，以及今后新增的测试项目。
    "c": None,
}

# 分片 k：仓库根 tests/ 下的测试，不在 kun-platform.slnf 里，单独登记（S1-KUN-020）。单元测试照 tests/kun-unit.slnf
# （收覆盖率），集成测试照下面的清单（Testcontainers）。仓库根其余测试项目由 ci.yml 里 dotnet 区域的专属作业
# dotnet test --project 运行（如样例 NativeAOT 作业运行的 tests/Kun.Integration.AotTests），或者写在 NOT_IN_CI 里；
# 每个测试项目都有着落由 registration 核对。
KUN_SHARD = "k"
KUN_UNIT = ROOT / "tests" / "kun-unit.slnf"
KUN_INTEGRATION = ["tests/Kun.IntegrationTests/Kun.IntegrationTests.csproj"]
# 仓库根明知不在 CI 跑的测试项目：项目文件（相对仓库根）→ 原因。registration 核对表里的路径是 git 跟踪的测试项目、不在
# 别处登记；表过期了（项目搬走、改名，或者已经进了 CI）即失败。
NOT_IN_CI: Dict[str, str] = {
    "samples/Kun.Sample.Tests/Kun.Sample.Tests.csproj": "要 Aspire 的服务发现环境变量",
}
# 读 ci.yml 用的 YAML 子集读取器，与仓库根 scripts/tests/test_ci_workflow.py 核对工作流结构用的是同一个。
CI_YAML = ROOT / "scripts" / "tests" / "ci_yaml.py"
# coverlet 写出的文件名是 <前缀>.coverage.cobertura.<毫秒时间戳>.xml，核对后改成不带时间戳的 COVERAGE。
COVERAGE = "{module}.coverage.cobertura.xml"
COVERAGE_WRITTEN = re.compile(r"(.+)\.coverage\.cobertura(?:\.\d+)?\.xml\Z")

TRX = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
FAILED = {"Failed", "Error", "Timeout", "Aborted"}
IMAGE_DEFAULT = re.compile(r'"(QIAN_TEST_IMAGE_[A-Z0-9_]+)"\s*,\s*"([^"]+)"')
IMAGE_VARIABLE = re.compile(r'"(QIAN_TEST_IMAGE_[A-Z0-9_]+)"')
IMAGE_PROPERTY = re.compile(r'\bstatic\s+string\s+(\w+)\s*=>\s*\w+\(\s*"(QIAN_TEST_IMAGE_[A-Z0-9_]+)"')
IMAGE_USE = re.compile(r"\bContainerImages\.(\w+)")
TOP_LEVEL_TYPE = re.compile(r"^(?:(?:public|internal|sealed|abstract|static|partial)\s+)*(?:class|record|struct)\s+([A-Z]\w*)", re.MULTILINE)
# 测试运行器的包：xunit.v3（元包、core 与各 mtp 变体）、xunit v2、Microsoft.NET.Test.Sdk、MSTest、NUnit、TUnit。
# 只引断言库或扩展点的支撑库（xunit.v3.assert、xunit.v3.extensibility.core，如容器夹具）不是测试项目。
TEST_RUNNER = re.compile(r'<PackageReference\b[^>]*\bInclude="(?:xunit\.v3(?:\.core)?(?:\.mtp-[\w.-]+)?|xunit(?:\.core)?'
                         r'|Microsoft\.NET\.Test\.Sdk|MSTest(?:\.TestFramework|\.TestAdapter)?|NUnit|NUnit3TestAdapter|TUnit(?:\.Engine)?)"',
                         re.IGNORECASE)
TEST_SDK = re.compile(r'(?:<Project\b[^>]*\bSdk="|<Sdk\b[^>]*\bName=")MSTest\.Sdk\b', re.IGNORECASE)
TEST_PROJECT = re.compile(r"<IsTestProject>\s*true\s*</IsTestProject>", re.IGNORECASE)
NOT_TEST_PROJECT = re.compile(r"<IsTestProject>\s*false\s*</IsTestProject>", re.IGNORECASE)
# 工作流一步的 run 里 dotnet test 的 --project 参数（--project 路径、--project=路径，可带引号）。
DOTNET_TEST = re.compile(r"\bdotnet\s+test\b(?P<arguments>[^\n;&|]*)")
PROJECT_ARGUMENT = re.compile(r"""(?:^|\s)--project(?:\s+|=)(?:"(?P<double>[^"]+)"|'(?P<single>[^']+)'|(?P<plain>[^\s"']+))""")
DOTNET_JOB = re.compile(r"\bneeds\.changes\.outputs\.dotnet\s*==\s*'true'")
# 触发过滤自检
CSHARP_STRING = re.compile(r'(\$+@|@\$+|\$+|@)?("{3,}|")')
PATH_CALL = re.compile(r"\bPath\s*\.\s*(?:Combine|Join)\s*\(")
ROOT_LOCATOR = re.compile(r'"Kun\.slnx"|Repo(?:sitory)?Root')
ESCAPES = {"n": "\n", "r": "\r", "t": "\t", "0": "\0", "a": "\a", "b": "\b", "f": "\f", "v": "\v"}
MSBUILD_PATH = re.compile(r'\b(?:Include|Update|Project)\s*=\s*"([^"]*)"')
PYTHON_SCRIPT = re.compile(r"\bpython3?\s+(?:-[A-Za-z]\S*\s+)*([\w./-]+\.py)\b")
PYTHON_UNITTEST = re.compile(r"\bpython3?\s+-m\s+unittest\s+discover\b([^\n]*)")
PATH_TYPES = {"Path", "PurePath", "PosixPath", "PurePosixPath"}


class CheckFailed(Exception):
    """核对不通过（退出码 1）。"""


class ToolError(Exception):
    """输入或环境不对，工具无法给出结论（退出码 2）。"""
