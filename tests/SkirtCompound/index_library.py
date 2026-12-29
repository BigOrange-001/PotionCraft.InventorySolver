"""Build a slot index only from the just-audited, embedded recipes."""
from collections import defaultdict
from pathlib import Path
import argparse
import csv
import json


def load_library(folder, audit):
    source = {}
    for base in ("Water", "Oil", "Wine"):
        for line in (folder / (base + ".tsv")).read_text(encoding="utf-8").splitlines():
            key, tag, goals, _ = line.split("\t")
            assert (base, key) not in source
            source[base, key] = (tag, goals.split(","))
    for path in audit.glob("*.json"):
        d = json.loads(path.read_bytes())
        tag, targets = source.pop((d["map"], d["id"]))
        plan = d["plan"]
        assert d["goals"] == targets and d["full"] == (tag == "full")
        assert plan["Success"] and plan["salt"] == d["salt"] >= d["lower"]
        assert d["optimal"] == (d["salt"] == d["lower"])
        assert plan["count"] == d["count"]
        if d["full"]:
            assert d["safety"] and d["robust"] and plan["robust"]
            assert all(a == b for a, b in plan["checks"].values())
        yield d
    if source:
        raise ValueError(f"Missing audit results for {len(source)} routes")


def index(folder, manifest, audit, dest):
    data = json.loads(manifest.read_bytes())
    groups = defaultdict(list)
    for route in load_library(folder, audit):
        groups[route["map"], tuple(sorted(route["goals"]))].append(route)
    bases = {"Water": "水", "Oil": "油", "Wine": "酒"}
    matches = []
    columns = ["阶段", "槽号", "容器", "基底", "药效等级", "幻影裙", "日盐", "月盐", "总盐",
               "理论下界", "达到下界", "稳健检验", "步数", "原操作最低生命", "扰动最低生命", "通过次数", "检查次数", "库中标识"]
    content = ["# 炼金石与盐的药剂索引", "",
        "在空锅开启幻影裙模式，按表选择基底、效果与整锅份数。开启「仅安全路线」优先尝试稳健解。编号与炼金机清单一致，同一药剂可用于不同槽位。",
        "",
        "每项依次写基底、幻影裙份数和日月盐总粒数。表中列出已收录的最低用盐方案，盐量相同优先稳健、份数较少的路线。理论最低只针对同一基底、药效和份数。未达界的最低实耗仍可能降低。零盐达到盐耗下界，未证明份数最少。",
        "",
        "稳健表示通过本地地图完整回放、操作误差筛选和独立压力检查。游戏实耗以收效后的读数为准。两列可能使用不同基底或不同份数。", ""]
    slots = defaultdict(list)
    for case, info in data["cases"].items():
        stage, number, base = case.split("-")
        goals = tuple(sorted(info["targets"]))
        rows = groups[base, goals]
        if not rows or not any(item["full"] for item in rows):
            raise ValueError(f"No robust route for {case}")
        slots[stage, number].append((info, rows))
        for r in sorted(rows, key=lambda x: (x["count"], x["salt"])):
            plan = r["plan"]
            def grains(kind):
                return sum(s["Amount"] for s in plan["steps"] if s["action"] == "Salt" and s["id"] == kind)
            sun, moon = grains("Sun Salt"), grains("Moon Salt")
            assert sun + moon == r["salt"]
            passed, tests = map(sum, zip(*plan["checks"].values()))
            matches.append([stage, number, info["slot"], bases[base], "+".join(goals), r["count"], sun, moon,
                r["salt"], r["lower"], "是" if r["optimal"] else "否", "通过" if r["full"] else "仅原操作",
                len(plan["steps"]), f'{r["hp"]:.3%}', f'{plan["minHealth"]:.3%}' if r["full"] else "",
                passed, tests, r["id"]])
    def display(r):
        return f'{bases[r["map"]]} · {r["count"]} 份 · {r["salt"]} 粒' + (" ✓" if r["optimal"] else "")
    content.extend(["✓ 表示该份数已达理论下界。最后一列按基底列出所有达界份数，括号内是盐量，星号表示该份数有通过稳健检验的达界解。", ""])
    for stage, definition in data["stages"].items():
        content.extend([f"## {stage}", "",
            "| 槽位 | 药效与等级 | 最低实耗 | 稳健备选 | 达界份数（盐量） |",
            "| --- | --- | --- | --- | --- |"])
        for i, (slot, targets) in enumerate(definition["slots"].items(), 1):
            number = f"{i:02d}"
            variants = slots.pop((stage, number))
            assert all(v["slot"] == slot and sorted(v["targets"]) == sorted(targets) for v, _ in variants)
            rows = sorted((r for _, plans in variants for r in plans),
                          key=lambda r: (r["salt"], not r["full"], r["count"], r["map"]))
            safe = next(r for r in rows if r["full"])
            proof = "、".join(f'{bases[r["map"]]}{r["count"]}（{r["salt"]}）' + ("＊" if r["full"] else "")
                             for r in sorted(rows, key=lambda r: (r["map"],r["count"])) if r["optimal"])
            goal = " + ".join(s.replace(":", " ") for s in targets)
            content.append(f'| {number} {slot} | {goal} | {display(rows[0])} | {display(safe)} | {proof or "—"} |')
        content.append("")
    assert not slots
    dest.mkdir(parents=True, exist_ok=True)
    (dest / "Alchemy.md").write_bytes("\n".join(content).encode("utf-8"))
    with (dest / "Alchemy.csv").open("w", encoding="utf-8-sig", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(columns)
        writer.writerows(matches)
    print(f'{len(data["cases"])} map cases, {len(matches)} indexed route references')


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    for arg in ("folder", "manifest", "audit", "dest"):
        ap.add_argument(arg, type=Path)
    index(**vars(ap.parse_args()))
