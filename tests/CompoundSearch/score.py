"""Choose the cheapest verified base per vessel. Do not pass these files to a search."""
import argparse
from collections import Counter
import json
from pathlib import Path


def read(path):
    return json.loads(path.read_bytes())


def main():
    p = argparse.ArgumentParser()
    p.add_argument("out", type=Path)
    p.add_argument("runs", nargs="+", type=Path)
    scope = p.add_mutually_exclusive_group()
    scope.add_argument("--all", action="store_true", help="include all precursors to the stone")
    scope.add_argument("--compound", action="store_true", help="only multi-effect vessels across the chain")
    args = p.parse_args()
    chosen = {}
    spec = read(args.runs[0] / "manifest.json")
    stages = spec["stages"]
    if not args.all and not args.compound:
        stages = {"PhilosophersSalt": stages["PhilosophersSalt"]}
    for directory in args.runs:
        meta = read(directory / "manifest.json")
        if any(meta[k] != spec[k] for k in ("pack", "stages", "grains", "maps")):
            raise ValueError("different game inputs")
        for key, case in meta["cases"].items():
            stage, number, base = key.split("-")
            if stage not in stages:
                continue
            path = directory / (key + ".json")
            if not path.exists():
                continue
            d = read(path)
            slot = list(stages[stage])[int(number)-1]
            targets = stages[stage][slot]
            if (case["slot"] != slot or d["targets"] != targets or d["map"] != base or
                    d["stock"] != "full" or d["samples"] < 32 or d["seconds"] != meta["seconds"]):
                raise ValueError(key)
            if d["overrun"] or d["elapsed"] > min(300, d["seconds"]):
                continue
            for plan in d["plans"]:
                if not plan["robust"]:
                    continue
                got = [s["id"][7:] + ":" + str(s["Amount"] if len(targets) > 1 else plan["Tier"])
                       for s in plan["steps"] if s["action"] == "Collect" and s["id"].startswith("effect:")]
                if sorted(got) != sorted(targets):
                    raise ValueError("wrong effects " + key)
                ix = (stage, slot)
                if ix not in chosen or plan["cost"] < chosen[ix][0]["cost"]:
                    chosen[ix] = (plan, path, key, base, d)
    args.out.mkdir(parents=True, exist_ok=False)
    audit = dict(hashes={k + ".json": v for k, v in spec["maps"].items()},
                 arguments=dict(stock="full", tier=1, no_vortex=False, mode="CostFirst"), cases=[])
    summary = dict(grains=spec["grains"], vessels={}, missing=[], stages={})
    materials = Counter()
    actions = Counter()
    crystals = 0
    for stage, slots in stages.items():
        costs = []
        expected = 0
        for i, (slot, targets) in enumerate(slots.items(), 1):
            if args.compound and len(targets) < 2:
                continue
            expected += 1
            if (stage, slot) not in chosen:
                summary["missing"].append(f"{stage}-{i:02d}")
                continue
            plan, path, key, base, data = chosen[stage, slot]
            effect, grade = targets[0].split(":")
            audit["cases"].append([base, effect, int(grade), targets if len(targets)>1 else None, key])
            result = dict(data, tier=int(grade), effect=effect, vortex=True, plans=[plan], firstPlan=None)
            (args.out / (key + ".json")).write_text(json.dumps(result), encoding="utf-8")
            for s in plan["steps"]:
                actions[s["action"]] += 1
                if s["action"] == "Ingredient" and s["IsTeleportation"]:
                    crystals += 1
                if s["action"] in ("Ingredient", "Salt"):
                    materials[s["id"]] += s["Amount"] if s["action"] == "Salt" else 1
            costs.append(plan["cost"])
            summary["vessels"][key] = dict(slot=slot, targets=targets, cost=plan["cost"], count=plan["count"],
                                           seconds=data["seconds"], source=str(path))
        if expected:
            summary["stages"][stage] = round(sum(costs), 3) if len(costs)==expected else None
    summary["materials"] = materials
    summary["actions"] = actions
    summary["crystals"] = crystals
    if not summary["missing"]:
        total = sum(summary["stages"].values())
        summary["cost"] = round(total, 3)
        if args.all:
            summary["perGrain"] = round(total / spec["grains"], 6)
    (args.out / "run.json").write_text(json.dumps(audit, indent=2), encoding="utf-8")
    (args.out / "score.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print({k:v for k,v in summary.items() if k not in ("vessels","materials")})


if __name__ == "__main__":
    main()
