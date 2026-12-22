"""Post-run scoring only. Reads the sheet's numeric columns, never its plotter links."""
import argparse
import csv
import hashlib
import json
from pathlib import Path

TOME = "https://docs.google.com/spreadsheets/d/1NnccFzDo-gujhCQ3KH7p7-2bpqcTf7hiwmb-QsPuhYI/edit#gid=595197043"
BASES = {"Wa": "Water", "W": "Water", "O": "Oil", "Wi": "Wine"}
# Recipe Dump columns T:BY. Do not assume a different sheet has the same layout.
IDS = "Windbloom Featherbloom FoggyParasol Fluffbloom Whirlweed PhantomSkirt CloudCrystal WitchMushroom ThunderThistle DreamBeet ShadowChanterelle Spellbloom Mageberry ArcaneCrystal Waterbloom Icefruit Tangleweed Coldleaf KrakenMushroom Watercap FrostSapphire Lifeleaf Goodberry DruidsRosemary MossShroom HealersHeather EvergreenFern LifeCrystal Terraria DryadsSaddle Poopshroom Weirdshroom Goldthorn Mudshroom EarthPyrite StinkMushroom GoblinMushroom Marshroom HairyBanana Thornstick GraveTruffle PlagueStibnite Firebell SulphurShelf Lavaroot Flameweed MagmaMorel DragonPepper FireCitrine MadMushroom Bloodthorn TerrorBud GraspingRoot Boombloom LustMushroom BloodRuby RainbowCap FableBismuth".split()
ROTATION = {"Sun Salt": 0.18, "Moon Salt": 0.23}


def benchmarks(sheet, prices, tier):
    by_key = {}
    skipped = []
    with sheet.open(encoding="utf-8-sig", newline="") as handle:
        for n, row in enumerate(csv.reader(handle), 1):
            if row[1] != str(tier) or row[2] not in BASES:
                continue
            name = row[0].strip().rstrip("'").replace(" ", "")
            name = {"Stentch": "Stench", "Rejuvination": "Rejuvenation"}.get(name, name)
            try:
                counts = [int(x or 0) for x in row[19:77]]
                void, moon, sun, life, other = (int(x or 0) for x in row[77:82])
                if void or life or other:
                    skipped.append((n, "different salts"))
                    continue
                ingredients = sum(p * prices[k] for p, k in zip(counts, IDS))
                value = 4 * ingredients + moon * ROTATION["Moon Salt"] + sun * ROTATION["Sun Salt"]
                if abs(value - float(row[17])) > 0.011 or sum(counts) <= 0:
                    skipped.append((n, "price mismatch"))
                    continue
                by_key.setdefault((BASES[row[2]], name), []).append(dict(
                    row=n, cost=round(ingredients + .1 * (moon + sun), 3), tome=round(value, 3),
                    count=sum(counts), grains=moon + sun))
            except (IndexError, ValueError):
                skipped.append((n, "invalid row"))
    if len(by_key) < 10:
        raise ValueError("check Recipe Dump revision, numeric fields and column order")
    return by_key, skipped


def metrics(plan):
    salt = [s for s in plan["steps"] if s["action"] == "Salt"]
    tome = (plan["cost"] - .1 * plan["salt"]) * 4 + sum(ROTATION[s["id"]] * s["Amount"] for s in salt)
    return dict(cost=round(plan["cost"], 3), tome=round(tome, 3), count=plan["count"], grains=plan["salt"])


def score(run, maps, sheet):
    meta = json.loads((run / "run.json").read_text())
    args = meta["arguments"]
    if args["stock"] != "full" or args["no_vortex"]:
        raise ValueError("this comparison requires all materials, salts and vortices")
    raw = (maps / "common.json").read_bytes()
    if meta["hashes"]["common.json"] != hashlib.sha256(raw).hexdigest():
        raise ValueError("price data changed since this run")
    db = json.loads(raw)
    prices = {i["id"]: round(i["price"], 1) for i in db["ingredients"]}
    assert set(IDS) == prices.keys() and all(round(s["price"], 2) == .1 for s in db["salts"])
    refs, skipped = benchmarks(sheet, prices, args["tier"])
    cases = []
    for m, effect in meta["cases"]:
        path = run / f"{m}-{effect}.json"
        r = json.loads(path.read_text(encoding="utf8")) if path.exists() else dict(status="pending")
        valid = [p for p in r.get("plans", []) if p["robust"] and p["Success"] and p["Tier"] == args["tier"]]
        state = "overtime" if r.get("overrun") else "pass" if valid else "fragile" if r.get("plans") else r["status"]
        row = dict(map=m, effect=effect, status=state, seconds=r.get("elapsed"))
        primary = bool(valid and r["plans"][0] in valid and state == "pass")
        row.update(primary=primary, evaluated=len(r.get("plans", [])), validated=len(valid),
                   cpu_seconds=r.get("cpu"), peak_bytes=r.get("peak"), first=r.get("FirstGoalSeconds"),
                   primary_errors=r["plans"][0].get("errors") if r.get("plans") and not primary else None)
        ours = [metrics(p) for p in valid] if state == "pass" else []
        human = refs.get((m, effect), [])
        row["references"] = len(human)
        for key in ("cost", "count", "tome"):
            if human:
                ref = min(human, key=lambda p: p[key])
                row["ref_" + key] = ref[key]
                row[key + "_row"] = ref["row"]
            if ours:
                row[key] = min(p[key] for p in ours)
            if ours and human:
                row[key + "_gap"] = round(row[key] - row["ref_" + key], 3)
        if ours and human:
            row["strict_cost_win"] = row["cost_gap"] < 0
            row["strict_count_win"] = row["count_gap"] < 0
            row["primary_cost_met"] = primary and ours[0]["cost"] <= row["ref_cost"]
            row["both"] = row["cost_gap"] <= 0 and row["count_gap"] <= 0
            row["one_plan"] = any(p["cost"] <= row["ref_cost"] and p["count"] <= row["ref_count"] for p in ours)
        for key in ("cost", "count", "tome"):
            if ours:
                row[key + "_plan"] = next(i for i, plan in enumerate(r["plans"])
                    if plan in valid and metrics(plan)[key] == row[key])
        cases.append(row)
    return dict(source=TOME, run=meta, sha256=hashlib.sha256(sheet.read_bytes()).hexdigest(),
                skipped=skipped, cases=cases)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("run", type=Path)
    parser.add_argument("maps", type=Path)
    parser.add_argument("sheet", type=Path)
    args = parser.parse_args()
    table = score(args.run, args.maps, args.sheet)
    (args.run / "scores.json").write_text(json.dumps(table, indent=2))
    for m in dict.fromkeys(BASES.values()):
        subset = [r for r in table["cases"] if r["map"] == m]
        if subset:
            print(m, len(subset), "robust", sum(r["status"] == "pass" for r in subset),
                  "primary", sum(r["primary"] for r in subset),
                  "reference", sum(r["references"] > 0 for r in subset),
                  "cost/count/tome", *(sum(r.get(k+"_gap", 1) <= 0 for r in subset) for k in ("cost", "count", "tome")),
                  "both", sum(r.get("both", False) for r in subset),
                  "one", sum(r.get("one_plan", False) for r in subset))
