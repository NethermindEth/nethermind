#!/usr/bin/env python3
"""sync_report.py DATA_DIR — summarise a sync started by scripts/run-rabdi.sh (which writes started.txt) and watched by
tools/sync_monitor.sh (which writes monitor.csv): blocks executed, time to reach the head, rates, peak memory, database
sizes, and errors in the logs.

The launcher writes the start time once, at the first start; the monitor timestamps each of its own samples. The head
is reached at the first sample in which Lighthouse reports sync distance 0, is_syncing false and is_optimistic false
together (docs/sync-report.md), whatever the execution head in that sample; a sample missing any of the three does
not count, and without such a sample the time to the head is null. When that sample has no execution head (the RPC
did not answer, or answered 0) the height at catch-up is null. Progress uses the samples with an execution head."""
import csv, datetime, glob, json, os, re, sys


def ts(s):
    return datetime.datetime.fromisoformat(s.replace("Z", "+00:00"))


def caught_up(r):
    return (r.get("cl_sync_distance") or "").strip() == "0" and r.get("cl_is_syncing") == "false" and r.get("cl_is_optimistic") == "false"


def el_head(r):
    return int(r["el_head"]) if (r.get("el_head") or "").strip() not in ("", "0") else None


def main():
    d = sys.argv[1]
    samples = list(csv.DictReader(open(os.path.join(d, "monitor.csv"))))
    if not samples:
        sys.exit(f"{d}/monitor.csv has no sample")
    rows = [r for r in samples if el_head(r) is not None]
    started = ts(open(os.path.join(d, "started.txt")).read().split()[0])
    caught = next((r for r in samples if caught_up(r)), None)
    last = samples[-1]
    hourly = []
    for r in rows:
        t = ts(r["utc"])
        if not hourly or (t - ts(hourly[-1]["utc"])).total_seconds() >= 3600:
            hourly.append(r)
    # Nethermind rotates its log (rabdi.log, rabdi.2.log, ...): read them all.
    logs = sorted(glob.glob(os.path.join(d, "el", "logs", "rabdi*.log")))
    errors, warnings, invalid = 0, 0, []
    for log in logs:
        for line in open(log, errors="replace"):
            if "|ERROR|" in line:
                errors += 1
            elif "|WARN|" in line:
                warnings += 1
            if "invalid block" in line.lower() or "InvalidBlockException" in line:
                invalid.append(line.strip()[:240])
    out = {
        "started_utc": started.isoformat(),
        "caught_up_utc": caught and caught["utc"],
        "time_to_head_s": caught and (ts(caught["utc"]) - started).total_seconds(),
        "head_at_catch_up": caught and el_head(caught),
        "last_sample": last,
        "peak_rss_mb": max(int(r["el_peak_rss_mb"] or 0) for r in samples),
        "el_db_mb": int(last["el_db_mb"] or 0),
        "golemdb_and_arkiv_mb": int(last["golemdb_mb"] or 0),
        "cl_db_mb": int(last["cl_db_mb"] or 0),
        "log_errors": errors,
        "log_warnings": warnings,
        "invalid_block_lines": invalid[:20],
        "progress_hourly": [{"utc": r["utc"], "el_head": int(r["el_head"])} for r in hourly],
    }
    print(json.dumps(out, indent=2))


if __name__ == "__main__":
    main()
