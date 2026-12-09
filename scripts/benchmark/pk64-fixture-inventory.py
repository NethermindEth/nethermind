#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Read existing EXPB fixture prefixes; never open state databases or start a client."""
import argparse
import datetime
import hashlib
import json
from pathlib import Path
import re
from typing import Any


def config_paths(text):
    # Inventory only: accept simple scalar paths, fail rather than guess at YAML expressions.
    result = {}
    for match in re.finditer(r"^\s*(payloads|fcus|snapshot_source|skip|warmup|amount):\s*(.*?)\s*$", text, re.M):
        key, value = match.groups()
        value = value.strip("\"'")
        if key in result and result[key] != value:
            raise ValueError("Multiple differing scenarios for " + key)
        result[key] = value
    return result


def quantity(value):
    return int(value, 16) if isinstance(value, str) and value.startswith("0x") else int(value)


def scan(path, limit, payload):
    digest = hashlib.sha256()
    rows = []
    with path.open("rb") as source:
        for index in range(limit):
            line = source.readline()
            if not line:
                break
            digest.update(line)
            request = json.loads(line)
            params = request.get("params", [])
            if not params or not isinstance(params[0], dict):
                raise ValueError(f"No structured first parameter at {path}:{index + 1}")
            data = params[0]
            if payload:
                row = {
                    "index": index,
                    "method": request.get("method"),
                    "number": quantity(data["blockNumber"]),
                    "hash": data["blockHash"],
                    "parent": data["parentHash"],
                    "gasUsed": quantity(data["gasUsed"]),
                    "gasLimit": quantity(data["gasLimit"]),
                    "transactions": len(data["transactions"]),
                }
            else:
                row = {"index": index, "method": request.get("method"), **{
                    key: data.get(key) for key in ("headBlockHash", "safeBlockHash", "finalizedBlockHash")
                }}
            rows.append(row)
        eof = source.read(1) == b""
    return {"path": str(path), "fileBytes": path.stat().st_size, "scannedLines": len(rows),
            "reachedEOF": eof, "prefixSHA256": digest.hexdigest(), "rows": rows}


def inventory(root, out, limit):
    out.mkdir(parents=True, exist_ok=True)
    report: dict[str, Any] = {"utc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
              "scope": "Read-only existing EXPB fixture inventory; no state DB access/client/container/cache clearing",
              "limit": limit, "root": str(root), "configs": [], "files": {}, "failures": []}
    for config in sorted(root.glob("github-action*mainnet*.yaml")):
        text = config.read_text()
        entry: dict[str, Any] = {"path": str(config), "SHA256": hashlib.sha256(config.read_bytes()).hexdigest()}
        try:
            paths = config_paths(text)
            entry["scalars"] = paths
            for kind in ("payloads", "fcus"):
                value = paths.get(kind)
                if not value or any(token in value for token in ("<<", "${", "{{")):
                    raise ValueError("Missing/unresolved simple " + kind + " path")
                path = Path(value)
                if not path.is_absolute():
                    path = config.parent / path
                path = path.resolve(strict=True)
                entry[kind] = str(path)
                if str(path) not in report["files"]:
                    report["files"][str(path)] = scan(path, limit, kind == "payloads")
        except (OSError, ValueError, KeyError, TypeError) as error:
            entry["error"] = str(error)
            report["failures"].append({"config": str(config), "error": str(error)})
        report["configs"].append(entry)
    (out / "inventory.json").write_text(json.dumps(report, indent=2) + "\n")
    summary = {"configs": len(report["configs"]), "uniqueFiles": len(report["files"]),
               "failures": report["failures"], "output": str(out / "inventory.json"), "files": {}}
    for name, entry in report["files"].items():
        rows = entry.get("rows", [])
        summary["files"][name] = {key: value for key, value in entry.items() if key != "rows"}
        if rows:
            summary["files"][name].update(first=rows[0], last=rows[-1],
                                          transactions=sum(row.get("transactions", 0) for row in rows),
                                          gasUsed=sum(row.get("gasUsed", 0) for row in rows))
    (out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    print("PK64_FIXTURE_SUMMARY " + json.dumps(summary, separators=(",", ":")))
    if not report["configs"]:
        raise ValueError("No mainnet EXPB configs found")
    return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--limit", type=int, default=12000)
    args = parser.parse_args()
    if not 1 <= args.limit <= 50000:
        parser.error("limit must be in [1, 50000]")
    inventory(args.root, args.out, args.limit)
