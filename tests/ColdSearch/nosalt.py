"""Evaluate an already finished run. Only scalar counts, no ingredients or actions."""
from pathlib import Path
import argparse
import json


def compare(run):
    meta = json.loads((run / "run.json").read_text(encoding="utf8"))
    args = meta["arguments"]
    if args["stock"] != "nosalt" or args["tier"] != 3 or args["no_vortex"]:
        raise ValueError("requires the 58 ingredient no-salt inventory, tier III and vortexes")
    for base, effect in meta["cases"]:
        file = run / f"{base}-{effect}.json"
        result = json.loads(file.read_text(encoding="utf8")) if file.exists() else {"status": "pending"}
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
        yield base, effect, best, status


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("run", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    rows = list(compare(args.run))
    solved = sum(n is not None for _, _, n, _ in rows)
    lines = [
        "# 无盐 III 级件数", "",
        f"共 {len(rows)} 题，{solved} 题通过复核。每题统计单瓶最低用料件数。", "",
        "| 基底 | 药效 | 件数 | 状态 |", "|---|---|---:|---|",
    ]
    for base, effect, n, status in rows:
        lines.append(f"| {base} | {effect} | {n or '—'} | {status} |")
    args.output.write_text("\n".join(lines) + "\n", encoding="utf8")
    print(lines[2])


if __name__ == "__main__":
    main()
