"""Evaluate price at each non-dominated human ingredient limit, after replay only."""
import argparse
import csv
import hashlib
import json
from pathlib import Path

from score import benchmarks


def frontier(rows):
    # At each new ingredient count a benchmark only matters if it is
    # strictly cheaper than every recipe using fewer ingredients.
    best = float("inf")
    for row in sorted(rows, key=lambda x: (x["count"], x["cost"], x["row"])):
        if row["cost"] < best:
            best = row["cost"]
            yield row


def compare(audit, maps, sheet):
    data = json.loads((audit / "scores.json").read_text(encoding="utf8"))
    meta = data["run"]
    args = meta["arguments"]
    if "audit" not in meta or args["stock"] != "full" or args["no_vortex"]:
        raise ValueError("requires a full-stock audit with vortices")
    common = (maps / "common.json").read_bytes()
    if (hashlib.sha256(common).hexdigest() != meta["hashes"]["common.json"]
            or hashlib.sha256(sheet.read_bytes()).hexdigest() != data["sha256"]):
        raise ValueError("benchmark or map changed")
    prices = {r["id"]: round(r["price"], 1) for r in json.loads(common)["ingredients"]}
    refs, _ = benchmarks(sheet, prices, args["tier"])
    cases = []
    for case in data["cases"]:
        key = (case["map"], case["effect"])
        if case["status"] == "pending":
            raise ValueError("incomplete audit " + str(key))
        raw = json.loads((audit / ("-".join(key) + ".json")).read_text(encoding="utf8"))
        valid = [(round(p["cost"], 3), p["count"], i) for i, p in enumerate(raw.get("plans", []))
                 if p["Success"] and p["Tier"] == args["tier"] and p["screen"] and p["robust"]
                 and not raw["overrun"]]
        targets = list(frontier(refs.get(key, [])))
        evaluated = []
        for ref in targets:
            best = min((plan for plan in valid if plan[1] <= ref["count"]), default=None)
            gap = round(best[0] - ref["cost"], 3) if best else None
            evaluated.append(dict(name="-".join(key), reference_row=ref["row"],
                limit=ref["count"], reference_cost=ref["cost"], cost=best[0] if best else None,
                count=best[1] if best else None, plan_index=best[2] if best else None, gap=gap,
                met=gap is not None and gap <= 0, improved=gap is not None and gap < 0))
        cases.append(("-".join(key), evaluated))
    return cases, meta, data["source"]


def write(cases, meta, source, out):
    out.mkdir(parents=True, exist_ok=False)
    all_points = [r for _, rows in cases for r in rows]
    if not all_points:
        raise ValueError("no comparable records")
    with (out / "points.csv").open("w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(all_points[0]))
        writer.writeheader()
        writer.writerows(all_points)
    lines = ["# 限定件数的成本对照", "",
             f'每题从零搜索 {meta["arguments"]["seconds"]:g} 秒。只统计通过求解器筛选和独立复核且未超时的方案。',
             "按每种药效的玩家记录从少到多放宽材料件数上限。只有在多用材料能降低花费时，才增加一档。",
             "在每一档里，求解器可以少用材料，花费含旋转盐。若无符合件数上限的合格方案，该档计为未通过。",
             "", "| 基底 | 有对照的题 | 每档都达标的题 | 总档数 | 达标 | 其中更便宜 | 没有件数合格方案 |",
             "|---|---:|---:|---:|---:|---:|---:|"]
    for title in ("总计", "Water", "Oil", "Wine"):
        group = [rows for name, rows in cases if rows and (title == "总计" or name.startswith(title + "-"))]
        if not group:
            continue
        points = [r for rows in group for r in rows]
        cells = [title, len(group), sum(all(r["met"] for r in rows) for rows in group), len(points),
                 sum(r["met"] for r in points), sum(r["improved"] for r in points),
                 sum(r["cost"] is None for r in points)]
        lines.append("| " + " | ".join(map(str, cells)) + " |")
    print("\n".join(lines[:12]))
    lines += ["", "## 逐项结果", "", "| 药效 | 件数上限 | 玩家最低价 | 求解器最低价 | 实际件数 | 价差 |",
              "|---|---:|---:|---:|---:|---:|"]
    for point in all_points:
        cells = [point[k] for k in ("name", "limit", "reference_cost", "cost", "count", "gap")]
        lines.append("| " + " | ".join("—" if x is None else str(x) for x in cells) + " |")
    lines += ["", f"社区对照来自 [The Alchemist’s Tome]({source})。表格只在搜索完成后读取。",
              "每档的来源行号和入选候选编号（从 0 起）见 [逐档记录](points.csv)。"]
    (out / "report.md").write_text("\n".join(lines) + "\n", encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for field in ("audit", "maps", "sheet", "output"):
        parser.add_argument(field, type=Path)
    paths = parser.parse_args()
    write(*compare(paths.audit, paths.maps, paths.sheet), paths.output)
