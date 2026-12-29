"""Select strict improvements over a frozen, replayed exact-count library."""
import argparse
from collections import Counter
import csv
import json
from pathlib import Path


def read(file):
    return json.loads(file.read_bytes())


def reference(directory, verified):
    records = {}
    for path in directory.glob("*.tsv"):
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            key, tag, goals, _ = line.split("\t")
            if "," not in goals:
                continue
            assert tag in ("nominal", "full")
            assert (path.stem, key) not in records
            records[path.stem, key] = tag == "full"
    found = {}
    limit = {"best": {}, "nominal": {}}
    for path in verified.glob("*.json"):
        raw = read(path)
        if len(raw["goals"]) <= 1:
            continue
        key = raw["map"], raw["id"]
        assert key not in found and raw["plan"]["Success"]
        assert raw["full"] == bool(raw["robust"] and raw["safety"])
        assert raw["id"] == f"{raw['count']}/" + "+".join(sorted(raw["goals"])) + f"/{raw['salt']}"
        found[key] = raw["full"]
        group = raw["map"], tuple(sorted(raw["goals"])), int(raw["count"])
        for mode, values in limit.items():
            if mode == "nominal" or raw["full"]:
                values[group] = min(values.get(group, float("inf")), raw["salt"])
    if not found or records != found:
        raise ValueError("frozen TSV differs from verified compound recipes")
    return limit


def run(a):
    limits = reference(a.library, a.verified)
    cases = read(a.base / "manifest.json")["cases"]
    delta = a.base / a.output
    delta.mkdir(exist_ok=True)
    for mode, source in (("best", a.best), ("nominal", a.nominal)):
        rows = []
        for file in (a.base / source).glob("*/*.json"):
            j = read(file)
            if j["salt"] is None:
                continue
            n, key, plan = int(file.parent.name), file.stem, j["plans"][0]
            c = cases[key]
            assert j["safeOnly"] == (mode == "best")
            assert (n, key, c["map"], c["targets"]) == (j["n"], j["id"], j["map"], j["targets"])
            assert plan["count"] == n and plan["Success"] and j["salt"] == plan["salt"]
            assert mode != "best" or plan["robust"]
            assert plan["checks"]["combined"][1] == 64
            used = Counter()
            got = Counter()
            for step in plan["steps"]:
                act = step["action"]
                if act == "Ingredient":
                    assert step["id"] == "PhantomSkirt"
                    used[step["id"]] += 1
                if act == "Salt":
                    assert step["id"] in ("Moon Salt", "Sun Salt") and step["Amount"] > 0
                    used[step["id"]] += step["Amount"]
                if act == "Collect":
                    got[step["id"].removeprefix("effect:")] += step["Amount"]
            assert sorted(f"{name}:{amt}" for name, amt in got.items()) == sorted(c["targets"])
            assert used["PhantomSkirt"] == n and used["Moon Salt"] + used["Sun Salt"] == plan["salt"]
            group = c["map"], tuple(sorted(j["targets"])), n
            old = limits[mode].get(group)
            if old is not None and old <= plan["salt"]:
                continue
            out = delta / mode / str(n) / file.name
            out.parent.mkdir(exist_ok=True, parents=True)
            out.write_bytes(file.read_bytes())
            rows.append(dict(n=n, case=key, goals="+".join(sorted(j["targets"])), before=old,
                             salt=plan["salt"], sun=used["Sun Salt"], moon=used["Moon Salt"],
                             saved=None if old is None else old - plan["salt"], steps=len(plan["steps"]),
                             hp=j["nominalMinimum"], stress=plan["robust"], batch=j["source"]))
        if not rows:
            continue
        with (delta / (mode+".csv")).open("w", newline="", encoding="utf-8-sig") as f:
            out = csv.DictWriter(f, fieldnames=list(rows[0]))
            out.writeheader()
            out.writerows(sorted(rows, key=lambda x: (x["n"], x["case"])))
        print(mode, len(rows), "by quantity", Counter(r["n"] for r in rows),
              "new", [(r["case"], r["n"]) for r in rows if r["before"] is None],
              "saved", sum(r["saved"] or 0 for r in rows))


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("base", type=Path)
    p.add_argument("library", type=Path)
    p.add_argument("verified", type=Path)
    p.add_argument("best")
    p.add_argument("nominal")
    p.add_argument("output")
    run(p.parse_args())
