"""Build local solver inputs from a vanilla Steam install. No saves, mods or recipes."""
import argparse
from collections import defaultdict
from functools import lru_cache
import gc
import hashlib
import json
import math
from pathlib import Path
import struct

import UnityPy
from UnityPy.helpers.TypeTreeGenerator import TypeTreeGenerator


def pid(v):
    return v["m_PathID"]


def xy(v):
    return [v["x"], v["y"]]


def curve(v):
    return [[k["time"], k["value"], k["inSlope"], k["outSlope"], k["inWeight"], k["outWeight"],
             k["weightedMode"]] for k in v["m_Curve"]]


def arc(p):
    return [[*xy(c["PFirst"]), *xy(c["P1"]), *xy(c["P2"]), *xy(c["PLast"]), c["_length"]]
            for c in p["path"]]


def props(items, keep):
    return {k: curve(v) if isinstance(v, dict) and "m_Curve" in v else v
            for k, v in items.items() if k in keep.split()}


def raw_id(o, start):
    return struct.unpack_from("<q", o.get_raw_data(), start)[0]


def static_data(data):
    pack = next((data / "StreamingAssets").rglob("defaultlocalgroup_assets_all_*.bundle"))
    env = UnityPy.load(str(pack))
    objects = {o.path_id: o for o in env.objects}
    scripts = {o.path_id: o.read_typetree()["m_ClassName"] for o in objects.values() if o.type.name == "MonoScript"}
    by = defaultdict(list)
    for o in objects.values():
        if o.type.name != "MonoBehaviour":
            continue
        kind = scripts.get(raw_id(o, 20), "")
        if kind.startswith("RecipeMapManager") or kind in ("Ingredient", "PotionBase", "SaltSun", "SaltMoon", "IndicatorMapItem"):
            by[kind].append(o.read_typetree())

    def setting(k):
        return by["RecipeMapManager" + k + "Settings"][0]

    collider = objects[pid(by["IndicatorMapItem"][0]["circleCollider"])].read_typetree()
    paths = setting("Path")
    stock = []
    for item in sorted(by["Ingredient"], key=lambda i: i["m_Name"]):
        if item["type"] not in (2, 3, 4):
            continue
        path = objects[pid(item["path"])].read_typetree()
        crystal = bool(item["isTeleportationIngredient"])
        stock.append(dict(id=item["m_Name"], crystal=crystal, price=item["price"], kind=item["type"],
                          spacing=paths["ingredientPathSpacingGraphics" if crystal else "ingredientPathSpacingPhysics"],
                          start=path["grindedPathStartsFrom"], curves=arc(path)))
    bases = {b["recipeMapIndexEnum"]: dict(id=b["m_Name"], size=xy(b["mapBgSize"]),
             instant=bool(b["instantIndicatorRegeneration"]), regen=b["indicatorRegenerationCoefficient"])
             for b in by["PotionBase"] if b["m_Name"] in ("Water", "Oil", "Wine")}
    gm = {o.type.name: o.read_typetree() for o in UnityPy.load(str(data / "globalgamemanagers")).objects
          if o.type.name in ("TimeManager", "Physics2DSettings")}
    dt = gm["TimeManager"]["Fixed Timestep"]
    fixed = dt["m_Count"] * dt["m_Rate"]["m_Denominator"] / dt["m_Rate"]["m_Numerator"]
    common = dict(ingredients=stock, radius=collider["m_Radius"], offset=xy(collider["m_Offset"]),
                  fixed=fixed, skin=gm["Physics2DSettings"]["m_DefaultContactOffset"],
                  vortexSpacing=paths["vortexPathSpacingGraphics"],
                  salts=[dict(id=s["m_Name"], price=s["price"]) for s in (by["SaltSun"][0], by["SaltMoon"][0])])
    for cls, keys in {
        "Indicator": "indicatorStrongHealthDecreasingCoefficient indicatorWeakHealthDecreasingCoefficient "
                     "indicatorHealingInZoneCoefficient indicatorInSwampSpeed indicatorInSwampPathDeletion "
                     "indicatorSpeed indicatorSpeedCoalsHeatDependence ladleIndicatorRotationMaxAngleAbs "
                     "sunSaltIndicatorRotationAngle moonSaltIndicatorRotationAngle",
        "PotionEffects": "effectPowerDistanceDependence effectPowerAngleDistanceDependence middleEffectPowerPosition",
        "Vortex": "vortexMovementFromHeatDependence vortexMovementSpeed vortexSpiralThetaPower vortexSpiralStep",
        "Pouring": "standardSpeedByPouring maxSpeedByPouring thresholdForResettingSpeed",
        "Teleportation": "totalStrongIndicatorDamageOnFadeOut totalStrongIndicatorDamageOnFadeIn "
                         "totalWeakIndicatorDamageOnFadeOut totalWeakIndicatorDamageOnFadeIn "
                         "indicatorDisappearingScaleCurve indicatorAppearingScaleCurve"
    }.items():
        common.update(props(setting(cls), keys))
    return common, bases


