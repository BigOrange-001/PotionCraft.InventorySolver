"""Write a local comparison of one or two independently scored runs."""
import argparse
import csv
import json
import statistics
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("baseline", type=Path, nargs="?")
parser.add_argument("current", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
a, b = [json.loads((root / "scores.json").read_text(encoding="utf8"))
        for root in (args.baseline or args.current, args.current)]
if a["sha256"] != b["sha256"] or a["run"]["cases"] != b["run"]["cases"]:
    parser.error("reference revision or case list differs")
for name, digest in a["run"]["hashes"].items():
    if name.endswith(".json") and b["run"]["hashes"].get(name) != digest:
        parser.error("world revision differs")
for key in ("stock", "mode", "tier", "no_vortex", "workers", "seconds", "memory", "segmented"):
    if a["run"]["arguments"].get(key) != b["run"]["arguments"].get(key):
        parser.error(f"unmatched setting {key}")
out = args.output
out.mkdir(parents=True, exist_ok=False)
base, current = a["cases"], b["cases"]
def total(rows, pred):
    return sum(bool(pred(r)) for r in rows)

def short(row, key):
    return str(row.get(key, "—"))

def summary(label, rows):
    def gap(label):
        return total(rows, lambda r: r.get(label+"_gap", 1) <= 0)
    return (f'| {label} | {len(rows)} | {total(rows, lambda r: r["status"] == "pass")} | '
            f'{sum(r["primary"] for r in rows)} | {total(rows, lambda r: r["references"])} | '
            f'{gap("cost")} | {gap("count")} | {gap("tome")} | '
            f'{total(rows, lambda r: r.get("both"))} | {total(rows, lambda r: r.get("one_plan"))} |')

settings = b["run"]["arguments"]
report = [
    "# 独立搜索对照",
    "",
    f'每题 {settings["seconds"]:g} 秒，{settings["workers"]} 个工作线程，目标 {settings["tier"]} 级。'
    '每题从新进程空锅开始。路线库、上题结果和社区记录均不输入搜索。',
    "",
    "| 版本与基底 | 题数 | 至少一条通过 | 首选通过 | 有对照 | 游戏价达标 | 件数达标 | 社区价达标 | 分别达标 | 同一条达标 |",
    "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    *([summary(args.baseline.name, base)] if args.baseline else []), summary(args.current.name, current)]
for m in ("Water", "Oil", "Wine"):
    report.append(summary(m, [r for r in current if r["map"] == m]))
report += ["", "达标指同基底、同药效、同等级下不高于玩家记录。分别达标允许最低价和最少件数来自不同方案。"
           "同一条达标要求同一方案达到这两个最低值。价格含旋转盐，件数不含盐。无对照记为缺项。",
           "", f'游戏价严格更低 {total(current,lambda r:r.get("strict_cost_win"))} 项，'
           f'件数严格更少 {total(current,lambda r:r.get("strict_count_win"))} 项。'
           '测试包括研磨、加水、搅拌及漩涡的输入扰动。模拟结果仍需实机复核。',
           "", "## 运行情况", ""]
for root, rows in [(args.baseline, base), (args.current, current)]:
    if root is None:
        continue
    ran = [r for r in rows if r.get("seconds") and r.get("cpu_seconds") is not None]
    if ran:
        report.append(f'- {root.name} 最长搜索 {max(r["seconds"] for r in ran):.3f} 秒，'
                      f'进程峰值 {max(r["peak_bytes"] for r in ran)/2**20:.0f} MiB，'
                      f'CPU 时间除以搜索用时的中位数为 {statistics.median(r["cpu_seconds"]/r["seconds"] for r in ran):.1f}。')
report += ["", "## 逐题结果", "", "表内新版两列分别取通过扰动复核的最低价和最少件数。"
           "首选未通过的题目单独标注。时间只计搜索，另行复核用时不计入。",
           "", "| 基底 | 药效 | 状态 | 首选 | 对照版价 | 新版价 | 玩家价 | 新版件数 | 玩家件数 | 秒 |",
           "|---|---|---|---|---:|---:|---:|---:|---:|---:|"]
for old, row in zip(base, current):
    if not args.baseline:
        old = {}
    tm = row.get("seconds")
    report.append(f'| {row["map"]} | {row["effect"]} | {row["status"]} | '
                  f'{"通过" if row["primary"] else "未通过" if row["evaluated"] else "—"} | '
                  f'{short(old,"cost")} | {short(row,"cost")} | {short(row,"ref_cost")} | '
                  f'{short(row,"count")} | {short(row,"ref_count")} | {round(tm, 3) if tm else "—"} |')
report += ["", "## 来源与复核", "",
           f'- [The Alchemist’s Tome]({b["source"]})，表格 SHA-256 为 `{b["sha256"]}`。',
           *([f'- [对照版评分]({(args.baseline/"scores.json").resolve().as_uri()})'] if args.baseline else []),
           f'- [新版评分]({(args.current/"scores.json").resolve().as_uri()})',
           '- 评分文件保留程序和地图摘要、对照行号、失败项及各项最优方案的下标。']
if not args.baseline:
    table_start = next(i for i, line in enumerate(report) if "| 对照版价 |" in line)
    for i in range(table_start,table_start+2+len(current)):
        cols = report[i].split("|")
        del cols[5]
        report[i] = "|".join(cols)
(out / "report.md").write_text("\n".join(report)+"\n", encoding="utf8")
with (out / "cases.csv").open("w", newline="", encoding="utf-8-sig") as handle:
    keys = list(dict.fromkeys(key for r in current for key in r))
    table = csv.DictWriter(handle, fieldnames=keys+(["base_status","base_cost","base_count"] if args.baseline else []))
    table.writeheader()
    for old, row in zip(base, current):
        table.writerow(dict(row, base_status=old["status"], base_cost=old.get("cost"), base_count=old.get("count")) if args.baseline else row)

