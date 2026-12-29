"""Cross-check the single-effect benchmark matrix against the embedded route audit."""

import argparse
import csv
import json
from collections import defaultdict
from pathlib import Path

from index_library import load_library


def build(folder, audit, floors, dest, batches):
    bases = {"Water": "水", "Oil": "油", "Wine": "酒"}
    targets = {}
    for r in json.loads(floors.read_bytes()):
        if len(r["goals"]) == 1 and r["goals"][0].endswith(":3"):
            k = r["map"], r["goals"][0][:-2], r["count"]
            targets[k] = r
    measured = {}
    for directory in batches:
        for file in directory.glob("*.json"):
            if file.name.startswith("stock"):
                continue
            r = json.loads(file.read_bytes())
            k = r["map"], r["effect"], r["count"]
            if k not in targets or k in measured or k[2] not in range(1, 5):
                raise ValueError(f"Unexpected or duplicate case {file}")
            measured[k] = r
    routes = defaultdict(list)
    for r in load_library(folder, audit):
        if len(r["goals"]) == 1:
            routes[r["map"], r["goals"][0][:-2], r["count"]].append(r)

    lines = [
        "# 全基底单效三级幻影裙用盐表", "",
        "每格依次列出最低已验盐量、稳健版盐量、该份数的理论下界。仅计日盐与月盐的总粒数。",
        "✓ 标在达到下界的结果旁。第一项只保证原操作离线回放成功。稳健版还通过了运行时安全检查和独立扰动回放。", "",
        "每题先跑恰好一、二、三份。首轮三份未达界时再跑四份，后续优化不改动首轮入选范围。",
        "“弧长不足”有路径长度证明。“未解”表示搜索没找到有效路线。“—”表示本轮未测。", "",
    ]
    table = [["基底", "药效", "幻影裙份数", "状态", "角度下界", "几何下界", "联合下界",
              "最低已验盐量", "日盐", "月盐", "步骤", "稳健盐量", "稳健日盐", "稳健月盐", "稳健步骤",
              "最低路线编号", "稳健路线编号"]]
    for base, label in bases.items():
        effects = sorted({e for b, e, n in targets if b == base})
        lines.extend([f"## {label}基底", "", "| 三级药效 | 1 份 | 2 份 | 3 份 | 4 份 |",
                      "| --- | ---: | ---: | ---: | ---: |"])
        for effect in effects:
            first = measured[base, effect, 3]
            if ((base, effect, 4) in measured) == bool(first["optimal"]):
                raise ValueError(f"Fourth quota does not match initial result for {base} {effect}")
            row = [effect]
            for n in range(1, 5):
                key = base, effect, n
                if n == 4 and key not in measured:
                    row.append("—")
                    continue
                run, floor = measured[key], targets[key]
                prefix = [label, effect, n]
                bounds = [floor["angle"], floor["geometry"], floor["lower"]]
                if not routes[key]:
                    if run["salt"] is not None:
                        raise ValueError(f"Missing solution {key}")
                    cell = "弧长不足" if floor["insufficient"] else "未解"
                    row.append(cell)
                    table.append(prefix + [cell] + bounds + [""] * 10)
                    continue
                plans = sorted(routes[key], key=lambda a: (a["salt"], not a["full"]))
                best = plans[0]
                safe = next(x for x in plans if x["full"])
                if floor["insufficient"] or (run["salt"] is not None and run["salt"] < best["salt"]):
                    raise ValueError(f"Inconsistent quota {key}")

                def verify(plan):
                    steps = plan["plan"]["steps"]
                    throws = [s["id"] for s in steps if s["action"] == "Ingredient"]
                    salts = [s for s in steps if s["action"] == "Salt"]
                    if throws != ["PhantomSkirt"] * n or plan["lower"] != floor["lower"]:
                        raise ValueError(f"Bad quota or proof {key}")
                    amounts = [sum(s["Amount"] for s in salts if s["id"] == kind) for kind in ("Sun Salt", "Moon Salt")]
                    if sum(amounts) != plan["salt"] or plan["plan"]["Tier"] != 3:
                        raise ValueError(f"Bad salt tally or tier {key}")
                    return [plan["salt"], *amounts, len(steps)]

                def mark(plan):
                    return str(plan["salt"]) + ("✓" if plan["optimal"] else "")

                row.append(f'{mark(best)} / {mark(safe)} / {floor["lower"]}')
                state = "稳健达界" if safe["optimal"] else "原操作达界" if best["optimal"] else "可行"
                table.append(prefix + [state] + bounds + verify(best) + verify(safe) + [best["id"], safe["id"]])
            lines.append("| " + " | ".join(row) + " |")
        lines.append("")
    if len(table) != len(measured) + 1:
        raise ValueError("Unmatched benchmark rows")
    dest.mkdir(parents=True, exist_ok=True)
    (dest / "Singles.md").write_bytes("\n".join(lines).encode())
    with (dest / "Singles.csv").open("w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f).writerows(table)
    print(f"{len(measured)} single-effect quotas indexed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("folder", "audit", "floors", "dest"):
        parser.add_argument(name, type=Path)
    parser.add_argument("batches", nargs="+", type=Path)
    build(**vars(parser.parse_args()))
