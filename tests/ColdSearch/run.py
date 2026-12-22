"""Start an isolated, one-query worker per case. There is no route input."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import time


# The five-minute ceiling also applies to startup and the first
# perturbation checks. RouteAudit runs later, without a search engine.
MAX_WORKER_SECONDS = 300


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("build", type=Path)
    parser.add_argument("maps", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--seconds", type=float, default=5)
    parser.add_argument("--tier", type=int, default=3, choices=(1, 2, 3))
    parser.add_argument("--stock", default="full", choices=("full", "early", "start", "organic", "nosalt", "extended"))
    parser.add_argument("--mode", default="CostFirst", choices=("CostFirst", "CountFirst"))
    parser.add_argument("--workers", type=int, default=20)
    parser.add_argument("--memory", type=int, default=4096)
    parser.add_argument("--segmented", action="store_true")
    parser.add_argument("--fixed-budget", action="store_true", help="disable adaptive early stopping for comparisons")
    parser.add_argument("--no-vortex", action="store_true")
    parser.add_argument("--only", nargs="+", help="Water/Healing or Oil (whole map)")
    args = parser.parse_args()
    if not .1 <= args.seconds <= 300:
        parser.error("each search has a positive budget of at most 300 s")
    cases = [(m, e["id"]) for m in ("Water", "Oil", "Wine")
             for e in json.loads((args.maps / (m + ".json")).read_text(encoding="utf8"))["effects"]
             if not args.only or m in args.only or m + "/" + e["id"] in args.only]
    if not cases:
        parser.error("no matching case")
    if args.only:
        missing = set(args.only) - {m for m, e in cases} - {m + "/" + e for m, e in cases}
        if missing:
            parser.error("unknown case(s): " + ", ".join(sorted(missing)))
    dll = args.build.resolve() / "ColdSearch.dll"
    hashes = {p.name: digest(p) for p in [dll, dll.parent / "PotionCraft.InventorySolver.Core.dll",
                                          *args.maps.glob("*.json")]}
    args.output.mkdir(exist_ok=False, parents=True)
    (args.output / "run.json").write_text(json.dumps(dict(arguments=vars(args), hashes=hashes,
        cases=cases, started=time.time(), worker_limit=MAX_WORKER_SECONDS), default=str, indent=2))
    for m, effect in cases:
        started = time.monotonic()
        cmd = ["dotnet", str(dll), str(args.maps.resolve()), m, effect, str(args.tier),
               args.stock, str(args.seconds), str(args.workers), args.mode,
               str(not args.no_vortex), str(args.memory), str(args.segmented), "fixed" if args.fixed_budget else "adaptive"]
        try:
            job = subprocess.run(cmd, capture_output=True, cwd=dll.parent, timeout=min(MAX_WORKER_SECONDS, args.seconds + 20))
            if job.returncode:
                result = dict(status="error", detail=job.stderr.decode("utf8", "replace")[-2000:])
            else:
                result = json.loads(job.stdout)
        except subprocess.TimeoutExpired:
            result = dict(status="timeout")
        result.update(map=m, effect=effect, worker_wall=time.monotonic()-started)
        result["wall_overrun"] = result["worker_wall"] > MAX_WORKER_SECONDS
        if result["wall_overrun"] and "plans" in result:
            result["overrun"] = True
        path = args.output / (m + "-" + effect + ".json")
        tmp = path.with_suffix(".tmp")
        tmp.write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf8")
        tmp.replace(path)
        scores = [(round(p["cost"], 3), p["count"], p["salt"], p["robust"]) for p in result.get("plans", [])]
        print(m, effect, result["status"], round(result.get("elapsed", 0), 3), scores[:3], flush=True)


if __name__ == "__main__":
    main()
