"""CI 门禁的测试结果与覆盖率核对。"""
from __future__ import annotations

import re
import xml.etree.ElementTree as ET
from collections import Counter
from datetime import datetime
from pathlib import Path
from typing import Dict, List, Tuple

from . import config
from .config import COVERAGE, COVERAGE_WRITTEN, CheckFailed, FAILED, KUN_SHARD, TRX, ToolError
from .projects import expected_shards, kun_unit_projects
from .workflow import registration


# ---------- TRX 汇总 ----------

def timestamp(value: str) -> datetime:
    # Python 3.9 的 fromisoformat 只认 6 位小数与 +00:00 写法。
    value = re.sub(r"(\.\d{6})\d+", r"\1", value.replace("Z", "+00:00"))
    return datetime.fromisoformat(value)


def read_trx(path: Path) -> Tuple[str, Counter, datetime, datetime]:
    root = ET.parse(path).getroot()
    storages = {Path(test.get("storage") or "").name for test in root.iter(TRX + "UnitTest")}
    if len(storages) != 1:
        raise CheckFailed(f"{path.name}：期望恰好一个测试模块，实际 {sorted(storages) or '没有用例'}。")
    module = re.sub(r"\.(dll|exe)$", "", storages.pop(), flags=re.IGNORECASE)
    outcomes = Counter(result.get("outcome") or "?" for result in root.iter(TRX + "UnitTestResult"))
    times = root.find(TRX + "Times")
    if times is None:
        raise CheckFailed(f"{path.name}：缺少 Times。")
    return module, outcomes, timestamp(times.get("start") or ""), timestamp(times.get("finish") or "")


# ci.yml 里分片与门禁作业的结果构件名：test-results-<分片>-attempt-${{ github.run_attempt }}。
ATTEMPT_RESULTS = re.compile(r"test-results-(?P<key>[a-z0-9]+)-attempt-(?P<attempt>[1-9][0-9]*)\Z")


def latest_attempts(downloads: Path, results: Path) -> List[str]:
    """每个分片（含门禁作业）只留尝试号最大的那份结果，挪到 results/test-results-<分片>；返回每个分片取了哪次的说明。"""
    if not downloads.is_dir():
        raise CheckFailed(f"没有下载到测试结果（{downloads} 不存在）。")
    found: Dict[str, Dict[int, Path]] = {}
    for directory in sorted(downloads.iterdir()):
        match = ATTEMPT_RESULTS.match(directory.name)
        if not directory.is_dir() or not match:
            raise CheckFailed(f"认不出的测试结果：{directory.name}（应为 test-results-<分片>-attempt-<尝试号> 目录）。")
        found.setdefault(match.group("key"), {})[int(match.group("attempt"))] = directory
    if not found:
        raise CheckFailed(f"没有下载到测试结果（{downloads} 是空的）。")
    if results.exists():
        raise ToolError(f"{results} 已存在：结果目录由本命令新建。")
    results.mkdir(parents=True)
    rows: List[str] = []
    for key in sorted(found):
        attempts = found[key]
        latest = max(attempts)
        attempts[latest].rename(results / f"test-results-{key}")
        older = sorted(attempt for attempt in attempts if attempt != latest)
        rows.append(f"{key}：第 {latest} 次尝试" + (f"（不用第 {'、'.join(str(a) for a in older)} 次）" if older else ""))
    return rows


