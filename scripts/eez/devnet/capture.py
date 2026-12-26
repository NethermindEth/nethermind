#!/usr/bin/env python3
import argparse
import gzip
import hashlib
import json
from pathlib import Path
import shutil
import time
import urllib.error
import urllib.request

from verify import Rpc, equal

BLOB_BYTES = 131072
HISTORY_TYPE = 0x46
EFFECT_TYPE = 0x45
MAX_L1_HEADERS = 8192
MAX_L2_BLOCKS = 16384
GZIP_ABOVE = 8 * 1024 * 1024


def quantity(value):
    return int(value, 16) if isinstance(value, str) else int(value)


def env_file(path):
    values = {}
    for line in path.read_text().splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        name, value = line.removeprefix("export ").split("=", 1)
        values[name.strip()] = value.strip().strip("'\"")
    for name in ("EEZ_REGISTRY_ADDRESS", "EEZ_REGISTRY_DEPLOY_BLOCK", "EEZ_ROLLUP_ID", "EEZ_INITIAL_BLOCK_HASH"):
        if not values.get(name):
            raise AssertionError("capture point missing: deployments.env has no " + name)
    return values


def rlp_item(data, position, end):
    if position >= end:
        raise ValueError("truncated RLP")
    prefix = data[position]
    if prefix < 0x80:
        return False, position, position + 1
    if prefix < 0xb8:
        start, length, is_list = position + 1, prefix - 0x80, False
    elif prefix < 0xc0:
        size = prefix - 0xb7
        start, length, is_list = position + 1 + size, int.from_bytes(data[position + 1:position + 1 + size], "big"), False
    elif prefix < 0xf8:
        start, length, is_list = position + 1, prefix - 0xc0, True
    else:
        size = prefix - 0xf7
        start, length, is_list = position + 1 + size, int.from_bytes(data[position + 1:position + 1 + size], "big"), True
    if start + length > end:
        raise ValueError("truncated RLP")
    return is_list, start, start + length


def rlp_list(data, start, end):
    items = []
    while start < end:
        is_list, first, last = rlp_item(data, start, end)
        items.append((is_list, first, last))
        start = last
    return items


def history_blocks(raw):
    data = bytes.fromhex(raw.removeprefix("0x"))
    if not data or data[0] != HISTORY_TYPE:
        raise AssertionError("history import is not a 0x46 envelope")
    is_list, start, end = rlp_item(data, 1, len(data))
    if not is_list or end != len(data):
        raise AssertionError("invalid 0x46 envelope")
    fields = rlp_list(data, start, end)
    if len(fields) != 3 or not fields[2][0]:
        raise AssertionError("invalid 0x46 envelope fields")
    named = []
    for pair_is_list, pair_start, pair_end in rlp_list(data, fields[2][1], fields[2][2]):
        pair = rlp_list(data, pair_start, pair_end)
        if not pair_is_list or len(pair) != 2 or pair[1][2] - pair[1][1] != 32:
            raise AssertionError("invalid 0x46 history record")
        named.append((int.from_bytes(data[pair[0][1]:pair[0][2]], "big"), "0x" + data[pair[1][1]:pair[1][2]].hex()))
    if not named:
        raise AssertionError("empty 0x46 history import")
    return named


def posted_rollups(data):
    value = bytes.fromhex(data.removeprefix("0x"))
    if len(value) < 96:
        raise AssertionError("BatchPosted log data does not decode")
    at = int.from_bytes(value[32:64], "big")
    count = int.from_bytes(value[at:at + 32], "big")
    if at + 32 + count * 32 > len(value):
        raise AssertionError("BatchPosted log data does not decode")
    return [int.from_bytes(value[at + 32 + index * 32:at + 64 + index * 32], "big") for index in range(count)]


class Beacon:
    def __init__(self, url, deadline):
        self.url = url.rstrip("/")
        self.deadline = deadline

    def get(self, path, limit, optional=False):
        remaining = self.deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("capture deadline exceeded")
        request = urllib.request.Request(self.url + path, headers={"Accept": "application/json"})
        try:
            with urllib.request.urlopen(request, timeout=min(30, remaining)) as response:
                data = response.read(limit + 1)
        except urllib.error.HTTPError as error:
            if optional and error.code in (404, 405):
                return None
            raise
        if len(data) > limit:
            raise ValueError("beacon response exceeds limit: " + path)
        return json.loads(data)


