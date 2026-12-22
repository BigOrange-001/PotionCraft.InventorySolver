"""Compare two independent acceptance tests after a complete cold run."""
import argparse
import csv
import json
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("audit", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
data = json.loads((args.audit / "scores.json").read_text(encoding="utf8"))
meta = data["run"]
evidence = meta["audit"]
cases = []
checks = plans = failed = stricter = missed = 0
for ref in data["cases"]:
    name = ref["map"] + "-" + ref["effect"]
    raw = json.loads((args.audit / (name+".json")).read_text(encoding="utf8"))
    if ref["status"] == "pending" or raw["map"] != ref["map"] or raw["effect"] != ref["effect"]:
        raise ValueError("incomplete audit " + name)
    found = []
    candidates = raw.get("plans", [])
    for index, plan in enumerate(candidates):
        plans += 1
        checks += sum(v[1] for v in plan["checks"].values())
        tested = plan["robust"] and plan["Success"] and plan["Tier"] == meta["arguments"]["tier"]
        failed += not tested
        stricter += tested and not plan["screen"]
        missed += not tested and plan["screen"]
        if tested and plan["screen"] and not raw["overrun"]:
            found.append((round(plan["cost"],3),plan["count"],index))
    price, count = ref.get("ref_cost"), ref.get("ref_count")
    best = min(found,default=None)
    fewest = min(found,default=None,key=lambda p:(p[1],p[0]))
    cases.append(dict(name=name, state=ref["status"], eligible=len(found), tested=ref["validated"],
        reference=bool(ref["references"]), primary=bool(found and found[0][2]==0),
        cost=best[0] if best else None, cost_index=best[2] if best else None, ref_cost=price,
        count=fewest[1] if fewest else None, count_index=fewest[2] if fewest else None, ref_count=count,
        same=bool(ref["references"] and any(v<=price and n<=count for v,n,_ in found)),
        primary_robust=ref["primary"], primary_screen=candidates[0]["screen"] if candidates else None))
if len(cases)!=len(meta["cases"]):
    raise ValueError("case count")
out=args.output
out.mkdir(parents=True,exist_ok=False)
with (out/"cases.csv").open("w",newline="",encoding="utf-8-sig") as handle:
    writer=csv.DictWriter(handle,fieldnames=list(cases[0]))
    writer.writeheader()
    writer.writerows(cases)
def yn(v):
    return "—" if v is None else "是" if v else "否"
def met(case,key):
    return case["reference"] and case["eligible"] and case[key]<=case["ref_"+key]
def count_if(rows,criterion):
    return sum(bool(criterion(r)) for r in rows)
def label(v):
    return "—" if v is None else str(v)
lines=["# 搜索结果复核", "",
       f'每题独立搜索 {meta["arguments"]["seconds"]:g} 秒。共 {plans} 条候选，完成 {checks:,} 次模拟扰动检查，每条包含 {evidence["samples"]} 组联合扰动。',
       f"独立复核失败 {failed} 条，其中 {missed} 条通过了求解器筛选。另有 {stricter} 条通过独立复核但被求解器筛除。",
       "", "下表只计同时通过独立复核和求解器筛选、搜索未超时的方案。求解器还会检查多步误差沿同一方向叠加、血量和药效等级余量。两种检查均为模拟。",
       "", "| 基底 | 题数 | 有合格方案 | 原首选合格 | 有对照 | 最低价达标 | 最少件数达标 | 两项分别达标 | 同一条达标 |",
       "|---|---:|---:|---:|---:|---:|---:|---:|---:|"]
for title,group in [("总计",cases)]+[(m,[c for c in cases if c["name"].startswith(m+"-")]) for m in ("Water","Oil","Wine")]:
    if not group:
        continue
    values=[len(group),count_if(group,lambda r:r["eligible"]),count_if(group,lambda r:r["primary"]),
            count_if(group,lambda r:r["reference"]),count_if(group,lambda r:met(r,"cost")),
            count_if(group,lambda r:met(r,"count")),count_if(group,lambda r:met(r,"cost") and met(r,"count")),
            count_if(group,lambda r:r["same"])]
    lines.append("| "+title+" | "+" | ".join(map(str,values))+" |")
lines += ["","## 逐题对照","","价格含盐，件数不含盐。价格和件数可来自不同方案。无对照的题不计胜负。复核过程没有重新搜索。",
          "", "| 目标 | 原首选通过独立复核 | 原首选通过筛选 | 合格方案数 | 最低价 | 玩家价 | 最少件数 | 玩家件数 |",
          "|---|---|---|---:|---:|---:|---:|---:|"]
for c in cases:
    values=[c["name"],yn(c["primary_robust"]),yn(c["primary_screen"]),
            *[label(c[k]) for k in ("eligible","cost","ref_cost","count","ref_count")]]
    lines.append("| "+" | ".join(values)+" |")
lines += ["",f'社区对照来自 [The Alchemist’s Tome]({data["source"]})。',
          f'复核版本为 `{evidence["core"]}`。',
          f'[评分和运行记录]({(args.audit/"scores.json").resolve().as_uri()})']
(out/"report.md").write_text("\n".join(lines)+"\n",encoding="utf8")
print("\n".join(lines[:13]))
