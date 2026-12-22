"""Evaluate an already finished run. Only scalar counts, no ingredients or actions."""
from pathlib import Path
import argparse
import json

SOURCE = "https://steamcommunity.com/app/1210320/discussions/0/687489892274411761/"
# De Hollandse Ezel, posts 2, 3, 4. Tier III, no salt. The smallest
# advertised raw count, before any bulk production or yield multiplier.
COUNTS = {
    "Water": {
        "Healing": 1, "Poison": 1, "Frost": 1, "Strength": 1, "Fire": 2,
        "Explosion": 2, "Mana": 2, "Swiftness": 2, "StoneSkin": 2, "WildGrowth": 2,
        "Dexterity": 2, "Lightning": 2, "Light": 2, "MagicalVision": 2, "Slowness": 2,
        "Charm": 2, "Rage": 3, "Acid": 3, "Libido": 3, "Sleep": 3, "Invisibility": 3,
        "Levitation": 3, "Necromancy": 4,
    },
    "Oil": {
        "Enlargement": 4, "FrostProtection": 3, "Gluing": 3, "LightningProtection": 4,
        "PoisonProtection": 3, "AcidProtection": 4, "Rejuvenation": 5, "FireProtection": 3,
        "Slipperiness": 3, "Shrinking": 5, "AntiMagic": 4, "Stench": 3,
    },
    "Wine": {"Hallucinations": 3, "Luck": 4, "Inspiration": 4, "Fear": 4, "Curse": 3},
}


def compare(run):
    meta = json.loads((run / "run.json").read_text(encoding="utf8"))
    args = meta["arguments"]
    if args["stock"] != "nosalt" or args["tier"] != 3 or args["no_vortex"]:
        raise ValueError("requires the 58 ingredient no-salt inventory, tier III and vortexes")
    for base, effect in meta["cases"]:
        file = run / f"{base}-{effect}.json"
        result = json.loads(file.read_text(encoding="utf8")) if file.exists() else {"status": "pending"}
        expected = COUNTS[base].get(effect)
        if result.get("stock", "nosalt") != "nosalt" or result.get("tier", 3) != 3:
            raise ValueError(file)
        best = None
        status = result["status"]
        if result.get("overrun"):
            status = "overtime"
        elif result.get("plans"):
            valid = [p for p in result["plans"] if p["robust"] and p["Success"] and p["Tier"] == 3]
            if any(p["salt"] or any(s["action"] == "Salt" for s in p["steps"]) for p in valid):
                raise ValueError(file)
            best = min((p["count"] for p in valid), default=None)
            status = "pass" if best else "fragile"
        yield base, effect, expected, best, status


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("run", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    rows = list(compare(args.run))
    eligible = [row for row in rows if row[2]]
    hits = sum(n is not None and n <= ref for _, _, ref, n, _ in eligible)
    wins = sum(n is not None and n < ref for _, _, ref, n, _ in eligible)
    lines = [
        "# 无盐 III 级件数对照", "",
        f"对照 [Steam 玩家记录]({SOURCE}) 的单瓶原料件数，不计批量生产折扣。",
        "仅统计复核通过的方案。表中空项没有同条件数字。玩家数据只用于搜后比较。",
        f"共 {len(rows)} 题，有记录 {len(eligible)} 题，件数不高于玩家 {hits} 题，其中更少 {wins} 题。", "",
        "| 基底 | 药效 | 玩家 | 求解器 | 状态 |", "|---|---|---:|---:|---|",
    ]
    for base, effect, ref, n, status in rows:
        lines.append(f"| {base} | {effect} | {ref or '—'} | {n or '—'} | {status} |")
    args.output.write_text("\n".join(lines) + "\n", encoding="utf8")
    print(lines[4])


if __name__ == "__main__":
    main()