def registry_endpoint(l1, registry, calldata, block_hash):
    raw = l1.call("eth_call", {"to": registry, "data": calldata}, {"blockHash": block_hash, "requireCanonical": True})
    value = bytes.fromhex(raw.removeprefix("0x"))
    if len(value) != 96 or not any(value[32:64]):
        raise AssertionError("capture point missing: rollups(id) at " + block_hash)
    return raw, "0x" + value[32:64].hex()


def slot_blobs(beacon, slot):
    fulu = beacon.get("/eth/v1/beacon/blobs/" + str(slot), 64 * 1024 * 1024, optional=True)
    if fulu is not None:
        return "blobs", [entry if isinstance(entry, str) else entry["blob"] for entry in fulu["data"]], []
    sidecars = beacon.get("/eth/v1/beacon/blob_sidecars/" + str(slot), 64 * 1024 * 1024, optional=True)
    if sidecars is None:
        raise AssertionError("capture point missing: beacon serves no blobs for slot " + str(slot))
    commitments = [sidecar["kzg_commitment"] for sidecar in sidecars["data"]]
    return "blob_sidecars", [sidecar["blob"] for sidecar in sidecars["data"]], commitments


def versioned_hash(commitment):
    return "0x01" + hashlib.sha256(bytes.fromhex(commitment.removeprefix("0x"))).hexdigest()[2:]


