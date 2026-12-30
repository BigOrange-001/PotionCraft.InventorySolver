"""Build a slot index only from the just-audited, embedded recipes."""
from collections import defaultdict
from pathlib import Path
import argparse
import csv
import json


def load_library(folder, audit):
    source = {}
    first = {}
    minimum = {}
    for base in ("Water", "Oil", "Wine"):
        for line in (folder / (base + ".tsv")).read_text(encoding="utf-8").splitlines():
            key, tag, goals, _ = line.split("\t")
            assert (base, key) not in source
            source[base, key] = (tag, goals.split(","))
            group, grains = key.rsplit("/", 1)
            first.setdefault((base, group), key)
            minimum[base, group] = min(minimum.get((base, group), int(grains)), int(grains))
    for path in audit.glob("*.json"):
        d = json.loads(path.read_bytes())
        tag, targets = source.pop((d["map"], d["id"]))
        plan = d["plan"]
        assert d["goals"] == targets and d["full"] == (tag == "full")
        assert plan["Success"] and plan["salt"] == d["salt"] >= d["lower"]
        assert d["optimal"] == (d["salt"] == d["lower"])
        assert plan["count"] == d["count"]
        assert d["id"].split("/")[0] == str(d["count"]) and d["id"].rsplit("/", 1)[1] == str(d["salt"])
        assert [s["id"] for s in plan["steps"] if s["action"] == "Ingredient"] == ["PhantomSkirt"] * d["count"]
        assert all(s["id"] in {"Sun Salt", "Moon Salt"} for s in plan["steps"] if s["action"] == "Salt")
        assert sorted(s["id"].removeprefix("effect:") + ":" + str(s["Amount"])
                      for s in plan["steps"] if s["action"] == "Collect") == sorted(targets)
        group = d["map"], d["id"].rsplit("/", 1)[0]
        d["recommended"] = first[group] == d["id"]
        if d["recommended"] and d["salt"] > minimum[group]:
            assert d["salt"] <= minimum[group] + 2 and plan["margin"]
        assert abs(d["hp"] - plan["nominalHealth"]) < 1e-6
        assert plan["margin"] == (d["hp"] >= .005 and plan["contactGap"] >= .005 and plan["powerGap"] >= .001)
        if d["full"]:
            assert d["safety"] and d["robust"] and plan["robust"]
            assert all(a == b for a, b in plan["checks"].values())
        yield d
    if source:
        raise ValueError(f"Missing audit results for {len(source)} routes")


