#!/usr/bin/env python3
import argparse
import json
import random
import statistics

KINDS = ("legacy", "frame", "approve", "touch")
INTRINSIC_NOW = 12_000
INTRINSIC_PROPOSED = 9_000


def metric_getters():
    return {
        "rtt": lambda r: r["rttNs"] / 1e6,
        "total": lambda r: r["timing"]["total_ms"],
        "rtt_minus_total": lambda r: r["rttNs"] / 1e6 - r["timing"]["total_ms"],
    }


def per_round(result, get):
    rows = [r for r in result["rows"] if r["round"] >= result["warmup"]]
    by_round = {}
    for r in rows:
        by_round.setdefault(r["round"], {})[r["kind"]] = r
    out = []
    for kinds in by_round.values():
        empty = get(kinds["empty"])
        out.append({k: (get(kinds[k]) - empty) / kinds[k]["txCount"] * 1000 for k in KINDS})
    gas = {k: next(iter(by_round.values()))[k]["gasUsed"] / next(iter(by_round.values()))[k]["txCount"] for k in KINDS}
    return out, gas


def bootstrap_median(values, rng, n=5000):
    meds = sorted(statistics.median(rng.choices(values, k=len(values))) for _ in range(n))
    return meds[int(0.025 * n)], meds[int(0.975 * n)]


def describe(values, rng):
    values = sorted(values)
    q = statistics.quantiles(values, n=4)
    lo, hi = bootstrap_median(values, rng)
    return {"n": len(values), "median": statistics.median(values), "q1": q[0], "q3": q[2], "min": values[0], "max": values[-1], "ci95": [lo, hi]}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("results", nargs="+")
    p.add_argument("--out", required=True)
    p.add_argument("--seed", type=int, default=8141)
    args = p.parse_args()
    rng = random.Random(args.seed)
    loaded = [json.load(open(path)) for path in args.results]
    labels = sorted({r["label"].split("-", 1)[1] for r in loaded})
    summary = {}
    lines = []
    for label in labels:
        group = [r for r in loaded if r["label"].endswith("-" + label)]
        for metric, get in metric_getters().items():
            rounds = []
            per_vm = []
            gas = per_round(group[0], get)[1]
            for result in group:
                vm_rounds = per_round(result, get)[0]
                rounds += vm_rounds
                per_vm.append(statistics.median([x["frame"] / x["legacy"] for x in vm_rounds]))
            entry = {"vms": len(group), "gasPerTx": gas, "usPerTx": {}, "ratioToLegacy": {}, "frameRatioPerVm": per_vm}
            lines.append(f"{label} [{metric}] vms={len(group)} rounds={len(rounds)}")
            for k in KINDS:
                entry["usPerTx"][k] = describe([x[k] for x in rounds], rng)
                s = entry["usPerTx"][k]
                line = f"  {k:8s} {gas[k]:8.0f} gas  {s['median']:8.2f} us/tx  IQR [{s['q1']:.2f}..{s['q3']:.2f}]"
                if k != "legacy" and metric != "rtt_minus_total":
                    entry["ratioToLegacy"][k] = describe([x[k] / x["legacy"] for x in rounds], rng)
                    r = entry["ratioToLegacy"][k]
                    line += f"  x legacy {r['median']:.3f} IQR [{r['q1']:.3f}..{r['q3']:.3f}] CI95 [{r['ci95'][0]:.3f}..{r['ci95'][1]:.3f}]  = {21000 * r['median']:.0f} gas-eq"
                    if k in ("frame", "approve"):
                        at9 = gas[k] - (INTRINSIC_NOW - INTRINSIC_PROPOSED)
                        line += f" (charged {gas[k]:.0f} at 12000, {at9:.0f} at 9000)"
                lines.append(line)
            if metric != "rtt_minus_total":
                lines.append("  frame ratio per VM: " + ", ".join(f"{v:.3f}" for v in per_vm))
            summary[f"{label}/{metric}"] = entry
    with open(args.out, "w") as f:
        json.dump(summary, f, indent=1)
    print("\n".join(lines))


if __name__ == "__main__":
    main()
