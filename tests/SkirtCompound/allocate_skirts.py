"""Allocate an integer supply of skirts across the slots in an audited Alchemy.csv."""
import argparse
import csv
from collections import defaultdict
from pathlib import Path


def allocate(groups, eligible):
    # For a fixed prefix, any no-more-expensive plan using fewer skirts
    # leaves all the same suffixes available. Keep the chosen routes so
    # each total can be reconstructed without creating a synthetic recipe.
    frontier = {0: (0, 0, 0, ())}
    for name, group in groups.items():
        options = {}
        for row in filter(eligible, group):
            n = int(row["幻影裙"])
            score = (int(row["总盐"]), int(row["稳健检验"] != "通过"), int(row["步数"]))
            if n not in options or score < options[n][0]:
                options[n] = score, row
        if not options:
            raise ValueError(f"No eligible plan for {name}")
        combined = {}
        for used, (salt, risky, steps, chosen) in frontier.items():
            for n, ((g, r, s), row) in options.items():
                price = (salt + g, risky + r, steps + s)
                if used+n not in combined or price < combined[used+n][:3]:
                    combined[used+n] = (*price, chosen+(row,))
        frontier = {}
        best = None
        for used in sorted(combined):
            row = combined[used]
            # At equal salt and reliability, spend fewer skirts before
            # comparing operation counts at identical quantities.
            if best is None or row[:2] < best:
                best = row[:2]
                frontier[used] = row
    return frontier


def build(source, dest, limits):
    groups = defaultdict(list)
    with source.open(encoding="utf-8-sig", newline="") as stream:
        for row in csv.DictReader(stream):
            groups[row["阶段"], row["槽号"]].append(row)
    if not groups:
        raise ValueError("Empty slot index")
    dest.mkdir(parents=True, exist_ok=True)
    with (dest/"Budget.csv").open("w", encoding="utf-8-sig", newline="") as f, \
         (dest/"Budget-Choices.csv").open("w", encoding="utf-8-sig", newline="") as g:
        totals, picks = csv.writer(f), csv.writer(g)
        totals.writerow(["筛选", "总份数上限", "药水槽", "幻影裙实耗", "日盐", "月盐", "合计盐耗", "常规稳健槽数", "操作步数"])
        columns = ["阶段", "槽号", "容器", "基底", "药效等级", "幻影裙", "日盐", "月盐", "总盐",
                   "稳健检验", "原操作最低生命", "留足余量", "库中标识"]
        picks.writerow(["筛选", "总份数上限", *columns])
        for label, test in (
            ("原始最低", lambda r: True),
            ("留余量", lambda r: r["留足余量"]=="是" and r["同份数优先"]=="是"),
            ("常规稳健", lambda r: r["稳健检验"]=="通过"),
        ):
            curve = allocate(groups, test)
            for cap in sorted(set(limits)):
                choices = [n for n in curve if n <= cap]
                if not choices:
                    totals.writerow([label, cap, len(groups), "当前库内无解", "", "", "", "", ""])
                    continue
                used = max(choices)
                salt, risky, steps, routes = curve[used]
                sun, moon = (sum(int(row[name]) for row in routes) for name in ("日盐", "月盐"))
                if used != sum(int(row["幻影裙"]) for row in routes) or salt != sun + moon:
                    raise ValueError("Incorrect totals")
                if [(r["阶段"], r["槽号"]) for r in routes] != list(groups):
                    raise ValueError("Missing or repeated slots")
                totals.writerow([label, cap, len(routes), used, sun, moon, salt, len(routes)-risky, steps])
                picks.writerows([label, cap, *(r[c] for c in columns)] for r in routes)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("dest", type=Path)
    parser.add_argument("limits", type=int, nargs="+")
    args = parser.parse_args()
    build(args.source, args.dest, args.limits)
