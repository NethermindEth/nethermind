#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
"""Apply an explicit synthetic finality model to an owned temporary EXPB config."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess


def tuning(raw):
    result = {}
    for item in re.split(r"[,\n]", raw):
        item = item.strip()
        if not item:
            continue
        key, separator, value = item.partition("=")
        if not separator:
            raise ValueError("Expected KEY=VALUE in expb tuning")
        if key in result:
            raise ValueError("Duplicate tuning key: " + key)
        result[key] = value
    return result


def positive(value, name, allow_zero=False):
    if not str(value).isdecimal() or int(value) < (0 if allow_zero else 1):
        raise ValueError(name + " must be a nonnegative integer" if allow_zero else name + " must be a positive integer")
    return int(value)


def rewrite(payloads, fcus, output, skip, warmup, amount, step, lag):
    if warmup < 1:
        raise ValueError("At least one unmeasured warmup establishes the model's anchor")
    if not 1 <= step <= 4096 or not 0 <= lag <= 65536:
        raise ValueError("Finality cadence/lag is outside supported bounds")
    if output.resolve() in (payloads.resolve(), fcus.resolve()):
        raise ValueError("Source fixtures must not be overwritten")
    payload_digest, source_digest, output_digest = (hashlib.sha256() for _ in range(3))
    hashes = {}
    anchor_number = anchor_hash = previous_number = previous_hash = previous_finalized = None
    finality_changes = 0
    total = skip + warmup + amount
    first_measured = None
    last_number = None
    transaction_count = 0
    gas_used = 0
    with payloads.open("rb") as blocks, fcus.open("rb") as choices, output.open("xb") as target:
        for index in range(total):
            block_line, choice_line = blocks.readline(), choices.readline()
            if not block_line or not choice_line:
                raise ValueError("Fixture ended before the requested warmup + amount")
            payload_digest.update(block_line)
            source_digest.update(choice_line)
            block = json.loads(block_line)["params"][0]
            choice = json.loads(choice_line)
            forkchoice = choice["params"][0]
            number = int(block["blockNumber"], 16)
            block_hash = block["blockHash"]
            if previous_number is not None and (number != previous_number + 1 or block["parentHash"] != previous_hash):
                raise ValueError("Payloads do not form a consecutive hash-linked chain")
            if forkchoice["headBlockHash"] != block_hash:
                raise ValueError("Original forkchoice head differs from payload hash")
            previous_number, previous_hash = number, block_hash
            if index == skip + warmup - 1:
                anchor_number, anchor_hash = number, block_hash
                hashes[number] = block_hash
            if index >= skip + warmup:
                assert anchor_number is not None and anchor_hash is not None
                ordinal = index - skip - warmup + 1
                progress = max(0, ordinal - lag) // step * step
                finalized_number = anchor_number + progress
                hashes[number] = block_hash
                finalized_hash = hashes[finalized_number]
                forkchoice["safeBlockHash"] = finalized_hash
                forkchoice["finalizedBlockHash"] = finalized_hash
                if finalized_hash != previous_finalized:
                    finality_changes += 1
                previous_finalized = finalized_hash
                first_measured = number if first_measured is None else first_measured
                last_number = number
                transaction_count += len(block["transactions"])
                gas_used += int(block["gasUsed"], 16)
                encoded = (json.dumps(choice, separators=(",", ":")) + "\n").encode()
                # Retain only hashes that may be selected again, not transaction bodies.
                for old in list(hashes):
                    if old < finalized_number:
                        del hashes[old]
            else:
                encoded = choice_line
            target.write(encoded)
            output_digest.update(encoded)
    return {"model": "synthetic-checkpoint-cadence-and-lag-not-observed-mainnet-finality",
            "step": step, "lag": lag, "skip": skip, "warmup": warmup, "amount": amount,
            "anchorNumber": anchor_number, "anchorHash": anchor_hash,
            "firstMeasured": first_measured, "lastMeasured": last_number,
            "measuredTransactions": transaction_count, "measuredGasUsed": gas_used, "finalitySignalChanges": finality_changes,
            "lastFinalizedHash": previous_finalized, "payloadPrefixSHA256": payload_digest.hexdigest(),
            "originalFcuPrefixSHA256": source_digest.hexdigest(), "modelFcuSHA256": output_digest.hexdigest(),
            "modelFcus": str(output), "forcedFinalHead": False}


def apply(config_path, yq, raw, out):
    env = tuning(raw)
    if "EXPB_PK64_FINALITY_STEP" not in env:
        print("PK64 finality model not requested; config unchanged")
        return False
    step = positive(env["EXPB_PK64_FINALITY_STEP"], "finality step")
    lag = positive(env.get("EXPB_PK64_FINALITY_LAG", str(step)), "finality lag", True)
    config = json.loads(subprocess.check_output([str(yq), "-o=json", ".", str(config_path)], text=True))
    scenarios = config["scenarios"]
    if len(scenarios) != 1:
        raise ValueError("PK64 single-run model requires exactly one scenario")
    scenario = next(iter(scenarios.values()))
    exports_disabled = env.get("EXPB_PK64_DISABLE_EXPORTS") == "1"
    if exports_disabled:
        config["export"] = None
    backend = env.get("EXPB_PK64_SNAPSHOT_BACKEND")
    if backend is not None:
        if backend not in {"copy", "overlay"}:
            raise ValueError("PK64 snapshot override supports copy or explicitly nonvolatile overlay")
        if backend == "overlay" and env.get("EXPB_OVERLAY_VOLATILE") != "0":
            raise ValueError("PK64 overlay requires EXPB_OVERLAY_VOLATILE=0 and a supporting pinned EXPB revision")
        source = Path(scenario["snapshot_source"]).resolve(strict=True)
        source_bytes = 0
        if backend == "copy":
            for entry in source.rglob("*"):
                if entry.is_symlink():
                    raise ValueError("Copy snapshot guard refuses linked source entries")
                if entry.is_file():
                    source_bytes += entry.stat().st_size
        destination = Path(scenario.get("snapshot_path") or Path(config.get("paths", {}).get("work", "work")) / "snapshot").resolve()
        while not destination.exists():
            destination = destination.parent
        free = shutil.disk_usage(destination).free
        reserve = max(256 * 1024 ** 3, source_bytes // 4) if backend == "copy" else 128 * 1024 ** 3
        if free < source_bytes + reserve:
            raise ValueError(f"Insufficient {backend} snapshot space: source={source_bytes}, free={free}, reserve={reserve}")
        scenario["snapshot_backend"] = backend
        print(f"PK64_SNAPSHOT_SPACE backend={backend}, source={source}, copiedSourceBytes={source_bytes}, destinationFilesystem={destination}, freeBytes={free}, reserveBytes={reserve}")
    if env.get("EXPB_PK64_ENABLE_OTS") == "1":
        scenario["extra_flags"] = [flag for flag in scenario.get("extra_flags", []) if not flag.startswith("--JsonRpc.EnabledModules=")]
        scenario["extra_flags"].append("--JsonRpc.EnabledModules=Eth,Net,Web3,Ots,Engine")
    skip = positive(env.get("EXPB_SKIP_OVERRIDE", scenario.get("skip", 0)), "skip", True)
    warmup = positive(env.get("EXPB_WARMUP_OVERRIDE", scenario.get("warmup", 0)), "warmup")
    amount = positive(scenario["amount"], "amount")
    out.mkdir(parents=True, exist_ok=False)
    proof = rewrite(Path(scenario["payloads"]), Path(scenario["fcus"]), out / "fcus.jsonl",
                    skip, warmup, amount, step, lag)
    scenario["fcus"] = str(out / "fcus.jsonl")
    config_path.write_text(json.dumps(config, indent=2) + "\n")
    proof["externalExportsDisabled"] = exports_disabled
    proof["snapshotBackend"] = scenario.get("snapshot_backend", "overlay(default; volatile in pinned EXPB)")
    proof["overlayVolatileRequested"] = env.get("EXPB_OVERLAY_VOLATILE", "1") != "0" if proof["snapshotBackend"] == "overlay" else None
    proof["temporaryConfigSHA256"] = hashlib.sha256(config_path.read_bytes()).hexdigest()
    (out / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
    print("PK64_FINALITY_MODEL " + json.dumps(proof))
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
            stream.write("enabled=true\n")
    return True


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--yq", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    apply(args.config, args.yq, os.environ.get("EXPB_ENV_PASSTHROUGH", ""), args.out)
