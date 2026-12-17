#!/usr/bin/env python3
import argparse
import base64
import gzip
import hashlib
import hmac
import http.client
import json
import os
import random
import shlex
import shutil
import signal
import statistics
import subprocess
import sys
import tarfile
import time
import urllib.parse
import urllib.request

KINDS = ["legacy", "frame", "approve", "touch", "empty"]
HERE = os.path.dirname(os.path.abspath(__file__))


def jwt_token(secret_hex):
    secret = bytes.fromhex(secret_hex.strip().removeprefix("0x"))

    def b64(raw):
        return base64.urlsafe_b64encode(raw).rstrip(b"=")

    header = b64(json.dumps({"alg": "HS256", "typ": "JWT"}).encode())
    payload = b64(json.dumps({"iat": int(time.time())}).encode())
    signing = header + b"." + payload
    return (signing + b"." + b64(hmac.new(secret, signing, hashlib.sha256).digest())).decode()


class Rpc:
    def __init__(self, url, jwt_file=None):
        parsed = urllib.parse.urlparse(url)
        self.host = parsed.hostname
        self.port = parsed.port or 80
        self.jwt_file = jwt_file
        self.conn = None
        self.next_id = 0

    def call(self, method, params, timeout=600):
        if self.conn is None:
            self.conn = http.client.HTTPConnection(self.host, self.port, timeout=timeout)
        self.next_id += 1
        body = json.dumps({"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params}).encode()
        headers = {"Content-Type": "application/json"}
        if self.jwt_file:
            headers["Authorization"] = "Bearer " + jwt_token(open(self.jwt_file).read())
        start = time.perf_counter_ns()
        try:
            self.conn.request("POST", "/", body, headers)
            raw = self.conn.getresponse().read()
        except (ConnectionError, http.client.HTTPException, OSError):
            self.conn.close()
            self.conn = None
            raise
        elapsed = time.perf_counter_ns() - start
        reply = json.loads(raw)
        if "error" in reply:
            raise RuntimeError(f"{method}: {reply['error']}")
        return reply["result"], elapsed


class Node:
    def __init__(self, cmd, datadir, log_path, cpus=None):
        self.cmd = cmd.replace("{datadir}", shlex.quote(datadir))
        self.log_path = log_path
        self.cpus = cpus
        self.proc = None

    def start(self, engine, timeout):
        argv = ["sh", "-c", self.cmd]
        if self.cpus:
            argv = ["taskset", "-c", self.cpus] + argv
        self.log = open(self.log_path, "w")
        self.proc = subprocess.Popen(argv, stdout=self.log, stderr=subprocess.STDOUT, start_new_session=True)
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"node exited with {self.proc.returncode}, see {self.log_path}")
            try:
                engine.call("engine_exchangeCapabilities", [[]], timeout=5)
                return
            except (OSError, RuntimeError, http.client.HTTPException, json.JSONDecodeError):
                engine.conn = None
                time.sleep(1)
        raise RuntimeError("node did not open the engine API in time")

    def stop(self):
        if self.proc and self.proc.poll() is None:
            os.killpg(self.proc.pid, signal.SIGTERM)
            try:
                self.proc.wait(timeout=120)
            except subprocess.TimeoutExpired:
                os.killpg(self.proc.pid, signal.SIGKILL)
                self.proc.wait()
        if self.proc:
            deadline = time.time() + 120
            while time.time() < deadline:
                try:
                    os.killpg(self.proc.pid, 0)
                except ProcessLookupError:
                    break
                time.sleep(0.5)
            else:
                os.killpg(self.proc.pid, signal.SIGKILL)
            self.log.close()


def fresh_copy(src, dst):
    for _ in range(10):
        shutil.rmtree(dst, ignore_errors=True)
        if not os.path.exists(dst):
            break
        time.sleep(1)
    shutil.copytree(src, dst)


def drop_page_cache():
    subprocess.run(["sync"], check=False)
    for cmd in (["sh", "-c", "echo 3 > /proc/sys/vm/drop_caches"], ["sudo", "-n", "sh", "-c", "echo 3 > /proc/sys/vm/drop_caches"]):
        if subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0:
            return True
    return False


def sha256_file(path):
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def cmd_fetch(args):
    data = json.load(open(args.data_manifest))
    os.makedirs(args.data, exist_ok=True)
    for item in data["files"]:
        path = os.path.join(args.data, item["name"])
        if not (os.path.exists(path) and sha256_file(path) == item["sha256"]):
            print(f"downloading {item['name']}")
            urllib.request.urlretrieve(item["url"], path)
        got = sha256_file(path)
        if got != item["sha256"]:
            raise RuntimeError(f"{item['name']}: sha256 {got}, expected {item['sha256']}")
        print(f"ok {item['name']} sha256 {got}")
        if item["name"].endswith(".tar.gz"):
            with tarfile.open(path) as tar:
                tar.extractall(args.data, filter="data")
        elif item["name"].endswith(".gz"):
            with gzip.open(path) as src, open(path[:-3], "wb") as dst:
                shutil.copyfileobj(src, dst)
    check_payloads(args.data)


def load_blocks(data_dir):
    manifest = json.load(open(os.path.join(data_dir, "blocks.json")))
    return manifest, {b["name"]: b for b in manifest["blocks"]}


def check_payloads(data_dir):
    manifest, blocks = load_blocks(data_dir)
    for name, block in blocks.items():
        record = json.load(open(os.path.join(data_dir, "payloads", f"{name}.json")))
        payload = record["params"][0]
        if payload["blockHash"] != block["hash"] or len(payload["transactions"]) != block["txCount"]:
            raise RuntimeError(f"{name}: payload does not match blocks.json")
    print(f"{len(blocks)} payloads match blocks.json, parent {manifest['genesisHash']}")


def replay_order(rounds, seed):
    rng = random.Random(seed)
    order = []
    for rnd in range(rounds):
        kinds = list(KINDS)
        rng.shuffle(kinds)
        order += [f"{kind}_r{rnd:02d}" for kind in kinds]
    return order


def cmd_prepare(args):
    shutil.rmtree(args.pristine, ignore_errors=True)
    os.makedirs(args.pristine)
    engine = Rpc(args.engine, args.jwt)
    node = Node(args.node_cmd, args.pristine, args.pristine.rstrip("/") + ".log")
    try:
        node.start(engine, args.start_timeout)
        if args.rpc:
            genesis, _ = Rpc(args.rpc).call("eth_getBlockByNumber", ["0x0", False])
            manifest, _ = load_blocks(args.data)
            print(f"genesis {genesis['hash']} state root {genesis['stateRoot']}")
            if genesis["hash"] != manifest["genesisHash"]:
                raise RuntimeError(f"genesis hash {genesis['hash']} differs from {manifest['genesisHash']}")
    finally:
        node.stop()
    print(f"pristine datadir ready at {args.pristine}")


def cmd_run(args):
    manifest, blocks = load_blocks(args.data)
    rounds = args.warmup + args.rounds
    if rounds > manifest["rounds"]:
        raise RuntimeError(f"only {manifest['rounds']} rounds of blocks exist")
    engine = Rpc(args.engine, args.jwt)
    node = None
    dropped = False
    log_path = os.path.splitext(args.out)[0] + ".node.log"
    if args.node_cmd:
        fresh_copy(args.pristine, args.datadir)
        dropped = drop_page_cache() if args.drop_cache else False
        node = Node(args.node_cmd, args.datadir, log_path, cpus=args.cpus)
        node.start(engine, args.start_timeout)
    elif args.drop_cache:
        dropped = drop_page_cache()
    rows = []
    try:
        for name in replay_order(rounds, args.seed):
            record = json.load(open(os.path.join(args.data, "payloads", f"{name}.json")))
            status, elapsed = engine.call(args.method, record["params"])
            if status["status"] != "VALID":
                raise RuntimeError(f"{name}: {status}")
            if status.get("latestValidHash") not in (None, blocks[name]["hash"]):
                raise RuntimeError(f"{name}: latestValidHash {status['latestValidHash']}, expected {blocks[name]['hash']}")
            rows.append({"name": name, "kind": name.rsplit("_r", 1)[0], "round": int(name.rsplit("_r", 1)[1]),
                         "hash": blocks[name]["hash"], "txCount": blocks[name]["txCount"],
                         "gasUsed": blocks[name]["gasUsed"], "rttNs": elapsed})
            print(f"{name:12s} VALID {elapsed / 1e6:9.2f} ms", flush=True)
            time.sleep(args.pause)
    finally:
        if node:
            node.stop()
            shutil.rmtree(args.datadir, ignore_errors=True)
    result = {"label": args.label, "client": args.client, "cpus": args.cpus, "pageCacheDropped": dropped,
              "warmup": args.warmup, "seed": args.seed, "nproc": os.cpu_count(), "uname": " ".join(os.uname()), "rows": rows}
    with open(args.out, "w") as f:
        json.dump(result, f, indent=1)
    print(f"{args.label}: {len(rows)} blocks VALID, page cache dropped: {dropped}, wrote {args.out}")


def summarize(values):
    values = sorted(values)
    q = statistics.quantiles(values, n=4) if len(values) >= 2 else [values[0]] * 3
    return {"n": len(values), "median": statistics.median(values), "q1": q[0], "q3": q[2], "min": values[0], "max": values[-1]}


def bootstrap_median_ci(values, iterations=10000, seed=1):
    rng = random.Random(seed)
    medians = sorted(statistics.median(rng.choices(values, k=len(values))) for _ in range(iterations))
    return medians[int(0.025 * iterations)], medians[int(0.975 * iterations)]


def cmd_analyze(args):
    for path in args.results:
        result = json.load(open(path))
        by_round = {}
        for row in result["rows"]:
            if row["round"] >= result["warmup"]:
                by_round.setdefault(row["round"], {})[row["kind"]] = row
        per_tx = {k: [] for k in ("legacy", "frame", "approve", "touch")}
        ratio = {k: [] for k in ("frame", "approve", "touch")}
        for kinds in by_round.values():
            empty = kinds["empty"]["rttNs"] / 1e3
            cost = {k: (kinds[k]["rttNs"] / 1e3 - empty) / kinds[k]["txCount"] for k in per_tx}
            for k in per_tx:
                per_tx[k].append(cost[k])
            for k in ratio:
                ratio[k].append(cost[k] / cost["legacy"])
        first = by_round[min(by_round)]
        print(f"{result.get('client') or ''} {result['label']} cpus={result['cpus'] or 'all'} rounds={len(by_round)} cache-dropped={result['pageCacheDropped']}")
        for k in per_tx:
            gas = first[k]["gasUsed"] / first[k]["txCount"]
            line = f"  {k:8s} {gas:9.0f} gas/tx {summarize(per_tx[k])['median']:9.2f} us/tx"
            if k in ratio:
                s = summarize(ratio[k])
                lo, hi = bootstrap_median_ci(ratio[k]) if len(ratio[k]) > 1 else (s["median"], s["median"])
                line += f"  x transfer {s['median']:.3f} (IQR {s['q1']:.2f}-{s['q3']:.2f}, 95% CI {lo:.2f}-{hi:.2f})  gas-equivalent {21000 * s['median']:.0f}"
            print(line)


def main():
    p = argparse.ArgumentParser(description="Replay the EIP-8141 frame tx base cost blocks through engine_newPayload on any client.")
    sub = p.add_subparsers(dest="command", required=True)

    fetch = sub.add_parser("fetch", help="download the block data and check sha256")
    fetch.add_argument("--data", required=True)
    fetch.add_argument("--data-manifest", default=os.path.join(HERE, "data.json"))

    def node_args(sp):
        sp.add_argument("--data", required=True)
        sp.add_argument("--engine", default="http://127.0.0.1:8551")
        sp.add_argument("--jwt", required=True, help="file with the hex JWT secret the node uses")
        sp.add_argument("--node-cmd", help="shell command that starts your client; {datadir} is replaced with the data dir")
        sp.add_argument("--start-timeout", type=int, default=1800)

    prepare = sub.add_parser("prepare", help="start the client once on an empty datadir so it writes the genesis state")
    node_args(prepare)
    prepare.add_argument("--pristine", required=True)
    prepare.add_argument("--rpc", help="JSON-RPC URL, used to check the genesis hash")

    run = sub.add_parser("run", help="replay the blocks and time each engine_newPayload call")
    node_args(run)
    run.add_argument("--pristine")
    run.add_argument("--datadir")
    run.add_argument("--cpus", help="pin the node to these CPUs with taskset, e.g. 1")
    run.add_argument("--drop-cache", action="store_true")
    run.add_argument("--rounds", type=int, default=15)
    run.add_argument("--warmup", type=int, default=2)
    run.add_argument("--seed", type=int, default=8141)
    run.add_argument("--pause", type=float, default=0.2)
    run.add_argument("--method", default="engine_newPayloadV5")
    run.add_argument("--label", default="allcores")
    run.add_argument("--client", default="")
    run.add_argument("--out", required=True)

    analyze = sub.add_parser("analyze", help="per-tx cost and ratio to a plain transfer")
    analyze.add_argument("results", nargs="+")

    args = p.parse_args()
    if args.command == "run" and args.node_cmd and not (args.pristine and args.datadir):
        p.error("--node-cmd needs --pristine and --datadir")
    {"fetch": cmd_fetch, "prepare": cmd_prepare, "run": cmd_run, "analyze": cmd_analyze}[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