def main():
    parser = argparse.ArgumentParser()
    for field in ("l1", "l2", "beacon", "registry-call", "batch-topic"):
        parser.add_argument("--" + field, required=True)
    for field in ("deployment", "l1-genesis", "observation", "output"):
        parser.add_argument("--" + field, type=Path, required=True)
    parser.add_argument("--min-batches", type=int, default=4)
    parser.add_argument("--max-batches", type=int, default=32)
    parser.add_argument("--max-bytes", type=int, default=96 * 1024 * 1024)
    args = parser.parse_args()
    deadline = time.monotonic() + 420
    l1, l2 = Rpc(args.l1, deadline), Rpc(args.l2, deadline)
    beacon = Beacon(args.beacon, deadline)
    deployment = env_file(args.deployment / "deployments.env")
    for path in (args.deployment / "l2-genesis.json", args.l1_genesis):
        if not path.is_file() or path.stat().st_size == 0:
            raise AssertionError("capture point missing: " + str(path))
    observation = json.loads(args.observation.read_text())
    equal(observation.get("result"), "pass", "capture needs a passed Nethermind observation")
    registry, rollup_id = deployment["EEZ_REGISTRY_ADDRESS"], int(deployment["EEZ_ROLLUP_ID"])
    deploy_block = int(deployment["EEZ_REGISTRY_DEPLOY_BLOCK"])
    settled_raw, settled = registry_endpoint(l1, registry, args.registry_call, observation["canonical_l1_hash"])
    equal(settled, observation["endpoint"], "settled head of the verified observation")
    settled_number = quantity(observation["canonical_l1_number"])

    logs = l1.call("eth_getLogs", {"address": registry, "fromBlock": hex(deploy_block), "toBlock": hex(settled_number)})
    posts = {}
    for log in logs:
        if log.get("removed"):
            raise AssertionError("removed registry log in the capture window")
        if log["topics"] and log["topics"][0].lower() == args.batch_topic.lower() and rollup_id in posted_rollups(log["data"]):
            posts.setdefault(quantity(log["blockNumber"]), {})[quantity(log["transactionIndex"])] = log
    if not posts:
        raise AssertionError("capture point missing: no BatchPosted log lists rollup " + str(rollup_id))

    l2_blocks = {}

    def l2_block(number):
        if number not in l2_blocks:
            block = l2.call("eth_getBlockByNumber", hex(number), True)
            if not isinstance(block, dict):
                raise AssertionError("capture point missing: L2 block " + str(number))
            equal(block["number"], hex(number), "L2 block height")
            l2_blocks[number] = block
        return l2_blocks[number]

    genesis = l2_block(0)
    equal(genesis["hash"], deployment["EEZ_INITIAL_BLOCK_HASH"], "L2 genesis")
    selected, batch_count, previous_end, cross_chain = [], 0, 0, False
    for number in sorted(posts):
        block = l1.call("eth_getBlockByNumber", hex(number), False)
        raw, endpoint = registry_endpoint(l1, registry, args.registry_call, block["hash"])
        header = l2.call("eth_getBlockByHash", endpoint, False)
        if not isinstance(header, dict):
            raise AssertionError("capture point missing: L2 endpoint " + endpoint)
        end = quantity(header["number"])
        if end > MAX_L2_BLOCKS:
            raise AssertionError("capture window exceeds " + str(MAX_L2_BLOCKS) + " L2 blocks")
        effects, imports = 0, 0
        for l2_number in range(previous_end + 1, end + 1):
            for transaction in l2_block(l2_number)["transactions"]:
                effects += quantity(transaction["type"]) == EFFECT_TYPE
                imports += quantity(transaction["type"]) == HISTORY_TYPE
        equal(l2_block(end)["hash"], endpoint, "L2 endpoint of the settling block")
        selected.append({"l1Number": number, "l1Hash": block["hash"], "rollupsResult": raw,
                         "l2Range": [previous_end + 1, end], "crossChainEffects": effects, "historyImports": imports})
        batch_count += len(posts[number])
        cross_chain |= effects > 0
        previous_end = max(previous_end, end)
        if batch_count >= args.min_batches and cross_chain:
            break
        if batch_count >= args.max_batches:
            raise AssertionError("no cross-chain batch within " + str(args.max_batches) + " batches")
    if batch_count < args.min_batches or not cross_chain:
        raise AssertionError("capture window has " + str(batch_count) + " batches and cross-chain=" + str(cross_chain))
    window_l1, window_l2 = selected[-1]["l1Number"], previous_end
    if window_l2 > observation["height"]:
        raise AssertionError("capture window exceeds the Nethermind-verified prefix")

    named = {}
    native = []
    for number in range(0, window_l2 + 1):
        for index, transaction in enumerate(l2_block(number)["transactions"]):
            kind = quantity(transaction["type"])
            if kind not in (HISTORY_TYPE, EFFECT_TYPE):
                continue
            raw = l2.call("eth_getRawTransactionByHash", transaction["hash"])
            native.append({"block": number, "index": index, "type": hex(kind), "hash": transaction["hash"], "raw": raw})
            if kind == HISTORY_TYPE:
                for l1_number, l1_hash in history_blocks(raw):
                    if named.setdefault(l1_number, l1_hash).lower() != l1_hash.lower():
                        raise AssertionError("history imports name two hashes for L1 block " + str(l1_number))

    first = min([deploy_block, *named])
    if window_l1 - first + 1 > MAX_L1_HEADERS:
        raise AssertionError("capture window exceeds " + str(MAX_L1_HEADERS) + " L1 headers")
    l1_blocks = {}
    for number in sorted({0, *range(first, window_l1 + 1)}):
        block = l1.call("eth_getBlockByNumber", hex(number), False)
        if not isinstance(block, dict):
            raise AssertionError("capture point missing: L1 block " + str(number))
        equal(block["number"], hex(number), "L1 block height")
        l1_blocks[number] = block
    for number in range(first + 1, window_l1 + 1):
        equal(l1_blocks[number]["parentHash"], l1_blocks[number - 1]["hash"], "L1 ancestry")
    for number, l1_hash in named.items():
        if number not in l1_blocks:
            raise AssertionError("capture point missing: history import names L1 block " + str(number))
        equal(l1_blocks[number]["hash"], l1_hash, "history import L1 hash")
    window_logs = [log for log in logs if quantity(log["blockNumber"]) <= window_l1]
    for log in window_logs:
        equal(log["blockHash"], l1_blocks[quantity(log["blockNumber"])]["hash"], "registry log block")

    beacon_genesis = beacon.get("/eth/v1/beacon/genesis", 1024 * 1024)
    beacon_spec = beacon.get("/eth/v1/config/spec", 1024 * 1024)
    genesis_time = int(beacon_genesis["data"]["genesis_time"])
    seconds_per_slot = int(beacon_spec["data"]["SECONDS_PER_SLOT"])
    args.output.mkdir(parents=True, exist_ok=True)
    batches = []
    for entry in selected:
        number = entry["l1Number"]
        transactions = []
        for index, log in sorted(posts[number].items()):
            transaction = l1.call("eth_getTransactionByBlockHashAndIndex", entry["l1Hash"], hex(index))
            if not isinstance(transaction, dict):
                raise AssertionError("capture point missing: posting transaction " + log["transactionHash"])
            equal(transaction["hash"], log["transactionHash"], "posting transaction identity")
            transactions.append(transaction)
        timestamp = quantity(l1_blocks[number]["timestamp"])
        if timestamp < genesis_time or (timestamp - genesis_time) % seconds_per_slot:
            raise AssertionError("L1 block " + str(number) + " is off the beacon slot grid")
        slot = (timestamp - genesis_time) // seconds_per_slot
        source, blobs, commitments = slot_blobs(beacon, slot)
        physical = b"".join(bytes.fromhex(blob.removeprefix("0x")) for blob in blobs)
        if len(physical) != len(blobs) * BLOB_BYTES:
            raise AssertionError("invalid blob size in slot " + str(slot))
        wanted = [h.lower() for transaction in transactions for h in transaction.get("blobVersionedHashes") or []]
        if not wanted or not blobs:
            raise AssertionError("capture point missing: blobs of L1 block " + str(number))
        hashes = [versioned_hash(commitment) for commitment in commitments]
        if hashes and not set(wanted) <= set(hashes):
            raise AssertionError("slot " + str(slot) + " does not serve every posted blob")
        blob_file = str(number) + ".blob"
        (args.output / blob_file).write_bytes(physical)
        batches.append({**entry, "l1Block": l1_blocks[number], "transactions": transactions,
                        "logs": [log for log in window_logs if quantity(log["blockNumber"]) == number],
                        "slot": slot, "blobSource": source, "blobFile": blob_file, "blobCount": len(blobs),
                        "blobSha256": hashlib.sha256(physical).hexdigest(), "blobVersionedHashes": hashes})

    equal(l1.call("eth_getBlockByNumber", hex(window_l1), False)["hash"], l1_blocks[window_l1]["hash"], "canonical L1 recheck")
    equal(l2.call("eth_getBlockByNumber", hex(window_l2), False)["hash"], l2_block(window_l2)["hash"], "canonical L2 recheck")
    replay = {
        "format": "eez-rollupx-native-replay-v1",
        "l1ChainId": quantity(l1.call("eth_chainId")),
        "l2ChainId": quantity(l2.call("eth_chainId")),
        "registry": registry,
        "rollupId": rollup_id,
        "registryDeployBlock": deploy_block,
        "initialBlockHash": deployment["EEZ_INITIAL_BLOCK_HASH"],
        "settledHead": {"l1Number": settled_number, "l1Hash": observation["canonical_l1_hash"],
                        "rollupsResult": settled_raw, "l2Hash": settled, "l2Number": observation["height"]},
        "window": {"l1End": window_l1, "l2End": window_l2, "batches": batch_count},
        "beaconGenesis": beacon_genesis,
        "beaconSpec": beacon_spec,
        "beaconGenesisTime": genesis_time,
        "secondsPerSlot": seconds_per_slot,
        "logs": window_logs,
        "l1Blocks": [l1_blocks[number] for number in sorted(l1_blocks)],
        "historyImports": [{"number": number, "hash": named[number]} for number in sorted(named)],
        "nativeTransactions": native,
        "batches": batches,
        "l2Hashes": [l2_block(number)["hash"] for number in range(0, window_l2 + 1)],
    }
    encoded = (json.dumps(replay, indent=1) + "\n").encode()
    if len(encoded) > GZIP_ABOVE:
        (args.output / "replay.json.gz").write_bytes(gzip.compress(encoded, 9))
    else:
        (args.output / "replay.json").write_bytes(encoded)
    shutil.copyfile(args.deployment / "deployments.env", args.output / "deployments.env")
    shutil.copyfile(args.deployment / "l2-genesis.json", args.output / "l2-genesis.json")
    shutil.copyfile(args.l1_genesis, args.output / "l1-genesis.json")
    total = sum(path.stat().st_size for path in args.output.iterdir())
    if total > args.max_bytes:
        raise AssertionError("capture is " + str(total) + " bytes, over the limit of " + str(args.max_bytes))
    summary = {"window": replay["window"], "bytes": total,
               "batches": [{name: batch[name] for name in ("l1Number", "l2Range", "crossChainEffects", "historyImports", "blobCount")}
                           for batch in batches]}
    (args.output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    print(json.dumps(summary))


if __name__ == "__main__":
    main()
