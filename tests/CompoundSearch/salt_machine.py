"""Read the locally installed LegendaryRecipe definitions and list each compatible base."""
import argparse
from collections import Counter
from hashlib import sha256
import json
from pathlib import Path
import struct


def machine(game):
    import UnityPy

    pack, = game.glob("*_Data/StreamingAssets/**/defaultlocalgroup_assets_all_*.bundle")
    objects = {o.path_id: o for o in UnityPy.load(str(pack)).objects}
    scripts = {i for i, o in objects.items() if o.type.name == "MonoScript" and
               o.read_typetree()["m_ClassName"] == "LegendaryRecipe"}

    def read(ref):
        if ref["m_FileID"] != 0:
            raise ValueError("external machine object")
        return objects[ref["m_PathID"]].read_typetree()

    recipes = {}
    for obj in objects.values():
        if obj.type.name != "MonoBehaviour" or struct.unpack_from("<q", obj.get_raw_data(), 20)[0] not in scripts:
            continue
        recipe = obj.read_typetree()
        stage = recipe["m_Name"]
        if stage in recipes:
            raise ValueError("duplicate stage")
        result = read(recipe["resultItem"])
        inputs, slots = [], {}
        for slot, ref in recipe.items():
            if not isinstance(ref, dict) or not ref.get("m_PathID") or slot in (
                    "m_Script", "m_GameObject", "hintSpriteAfterBrewing", "resultItem"):
                continue
            data = read(ref)
            if slot.endswith("Furnace"):
                inputs.append(read(data["legendaryRecipe"])["m_Name"])
            else:
                counts = Counter(read(e)["m_Name"] for e in data["effects"])
                slots[slot] = [f"{key}:{tier}" for key, tier in counts.items()]
        if not slots or any(not v for v in slots.values()):
            raise ValueError("empty machine recipe")
        recipes[stage] = dict(grains=result.get("amountOfSalt"), inputs=inputs, slots=slots)

    chains = {}

    def expand(stage, ancestors):
        if stage in ancestors:
            raise ValueError("cyclic machine dependencies")
        for child in recipes[stage]["inputs"]:
            yield from expand(child, ancestors + [stage])
        yield stage

    for name, recipe in recipes.items():
        if recipe["grains"]:
            chains[name] = list(expand(name, []))
    if not chains:
        raise ValueError("no salt recipes in installed machine definitions")
    stages = {name: recipes[name] for chain in sorted(chains.values(), key=len) for name in chain}
    return dict(pack=pack.name, packHash=sha256(pack.read_bytes()).hexdigest(), chains=chains, stages=stages)


def extract(game, maps):
    spec = machine(game)
    inputs, effects = {}, {}
    for name in ["Water", "Wine", "Oil", "common"]:
        raw = (maps / (name + ".json")).read_bytes()
        inputs[name] = sha256(raw).hexdigest()
        if name != "common":
            effects[name] = {e["id"] for e in json.loads(raw)["effects"]}
    cases = {}
    for stage, recipe in spec["stages"].items():
        for i, (slot, targets) in enumerate(recipe["slots"].items(), 1):
            required = {t.split(":")[0] for t in targets}
            if not any(required <= known for known in effects.values()):
                raise ValueError(f"no map supports {stage}/{slot}: {targets}")
            for name, known in effects.items():
                if required <= known:
                    key = f"{stage}-{i:02d}-{name}"
                    cases[key] = dict(slot=slot, map=name, targets=targets)
    return dict(**spec, maps=inputs, cases=cases)


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("game", type=Path)
    ap.add_argument("maps", type=Path)
    ap.add_argument("output", type=Path)
    args = ap.parse_args()
    spec = extract(args.game, args.maps)
    args.output.write_text(json.dumps(spec, indent=2), encoding="utf-8")
    cases = spec["cases"]
    print(spec["chains"])
    print("Total cases", len(cases), Counter(c["map"] for c in cases.values()))
    for stage, recipe in spec["stages"].items():
        subset = [case for case in cases if case.startswith(stage + "-")]
        print(stage, recipe["grains"], len(recipe["slots"]), Counter(len(t) for t in recipe["slots"].values()),
              Counter(cases[k]["map"] for k in subset))
        for key, t in recipe["slots"].items():
            print(" ", key, "+".join(t), *(cases[s]["map"] for s in subset if cases[s]["slot"] == key))
    print("Single", Counter(c["targets"][0] for c in cases.values() if len(c["targets"]) == 1))
    print("Compound", Counter(c["map"] for c in cases.values() if len(c["targets"]) > 1))
