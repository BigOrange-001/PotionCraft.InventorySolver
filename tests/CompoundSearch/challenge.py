"""Extract the installed machine's demands, never any player routes."""
import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import struct
import subprocess


def machine(game):
    import UnityPy
    pack = next(game.glob("*_Data/StreamingAssets/**/defaultlocalgroup_assets_all_*.bundle"))
    objects = {o.path_id: o for o in UnityPy.load(str(pack)).objects}
    scripts = {i for i, o in objects.items() if o.type.name == "MonoScript" and
               o.read_typetree()["m_ClassName"] == "LegendaryRecipe"}
    recipes = {}
    for o in objects.values():
        if o.type.name == "MonoBehaviour" and struct.unpack_from("<q", o.get_raw_data(), 20)[0] in scripts:
            data = o.read_typetree()
            recipes[data["m_Name"]] = data

    def read(ref):
        if ref["m_FileID"] != 0:
            raise ValueError("unexpected external game object")
        return objects[ref["m_PathID"]].read_typetree()

    stages = {}
    name = "PhilosophersSalt"
    grains = read(recipes[name]["resultItem"])["amountOfSalt"]
    while name:
        if name in stages:
            raise ValueError("cyclic recipe")
        stage = stages[name] = {}
        inputs = []
        for slot, ref in recipes[name].items():
            if not isinstance(ref, dict) or not ref.get("m_PathID") or slot in (
                    "m_Script", "m_GameObject", "hintSpriteAfterBrewing", "resultItem"):
                continue
            data = read(ref)
            if slot.endswith("Furnace"):
                inputs.append(read(data["legendaryRecipe"])["m_Name"])
            else:
                counts = Counter(read(e)["m_Name"] for e in data["effects"])
                stage[slot] = [f"{key}:{tier}" for key, tier in counts.items()]
        if len(inputs) > 1 or not stage:
            raise ValueError("unexpected furnace inputs or empty recipe")
        name = inputs[0] if inputs else None
    return dict(pack=pack.name, grains=grains, stages=stages)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("game", type=Path)
    p.add_argument("maps", type=Path)
    p.add_argument("build", type=Path)
    p.add_argument("out", type=Path)
    p.add_argument("--seconds", type=int, default=20)
    p.add_argument("--samples", type=int, default=32)
    p.add_argument("--workers", type=int, default=16)
    p.add_argument("--jobs", type=int, default=1)
    p.add_argument("--stage", default="PhilosophersSalt", help="stage name, compound or all")
    p.add_argument("--only", nargs="+", help="case IDs from manifest, for isolated retries")
    a = p.parse_args()
    if not (1 <= a.seconds <= 300 and a.jobs > 0 and a.workers > 0 and a.samples >= 32):
        p.error("expected 1-300 seconds, positive jobs and workers, and at least 32 samples")
    spec = machine(a.game)
    maps = {}
    inputs = {}
    for name in ["Water", "Wine", "Oil", "common"]:
        raw = (a.maps / (name + ".json")).read_bytes()
        inputs[name] = hashlib.sha256(raw).hexdigest()
        if name != "common":
            maps[name] = {e["id"] for e in json.loads(raw)["effects"]}
    stages = spec["stages"]
    cases = {}
    for stage in stages if a.stage in ("all", "compound") else [a.stage]:
        for i, (slot, targets) in enumerate(stages[stage].items(), 1):
            if a.stage == "compound" and len(targets) < 2:
                continue
            required = {t.split(":")[0] for t in targets}
            for name, effects in maps.items():
                key = f"{stage}-{i:02d}-{name}"
                if required <= effects and (not a.only or key in a.only):
                    cases[key] = dict(slot=slot, map=name, targets=targets)
    if not cases or a.only and set(a.only) != cases.keys():
        raise ValueError("unknown or incompatible case")
    a.out.mkdir(parents=True, exist_ok=False)
    hashes = {f.name: hashlib.sha256(f.read_bytes()).hexdigest() for f in a.build.glob("*.dll")}
    (a.out / "manifest.json").write_text(json.dumps(dict(**spec, maps=inputs, build=hashes,
        cases=cases, seconds=a.seconds, workers=a.workers, samples=a.samples, jobs=a.jobs), indent=2), encoding="utf-8")

    def run(key):
        c = cases[key]
        cmd = ["dotnet", str(a.build / "CompoundSearch.dll"), str(a.maps), str(a.seconds),
               str(a.workers), str(a.samples), "full", "--fixed-budget", "--map=" + c["map"], *c["targets"]]
        output = subprocess.check_output(cmd, timeout=a.seconds + 120)
        result = json.loads(output)
        (a.out / (key + ".json")).write_bytes(output)
        best = min((x["cost"] for x in result["plans"] if x["robust"] and not result["overrun"]), default=None)
        print(key, result["status"], round(best, 2) if best is not None else "-", flush=True)

    with ThreadPoolExecutor(max_workers=a.jobs) as executor:
        list(executor.map(run, cases))


if __name__ == "__main__":
    main()
