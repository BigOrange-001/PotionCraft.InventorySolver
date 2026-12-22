"""Summarize limited-inventory evidence. No solver imports or cached plans."""
import argparse
import collections
import json
import statistics
from pathlib import Path


def summarize(root):
    meta = json.loads((root / "run.json").read_text(encoding="utf8"))
    options = meta["arguments"]
    if options["stock"] not in ("early", "start") or options["tier"] != 3:
        raise ValueError("requires an early/start tier III run")
    text = [f"## {root.name}", "",
            f"库存为 {options['stock']}，无盐。每题最多 {options['seconds']:g} 秒，"
            f"{options['workers']} 个工作线程，{options['memory']} MiB 搜索预算。", ""]
    rows, stats = [], collections.Counter()
    timings, cpus, memory = [], [], []
    screened, unscreened = 0, 0
    for base, effect in meta["cases"]:
        f = root / f"{base}-{effect}.json"
        r = json.loads(f.read_text(encoding="utf8")) if f.is_file() else {"status": "pending"}
        plans = r.get("plans", [])
        valid = [p for p in plans if p["Success"] and p["Tier"] == 3 and p["robust"] and p["salt"] == 0]
        screened += sum("screen" in p for p in plans)
        unscreened += sum("screen" not in p for p in plans)
        valid = [p for p in valid if p.get("screen", True)]
        state = r["status"]
        if r.get("overrun"):
            state = "超时"
        elif valid:
            state = "首选通过" if plans[0] in valid else "仅备选通过"
        elif plans:
            state = "复核未过"
        elif state == "KnownImpossible" and "瓶身与目标相差" in r.get("Detail", ""):
            state = "角度受限"
        elif state.startswith("BudgetExhausted"):
            state = "预算内未找到"
        stats[state] += 1
        row = [base, effect, state] + ["—"] * 7
        if state in ("首选通过", "仅备选通过"):
            best = min(valid, key=lambda p: (p["cost"], p["count"]))
            checks = sum(x[1] for x in best["checks"].values())
            row[3:] = [f"{r['FirstGoalSeconds']:.3f}" if r.get("FirstGoalSeconds") is not None else "—",
                       f"{best['cost']:.1f}", str(best["count"]), str(min(p["count"] for p in valid)),
                       str(len(best["steps"])), str(checks), f"{best['minHealth']:.4f}"]
            timings.append(r["elapsed"])
            cpus.append(r["cpu"] / max(.0001, r["elapsed"]))
            memory.append(r["peak"] / 1048576)
        rows.append("| " + " | ".join(row) + " |")
    text.extend(["，".join(f"{state} {count} 项" for state, count in stats.items()) + "。", ""])
    if screened and unscreened:
        raise ValueError("cannot combine screened and unscreened plans in one run")
    if screened:
        text.extend([f"共 {screened} 条候选，仅计同时通过求解器筛选和独立扰动复核的路线。", ""])
    elif unscreened:
        text.extend(["本批未记录单独的求解器筛选结果，仅统计回放和扰动测试。", ""])
    if timings:
        text.extend([f"通过题中最长搜索 {max(timings):.3f} 秒，进程峰值 {max(memory):.0f} MiB，"
                     f"CPU 时间与搜索用时之比的中位数为 {statistics.median(cpus):.1f}。", ""])
    text.extend(["| 基底 | 药效 | 结果 | 首解秒 | 最低价 | 该解件数 | 最少件数 | 操作数 | 扰动次数 | 最低生命 |",
                 "|---|---|---|---:|---:|---:|---:|---:|---:|---:|", *rows, "",
                 f"搜索核心 `{meta['hashes']['PotionCraft.InventorySolver.Core.dll']}`", ""])
    if "audit" in meta:
        text.extend([f"复核程序 `{meta['audit']['audit']}`，联合扰动 {meta['audit']['samples']} 次。", ""])
    return text


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("runs", type=Path, nargs="+")
    args = parser.parse_args()
    content = ["# 有限库存独立搜索", "",
               "每题新进程，空锅起步。15 种限量库存用 early，四种起始材料用 start。"
               "无旋转盐时，初始角度不变。即使距离得分取最大值仍不足 III 级的题单列为角度受限。",
               "", "首解时间记录搜索首次提交候选的时刻。价格、件数只计通过回放且未超时的方案。"
               "操作数、扰动次数和最低生命取最低价方案。通过仅指隔离模拟。", ""]
    for directory in args.runs:
        content += summarize(directory)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf8") as file:
        file.write("\n".join(content))