def verify(results: Path) -> Tuple[List[str], List[str], List[str]]:
    """返回作业摘要的 Markdown 行、发现的问题与告警；没有问题才算通过。"""
    expected = expected_shards()
    kun = sum(shard == KUN_SHARD for shard in expected.values())
    problems: List[str] = []
    warnings: List[str] = []
    seen: Dict[str, str] = {}
    rows: Dict[str, List[Tuple[str, Counter, float]]] = {}
    spans: Dict[str, Tuple[datetime, datetime]] = {}
    for shard in [*config.SHARDS, KUN_SHARD]:
        directory = results / f"test-results-{shard}"
        if not directory.is_dir():
            problems.append(f"分片 {shard} 没有上传测试结果（{directory.name}）。")
            continue
        rows[shard] = []
        for path in sorted(directory.rglob("*.trx")):
            try:
                module, outcomes, start, finish = read_trx(path)
            except (CheckFailed, ET.ParseError, ValueError) as error:
                problems.append(f"分片 {shard}：{error}")
                continue
            rows[shard].append((module, outcomes, (finish - start).total_seconds()))
            first, last = spans.get(shard, (start, finish))
            spans[shard] = (min(first, start), max(last, finish))
            if module in seen:
                problems.append(f"{module} 跑了不止一次（分片 {seen[module]} 与 {shard}）。")
            seen.setdefault(module, shard)
            if module not in expected:
                problems.append(f"分片 {shard} 跑了 {module}，但它不是本脚本认出的测试项目（核对 test_projects）。")
            elif expected[module] != shard:
                problems.append(f"{module} 应在分片 {expected[module]}，实际在分片 {shard}。")
            failed = sum(count for outcome, count in outcomes.items() if outcome in FAILED)
            if failed:
                problems.append(f"{module}：{failed} 条失败。")
            skipped = sum(count for outcome, count in outcomes.items() if outcome not in FAILED and outcome != "Passed")
            if skipped:
                warnings.append(f"{module}：{skipped} 条未执行或跳过。")
    for module in sorted(set(expected) - set(seen)):
        if expected[module] in rows:
            problems.append(f"{module}（分片 {expected[module]}）没有测试结果。")
    _, registration_problems, _ = registration()
    problems.extend(registration_problems)

    summary = ["## 测试分片汇总", "",
               "| 分片 | 模块 | 用例 | 通过 | 未通过 | 跳过 | 模块累计秒 | 首尾跨度秒 |", "|---|---|---|---|---|---|---|---|"]
    grand: Counter = Counter()
    for shard, entries in rows.items():
        totals: Counter = Counter()
        for _, outcomes, _ in entries:
            totals.update(outcomes)
        grand.update(totals)
        failed = sum(count for outcome, count in totals.items() if outcome in FAILED)
        passed = totals.get("Passed", 0)
        span = (spans[shard][1] - spans[shard][0]).total_seconds() if shard in spans else 0.0
        summary.append(f"| {shard} | {len(entries)} | {sum(totals.values())} | {passed} | {failed} | "
                       f"{sum(totals.values()) - passed - failed} | {sum(seconds for _, _, seconds in entries):.0f} | {span:.0f} |")
    summary += ["", f"合计 {sum(len(entries) for entries in rows.values())} 个模块、{sum(grand.values())} 条用例；"
                    f"kun-platform.slnf 里识别出 {len(expected) - kun} 个测试项目，分片 {KUN_SHARD} 登记 {kun} 个。", ""]
    summary += ["<details><summary>各模块</summary>", "", "| 分片 | 模块 | 用例 | 秒 |", "|---|---|---|---|"]
    for shard, entries in rows.items():
        for module, outcomes, seconds in sorted(entries, key=lambda entry: -entry[2]):
            summary.append(f"| {shard} | {module} | {sum(outcomes.values())} | {seconds:.0f} |")
    summary += ["", "</details>"]
    return summary, problems, warnings


def coverage(directory: Path, rename: bool = False) -> Tuple[List[str], List[str]]:
    """分片 k 的覆盖率文件：tests/kun-unit.slnf 里每个测试项目恰好一份 <项目名>.coverage.cobertura[.<时间戳>].xml，
    且是 Cobertura 格式。返回每个项目一行的清单与发现的问题；没有问题且 rename 为真时，把文件改名为 COVERAGE。"""
    expected = kun_unit_projects()
    found: Dict[str, List[Path]] = {name: [] for name in expected}
    problems: List[str] = []
    for path in sorted(directory.glob("*cobertura*")):
        match = COVERAGE_WRITTEN.match(path.name)
        if not match or match.group(1) not in found:
            problems.append(f"{path.name}：认不出是 {config.KUN_UNIT.name} 里哪个测试项目的覆盖率（文件名应以「<项目名>.coverage.cobertura.」开头）。")
            continue
        try:
            tag = ET.parse(path).getroot().tag
        except ET.ParseError as error:
            problems.append(f"{path.name}：不是合法的 XML（{error}）。")
            continue
        if tag != "coverage":
            problems.append(f"{path.name}：根元素是 {tag}，不是 Cobertura 的 coverage。")
            continue
        found[match.group(1)].append(path)
    rows = []
    for name in expected:
        files = found[name]
        rows.append(f"{name}：{len(files)} 份")
        if not files:
            problems.append(f"{name} 没有覆盖率文件。")
        elif len(files) > 1:
            problems.append(f"{name} 有 {len(files)} 份覆盖率文件：{'、'.join(path.name for path in files)}。")
    if rename and not problems:
        for name in expected:
            found[name][0].rename(directory / COVERAGE.format(module=name))
    return rows, problems
