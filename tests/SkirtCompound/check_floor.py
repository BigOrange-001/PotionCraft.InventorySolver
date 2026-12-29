"""Validate compound lower bounds against full replays and equal-budget cold results."""
import argparse
import csv
import json
from collections import Counter
from pathlib import Path


def read(file):
    return json.loads(file.read_bytes())


def main(base, reference, floor, directories):
    cases = {key: data for key, data in read(base / "manifest.json")["cases"].items()
             if len(data["targets"]) > 1}
    samples = {}
    for folder in (base / floor).iterdir():
        if not folder.name.isdigit():
            continue
        n = int(folder.name)
        for key, case in cases.items():
            f = read(folder / (key + ".json"))
            assert (n, key, case["map"], case["targets"]) == (f["n"], f["id"], f["map"], f["targets"])
            assert 0 <= f["Grains"] == max(f["Angle"], f["Geometry"])
            assert f["Angle"] >= f["GrainsFromAngles"] and f["Geometry"] >= f["GrainsFromTravel"]
            if f["InsufficientArc"]:
                assert f["RequiredArc"] > f["capacity"]
            samples[n, key] = f
    by_key = {}
    for (n, key), f in samples.items():
        by_key[n, f["map"], tuple(sorted(f["targets"]))] = f
    checks = Counter()

    def verify(source, f, price):
        if f["InsufficientArc"] or price < f["Grains"]:
            raise ValueError(f"{source} contradicts lower bound for {f['id']} x {f['n']}, price {price}")
        checks[source] += 1

    for file in reference.glob("*.json"):
        old = read(file)
        if len(old["goals"]) < 2:
            continue
        assert old["plan"]["Success"]
        f = by_key[old["count"], old["map"], tuple(sorted(old["goals"]))]
        verify("prior", f, old["salt"])
    assert checks["prior"] > 0
    rows = []
    for (n, key), f in sorted(samples.items()):
        q = dict(n=n, case=key, goals="+".join(f["targets"]), angle=f["Angle"], geometry=f["Geometry"],
                 lower=f["Grains"], tour=f["GrainsFromTravel"], min_arc=f["RequiredArc"],
                 max_arc=f["capacity"], insufficient=f["InsufficientArc"], bound_ms=f["milliseconds"])
        for name in directories:
            file = base / name / str(n) / (key + ".json")
            if not file.exists():
                if n in (1, 2) and name in ("before", "after"):
                    raise FileNotFoundError(file)
                continue
            j = read(file)
            assert (n, key, f["map"], f["targets"]) == (j["n"], j["id"], j["map"], j["targets"])
            if name == "after":
                assert j["floor"] == f["Grains"]
                assert j["InsufficientArc"] == f["InsufficientArc"]
                caps = j["budgets"]
                assert not caps or caps[0] == f["Grains"] and caps == sorted(set(caps))
                q["caps"] = ",".join(map(str, caps))
            if j["salt"] is None:
                continue
            q[name] = j["salt"]
            for p in j["plans"]:
                if p["Success"]:
                    verify(name, f, p["salt"])
            q[name + "_gap"] = j["salt"] - f["Grains"]
        rows.append(q)
    with (base / "floor-comparison.csv").open("w", encoding="utf-8-sig", newline="") as out:
        writer = csv.DictWriter(out, fieldnames=list(dict.fromkeys(k for row in rows for k in row)))
        writer.writeheader()
        writer.writerows(rows)
    print("replayed plans", dict(checks))
    for n in (1, 2):
        batch = [row for row in rows if row["n"] == n]
        print(n, len(batch), "arc exclusions", sum(row["insufficient"] for row in batch),
              "positive", sum(row["lower"] > 0 and not row["insufficient"] for row in batch))


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("base", type=Path)
    p.add_argument("reference", type=Path)
    p.add_argument("floor")
    p.add_argument("directories", nargs="+")
    a = p.parse_args()
    main(a.base, a.reference, a.floor, a.directories)