def index(folder, manifest, audit, dest, floors=None):
    data = json.loads(manifest.read_bytes())
    groups = defaultdict(list)
    for route in load_library(folder, audit):
        groups[route["map"], tuple(sorted(route["goals"]))].append(route)
    bounds = {}
    if floors is not None:
        # The relaxed bound for one quota does not apply to another quota.
        # A slot-wide certificate must include even quotas without a witness.
        for row in json.loads(floors.read_bytes()):
            key = row["map"], tuple(sorted(row["goals"])), row["count"]
            if key in bounds:
                raise ValueError(f"Duplicate bound for {key}")
            bounds[key] = row
        required = {(m, tuple(sorted(info["targets"])), count)
                    for info in data["cases"].values() for m in [info["map"]] for count in range(1, 65)}
        if set(bounds) != required:
            raise ValueError("A slot-wide comparison requires all 64 quotas of every allowed map")
        for (base, goals), routes in groups.items():
            for route in routes:
                row = bounds[base, goals, route["count"]]
                if row["insufficient"] or row["lower"] != route["lower"]:
                    raise ValueError(f"Checked route contradicts the independent bound for {route['id']}")
    bases = {"Water": "水", "Oil": "油", "Wine": "酒"}
    matches = []
    summary = [["阶段", "槽号", "容器", "药效等级", "最低基底", "最低份数", "原始最低盐量", "原始达界",
                "推荐基底", "推荐份数", "推荐日盐", "推荐月盐", "推荐盐量", "多用粒数", "推荐下界", "推荐达界",
                "最低生命", "收效强度余量", "接触半径余量", "留足余量", "推荐通过稳健检验",
                "稳健基底", "稳健份数", "稳健盐量", "稳健达界", "稳健最低生命", "稳健扰动最低生命",
                "原始最低编号", "推荐编号", "稳健编号"]]
    totals = []
    certified = [0, 0, 0]
    if bounds:
        summary[0].extend(["全基底与份数下界", "原始最低差额", "推荐差额", "稳健差额"])
    columns = ["阶段", "槽号", "容器", "基底", "药效等级", "幻影裙", "日盐", "月盐", "总盐",
               "理论下界", "达到下界", "稳健检验", "步数", "原操作最低生命", "扰动最低生命", "通过次数", "检查次数", "库中标识",
               "同份数优先", "留足余量", "最小收效强度余量", "最小接触半径余量"]
    content = ["# 炼金石与盐的药剂索引", "",
        "在空锅开启幻影裙模式，按表选择基底、效果与整锅份数。开启「仅安全路线」优先尝试稳健解。编号与炼金机清单一致，同一药剂可用于不同槽位。",
        "",
        "每项依次写基底、幻影裙份数和日月盐总粒数。表中列出已收录的最低用盐方案，盐量相同优先稳健、份数较少的路线。理论最低只针对同一基底、药效和份数。未达界的最低实耗仍可能降低。零盐达到盐耗下界，未证明份数最少。",
        "",
        "同一基底和份数下，极限版最多多用两粒盐来留余量。原操作最低生命至少 0.5%，每次收效与错级门槛的强度差至少 0.001，与脱离药效区的距离至少 0.005。未留足时标 △。", "",
        "稳健表示通过本地地图完整回放、操作误差筛选和独立压力检查。游戏实耗以收效后的读数为准。各列可能使用不同基底或不同份数。", ""]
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
                passed, tests, r["id"], "是" if r["recommended"] else "否", "是" if plan["margin"] else "否",
                f'{plan["powerGap"]:.8f}', f'{plan["contactGap"]:.8f}'])
    def display(r):
        return f'{bases[r["map"]]} · {r["count"]} 份 · {r["salt"]} 粒' + (" ✓" if r["optimal"] else "")
    content.extend(["✓ 表示该份数已达理论下界。最后一列按基底列出所有达界份数，括号内是盐量，星号表示该份数有通过稳健检验的达界解。", ""])
    def amounts(r, kind):
        return sum(s["Amount"] for s in r["plan"]["steps"] if s["action"] == "Salt" and s["id"] == kind)

    def yn(value):
        return "是" if value else "否"

    for stage, definition in data["stages"].items():
        stats = [0] * 7
        content.extend([f"## {stage}", "",
            "| 槽位 | 药效与等级 | 原始最低 | 极限推荐 | 稳健备选 | 达界份数（盐量） |",
            "| --- | --- | --- | --- | --- | --- |"])
        for i, (slot, targets) in enumerate(definition["slots"].items(), 1):
            number = f"{i:02d}"
            variants = slots.pop((stage, number))
            assert all(v["slot"] == slot and sorted(v["targets"]) == sorted(targets) for v, _ in variants)
            rows = sorted((r for _, plans in variants for r in plans),
                          key=lambda r: (r["salt"], not r["full"], r["count"], r["map"]))
            safe = next(r for r in rows if r["full"])
            eligible = [r for r in rows if r["recommended"] and r["salt"] <= rows[0]["salt"]+2]
            recommended = next((r for r in eligible if r["plan"]["margin"]), eligible[0])
            label = display(recommended) + ("" if recommended["plan"]["margin"] else " △")
            raw, rec, plan = rows[0], recommended, recommended["plan"]
            if bounds:
                limit = min(b["lower"] for info, _ in variants for count in range(1, 65)
                            for b in [bounds[info["map"], tuple(sorted(targets)), count]] if not b["insufficient"])
                gaps = [v["salt"] - limit for v in (raw, rec, safe)]
                if min(gaps) < 0:
                    raise ValueError(f"Invalid bound for {stage} {number}")
                certified = [a + int(b == 0) for a, b in zip(certified, gaps)]
            summary.append([stage, number, slot, "+".join(sorted(targets)),
                bases[raw["map"]], raw["count"], raw["salt"], yn(raw["optimal"]),
                bases[rec["map"]], rec["count"], amounts(rec,"Sun Salt"), amounts(rec,"Moon Salt"),
                rec["salt"], rec["salt"]-raw["salt"], rec["lower"], yn(rec["optimal"]), f'{rec["hp"]:.4%}',
                f'{plan["powerGap"]:.8f}', f'{plan["contactGap"]:.8f}', yn(plan["margin"]), yn(rec["full"]),
                bases[safe["map"]], safe["count"], safe["salt"], yn(safe["optimal"]),
                f'{safe["hp"]:.4%}', f'{safe["plan"]["minHealth"]:.4%}', raw["id"], rec["id"], safe["id"]])
            if bounds:
                summary[-1].extend([limit, *gaps])
            for j, value in enumerate([1, raw["salt"], rec["salt"], safe["salt"], raw["salt"]==0,
                                        raw["optimal"], plan["margin"]]):
                stats[j] += value
            proof = "、".join(f'{bases[r["map"]]}{r["count"]}（{r["salt"]}）' + ("＊" if r["full"] else "")
                             for r in sorted(rows, key=lambda r: (r["map"],r["count"])) if r["optimal"])
            goal = " + ".join(s.replace(":", " ") for s in targets)
            content.append(f'| {number} {slot} | {goal} | {display(rows[0])} | {label} | {display(safe)} | {proof or "—"} |')
        content.append("")
        totals.append((stage, stats))
    assert not slots
    overview = ["## 按槽汇总", "",
        "每个药水槽只算一锅，每列独立选用允许的基底和份数。下表只加总日盐与月盐粒数。上游原料、幻影裙数量和炼金机炉料另计。", "",
        "| 阶段 | 槽数 | 原始最低盐量 | 极限推荐盐量 | 稳健盐量 | 零盐槽数 | 最低解达界 | 推荐留足余量 |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
    totals.append(("合计", list(map(sum, zip(*(row for _, row in totals))))))
    overview.extend("| " + name + " | " + " | ".join(map(str, values)) + " |" for name, values in totals)
    if bounds:
        overview.extend(["", "## 跨份数核对", "",
            f"对每槽允许的基底逐一计算 1 到 64 份的下界，连没有找到配方的份数也包括在内。共核对 {len(bounds):,} 组。"
            f"取各槽所有可能组合的下界最小值，原始记录有 {certified[0]} 槽达到这个下界，极限推荐 {certified[1]} 槽，稳健备选 {certified[2]} 槽。"
            "几何下界可以很松，差额只表示最多还有多少盐可省。"])
    start = next(i for i, line in enumerate(content) if line.startswith("## "))
    content[start:start] = overview + [""]
    dest.mkdir(parents=True, exist_ok=True)
    (dest / "Alchemy.md").write_bytes("\n".join(content).encode("utf-8"))
    with (dest / "Alchemy.csv").open("w", encoding="utf-8-sig", newline="") as stream:
        writer = csv.writer(stream)
        writer.writerow(columns)
        writer.writerows(matches)
    with (dest / "Alchemy-Slots.csv").open("w", encoding="utf-8-sig", newline="") as stream:
        csv.writer(stream).writerows(summary)
    print(f'{len(data["cases"])} map cases, {len(matches)} indexed route references')


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    for arg in ("folder", "manifest", "audit", "dest"):
        ap.add_argument(arg, type=Path)
    ap.add_argument("--floors", type=Path)
    index(**vars(ap.parse_args()))
