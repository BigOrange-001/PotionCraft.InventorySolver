"""Compare two independent, equal-budget cold runs on the complete machine manifest."""
from collections import Counter
from pathlib import Path
import argparse
import csv
import json
import re


def read(file):
    return json.loads(file.read_bytes())


def compare(base):
    rows = []
    for n in (1, 2):
        metrics = Counter()
        for key, case in read(base / "manifest.json")["cases"].items():
            if len(case["targets"]) <= 1:
                continue
            data = [read(base / name / str(n) / (key + ".json")) for name in ("before", "after")]
            row = dict(n=n, case=key, goals="+".join(case["targets"]))
            for name, j in zip(("before", "after"), data):
                assert (j["id"], j["map"], j["targets"], j["n"]) == (key, case["map"], case["targets"], n)
                assert not j.get("warm", False) and not j.get("hint") and j["safeOnly"] and j["seconds"] == 4
                if j["salt"] is not None:
                    assert any(p["Success"] and p["robust"] and p["count"] == n and p["salt"] == j["salt"]
                               for p in j["plans"])
                    metrics[name] += 1
                match = re.search(r"(\d+) ms", j["Detail"])
                row[name] = j["salt"]
                row[name + "_first_ms"] = int(match[1]) if match else None
                row[name + "_elapsed_ms"] = round(1000 * j["elapsed"], 2)
                row[name + "_expanded"] = j["Expanded"]
                row[name + "_status"] = j["status"]
            was, now = row["before"], row["after"]
            if was is None:
                label = "miss" if now is None else "new"
            elif now is None:
                label = "lost"
            else:
                label = "saved" if now < was else "higher" if now > was else "same"
                metrics["net_saved"] += was - now
            metrics[label] += 1
            row["comparison"] = label
            rows.append(row)
        print(n, dict(metrics))
    with (base / "cold-comparison.csv").open("w", newline="", encoding="utf-8-sig") as f:
        out = csv.DictWriter(f, fieldnames=list(rows[0]))
        out.writeheader()
        out.writerows(rows)


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("base", type=Path)
    compare(p.parse_args().base)
