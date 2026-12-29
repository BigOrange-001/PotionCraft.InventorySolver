"""Build a per-slot comparison and recipe index from locally verified batch outputs."""
import argparse
from collections import Counter
import csv
import json
from pathlib import Path


def summarize(base, bucket):
    spec = json.loads((base / "manifest.json").read_bytes())
    cases = {k: v for k, v in spec["cases"].items() if len(v["targets"]) > 1}
    quantities = sorted({1, 2} | {int(p.name) for p in (base / bucket).iterdir() if p.is_dir() and p.name.isdigit()})
    by_slot = {}
    rows, all_plans = [], []
    for case, task in cases.items():
        key = case.rsplit("-", 1)[0]
        slot = by_slot.setdefault(key, {"slot": task["slot"], "targets": task["targets"], "maps": [], "plans": []})
        slot["maps"].append(task["map"])
        row = dict(case=case, targets=" + ".join(task["targets"]))
        rows.append(row)
        for n in quantities:
            rel = Path(str(n), case + ".json")
            if n <= 2:
                baseline = base / "before" / rel
                row[f"baseline_{n}"] = ""
                if baseline.exists():
                    before = json.loads(baseline.read_bytes())
                    row[f"baseline_{n}"] = before["salt"] if before["salt"] is not None else "-"
            path = base / bucket / rel
            if not path.exists():
                row[f"grains_{n}"] = ""
                continue
            report = json.loads(path.read_bytes())
            assert report["id"] == case and report["map"] == task["map"] and report["targets"] == task["targets"]
            row[f"grains_{n}"] = report["salt"] if report["salt"] is not None else "-"
            if report["salt"] is None:
                continue
            plan = report["plans"][0]
            steps = plan["steps"]
            assert plan["Success"] and plan["count"] == n
            assert not report.get("safeOnly", False) or plan["robust"]
            salts = Counter()
            actual = Counter()
            for step in steps:
                if step["action"] == "Salt":
                    assert step["id"] in ("Sun Salt", "Moon Salt")
                    salts[step["id"]] += step["Amount"]
                elif step["action"] == "Ingredient":
                    assert step["id"] == "PhantomSkirt"
                elif step["action"] == "Collect":
                    actual[step["id"].removeprefix("effect:")] += step["Amount"]
            assert sorted(f"{k}:{v}" for k, v in actual.items()) == sorted(task["targets"])
            assert sum(salts.values()) == report["salt"]
            assert sum(s["action"] == "Ingredient" for s in steps) == n
            checks = sum(k[1] for k in plan["checks"].values())
            resets = [i+1 for i,s in enumerate(steps) if s["action"]=="Pour" and abs(s["x"])+abs(s["y"])<.0001]
            entry = dict(case=case, n=n, map=task["map"], salt=report["salt"], sun=salts["Sun Salt"],
                         moon=salts["Moon Salt"], steps=len(steps), health=plan["minHealth"],
                         nominalMinimum=report.get("nominalMinimum"), robust=plan["robust"],
                         checks=checks, resets=resets, source=report["source"], path=rel.as_posix())
            slot["plans"].append(entry)
            all_plans.append(entry)
    missing = []
    for key, slot in by_slot.items():
        if not slot["plans"]:
            missing.append(key)
        slot["plans"].sort(key=lambda s: (s["n"], s["salt"]))
    summary = dict(test_cases=len(rows), slots=len(by_slot), solved_slots=len(by_slot)-len(missing), missing=missing,
                   solved_cases=len(set(p["case"] for p in all_plans)), plans=len(all_plans),
                   passed_by_count=dict(Counter(p["n"] for p in all_plans)),
                   largest_step_count=max((p["steps"] for p in all_plans), default=0), robust=sum(p["robust"] for p in all_plans),
                   checks=sum(p["checks"] for p in all_plans))
    (base / (bucket+".json")).write_text(json.dumps(dict(summary=summary, slots=by_slot), indent=2), encoding="utf-8")
    with (base / (bucket+".csv")).open("w", newline="", encoding="utf-8-sig") as f:
        out=csv.DictWriter(f,fieldnames=rows[0].keys())
        out.writeheader()
        out.writerows(rows)
    print(bucket, summary)


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("base", type=Path)
    p.add_argument("buckets", nargs="+")
    a=p.parse_args()
    for bucket in a.buckets:
        summarize(a.base,bucket)