def scene(data, level, bases):
    env = UnityPy.load(str(data / ("level" + str(level))))
    af = next(iter(env.files.values()))
    gen = TypeTreeGenerator(af.unity_version)
    gen.load_local_game(str(data.parent))
    objects = {o.path_id: o for o in env.objects}
    scripts = {o.path_id: o.read_typetree() for o in UnityPy.load(str(data / "globalgamemanagers.assets")).objects
               if o.type.name == "MonoScript"}
    by = defaultdict(list)
    for o in objects.values():
        if o.type.name == "MonoBehaviour":
            by[scripts[raw_id(o, 20)]["m_ClassName"]].append(o)

    def read(o):
        s = scripts[raw_id(o, 20)]
        return o.read_typetree(nodes=gen.get_nodes_up(s["m_AssemblyName"], s["m_Namespace"]+"."+s["m_ClassName"]))

    @lru_cache(None)
    def components(go):
        return [objects[pid(v["component"])] for v in objects[go].read_typetree()["m_Component"]]

    @lru_cache(None)
    def assets(index):
        ref = UnityPy.load(str(data / af.externals[index - 1].path))
        return {v.path_id: v for v in ref.objects}

    container = read(by["MapItemsContainer"][0])
    base = bases[container["recipeMapIndexEnum"]]
    root = components(pid(container["m_GameObject"]))[0].path_id

    @lru_cache(None)
    def axes(tid):
        if tid == root:
            return 0j, 1+0j, 1j
        tr = objects[tid].read_typetree()
        pos, x, y = axes(pid(tr["m_Father"]))
        p, r, s = tr["m_LocalPosition"], tr["m_LocalRotation"], tr["m_LocalScale"]
        xx = (1 - 2*(r["y"]**2 + r["z"]**2))*x + 2*(r["x"]*r["y"]+r["z"]*r["w"])*y
        yy = (1 - 2*(r["x"]**2 + r["z"]**2))*y + 2*(r["x"]*r["y"]-r["z"]*r["w"])*x
        return pos+x*p["x"]+y*p["y"], xx*s["x"], yy*s["y"]

    def pose(go):
        return axes(components(go)[0].path_id)

    def pt(z):
        return [z.real, z.imag]

    def angle(x):
        return math.degrees(math.atan2(x.imag, x.real)) % 360

    def collider(obj):
        c = obj.read_typetree()
        pos, x, y = pose(pid(c["m_GameObject"]))
        pos += x*c["m_Offset"]["x"] + y*c["m_Offset"]["y"]
        scale = max(abs(x), abs(y))
        if obj.type.name == "CircleCollider2D":
            return ["circle", *pt(pos), c["m_Radius"]*scale]
        if obj.type.name == "BoxCollider2D":
            assert abs((x.conjugate()*y).real) < 1e-4
            return ["box", *pt(pos), *pt(x/abs(x)), *pt(y/abs(y)), c["m_Size"]["x"]*abs(x)/2,
                    c["m_Size"]["y"]*abs(y)/2, c["m_EdgeRadius"]*scale]
        if obj.type.name == "PolygonCollider2D":
            paths = c["m_Points"]["m_Paths"]
            assert len(paths) == 1
            return ["polygon", [pt(pos + x*p["x"] + y*p["y"]) for p in paths[0]]]
        raise ValueError(obj.type.name)

    effects, zones, vortexes = [], [], []
    for obj in by["PotionEffectMapItem"]:
        d = read(obj)
        p, x, _ = pose(pid(d["m_GameObject"]))
        co = collider(objects[pid(d["fogCollider"])])
        assert co[0] == "circle" and abs(complex(co[1], co[2])-p) < .005
        ref = d["_effect"]
        name = assets(ref["m_FileID"])[pid(ref)].peek_name()
        effects.append(dict(id=name, pos=pt(p), angle=angle(x), radius=co[3]))
    for kind, parts in by.items():
        if not kind.endswith("ZonePart"):
            continue
        for obj in parts:
            cols = [c for c in components(raw_id(obj, 4)) if c.type.name.endswith("Collider2D")]
            assert cols, kind
            for c in cols:
                zones.append([kind, *collider(c)])
    paths = {raw_id(o, 4): read(o) for o in by["VortexPath"]}
    for obj in by["VortexMapItem"]:
        d = read(obj)
        go = pid(d["m_GameObject"])
        entry, _, _ = pose(go)
        co = collider(objects[pid(d["vortexCollider"])])
        assert co[0] == "circle"
        path = paths[go]
        vortexes.append(dict(id=str(obj.path_id), pos=pt(entry), center=co[1:3], radius=co[3],
                              start=path["grindedPathStartsFrom"], curves=arc(path)))
    force = read(by["ForcefieldContainerMapItem"][0])
    polygon = collider(objects[pid(force["zoneCollider"])])
    assert polygon[0] == "polygon"
    origin, x, _ = pose(raw_id(by["PotionBaseMapItem"][0], 4))
    assert len({t["id"] for t in effects}) == len(effects)
    return dict(**base, origin=pt(origin), rotation=angle(x), effects=sorted(effects, key=lambda e:e["id"]),
                zones=zones, polygon=polygon[1], vortexes=vortexes, version=af.unity_version)


def save(out, name, obj):
    b = json.dumps(obj, separators=(",", ":"), allow_nan=False).encode()
    (out/(name+".json")).write_bytes(b)
    print(name, len(b), hashlib.sha256(b).hexdigest(), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("game", type=Path)
    parser.add_argument("out", type=Path)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    data = args.game.resolve() / "Potion Craft_Data"
    common, bases = static_data(data)
    save(args.out, "common", common)
    for index in (6, 7, 8):
        gc.collect()
        world = scene(data, index, bases)
        print(len(world["effects"]), "targets", len(world["zones"]), "zones", len(world["vortexes"]), "vortexes")
        save(args.out, world["id"], world)
