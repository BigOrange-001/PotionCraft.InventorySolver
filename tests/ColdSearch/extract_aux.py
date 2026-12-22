"""Separate experiment. Reuse the map snapshot but record the native life/void settings."""
import argparse
from pathlib import Path
import json
import shutil

import UnityPy
from extract import raw_id


def expand(game, source, output):
    root = game / "Potion Craft_Data" / "StreamingAssets"
    pack = next(root.rglob("defaultlocalgroup_assets_all_*.bundle"))
    env = UnityPy.load(str(pack))
    scripts = {o.path_id: o.read_typetree()["m_ClassName"] for o in env.objects if o.type.name == "MonoScript"}
    fields = {"SaltVoid": "lengthToErase", "SaltLife": "healthToAdd"}
    salts = {}
    for obj in env.objects:
        if obj.type.name != "MonoBehaviour":
            continue
        name = scripts.get(raw_id(obj, 20))
        if name not in fields:
            continue
        data = obj.read_typetree()
        if name in salts:
            raise ValueError("ambiguous auxiliary salt")
        salts[name] = dict(id=data["m_Name"], price=data["price"], perGrain=data[fields[name]])
    if salts.keys() != fields.keys() or not all(x['perGrain'] > 0 and x['price'] > 0 for x in salts.values()):
        raise ValueError("invalid auxiliary salt definitions")
    output.mkdir(exist_ok=False, parents=True)
    for name in ("common", "Water", "Oil", "Wine"):
        shutil.copyfile(source / (name + ".json"), output / (name + ".json"))
    (output / "auxiliary.json").write_text(json.dumps(salts, indent=2), encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for arg in ("game", "source", "output"):
        parser.add_argument(arg, type=Path)
    args = parser.parse_args()
    expand(args.game, args.source, args.output)
