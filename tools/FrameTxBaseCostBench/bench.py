#!/usr/bin/env python3
import argparse
import base64
import hashlib
import hmac
import http.client
import json
import os
import random
import re
import shutil
import signal
import statistics
import subprocess
import sys
import time

KINDS = {"legacy": "legacy", "frame": "frame", "approve": "approve", "touch": "touch"}
RPC_PORT = 18545
ENGINE_PORT = 18551
P2P_PORT = 30399


def jwt_token(secret_hex):
    secret = bytes.fromhex(secret_hex.strip().removeprefix("0x"))
    def b64(raw):
        return base64.urlsafe_b64encode(raw).rstrip(b"=")
    header = b64(json.dumps({"alg": "HS256", "typ": "JWT"}).encode())
    payload = b64(json.dumps({"iat": int(time.time())}).encode())
    signing = header + b"." + payload
    return (signing + b"." + b64(hmac.new(secret, signing, hashlib.sha256).digest())).decode()


class Rpc:
    def __init__(self, port, jwt_file=None):
        self.port = port
        self.jwt_file = jwt_file
        self.conn = None
        self.next_id = 0

    def call(self, method, params, timeout=600):
        if self.conn is None:
            self.conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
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
    def __init__(self, args, data_dir, log_path, cpus=None):
        self.args = args
        self.data_dir = data_dir
        self.log_path = log_path
        self.cpus = cpus
        self.proc = None

    def start(self):
        os.makedirs(self.data_dir, exist_ok=True)
        jwt = os.path.join(self.data_dir, "jwt.hex")
        if not os.path.exists(jwt):
            with open(jwt, "w") as f:
                f.write(os.urandom(32).hex())
        cmd = ["dotnet", self.args.nethermind,
               "--config", "none",
               "--Init.ChainSpecPath", self.args.genesis,
               "--data-dir", self.data_dir,
               "--Init.DiscoveryEnabled", "false",
               "--Init.PeerManagerEnabled", "false",
               "--Network.MaxActivePeers", "0",
               "--Network.P2PPort", str(P2P_PORT), "--Network.DiscoveryPort", str(P2P_PORT),
               "--JsonRpc.Enabled", "true", "--JsonRpc.Host", "127.0.0.1", "--JsonRpc.Port", str(RPC_PORT),
               "--JsonRpc.EnabledModules", "Eth,Net,Web3,Testing",
               "--JsonRpc.EngineHost", "127.0.0.1", "--JsonRpc.EnginePort", str(ENGINE_PORT),
               "--JsonRpc.JwtSecretFile", jwt,
               "--JsonRpc.MaxRequestBodySize", str(256 * 1024 * 1024),
               "--Merge.Enabled", "true",
               "--Metrics.Enabled", "false",
               "--Blocks.SlowBlockThresholdMs", "0",
               "--Blocks.TargetBlockGasLimit", str(self.args.gas_limit)]
        cmd += self.args.node_arg
        if self.cpus:
            cmd = ["taskset", "-c", self.cpus] + cmd
        self.log = open(self.log_path, "w")
        self.proc = subprocess.Popen(cmd, stdout=self.log, stderr=subprocess.STDOUT, start_new_session=True)
        self.rpc = Rpc(RPC_PORT)
        self.engine = Rpc(ENGINE_PORT, jwt)
        deadline = time.time() + self.args.start_timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"node exited with {self.proc.returncode}, see {self.log_path}")
            try:
                block, _ = self.rpc.call("eth_getBlockByNumber", ["0x0", False], timeout=5)
                self.engine.call("engine_exchangeCapabilities", [[]], timeout=5)
                return block
            except (OSError, RuntimeError, http.client.HTTPException, json.JSONDecodeError):
                self.rpc.conn = None
                self.engine.conn = None
                time.sleep(1)
        raise RuntimeError("node did not start in time")

    def stop(self):
        if self.proc and self.proc.poll() is None:
            os.killpg(self.proc.pid, signal.SIGTERM)
            try:
                self.proc.wait(timeout=120)
            except subprocess.TimeoutExpired:
                os.killpg(self.proc.pid, signal.SIGKILL)
                self.proc.wait()
        self.log.close()


def group_name(kind, rnd):
    return f"{kind}_r{rnd:02d}"


def plan(args):
    groups = []
    for rnd in range(args.warmup + args.rounds):
        groups.append(f"{group_name('legacy', rnd)}:legacy:{args.legacy}")
        groups.append(f"{group_name('frame', rnd)}:frame:{args.frame}")
        groups.append(f"{group_name('approve', rnd)}:approve:{args.approve}")
        groups.append(f"{group_name('touch', rnd)}:touch:{args.touch}")
    return groups


def cmd_generate(args):
    os.makedirs(args.work, exist_ok=True)
    subprocess.run(["dotnet", args.generator, "--out", args.work, "--template", args.template,
                    "--fillers", str(args.fillers), "--gas-limit", str(args.gas_limit),
                    "--groups", ",".join(plan(args))], check=True)


def attributes(rnd, salt):
    randao = hashlib.sha256(f"randao/{rnd}/{salt}".encode()).hexdigest()
    return {
        "timestamp": "0xc",
        "prevRandao": "0x" + randao,
        "suggestedFeeRecipient": "0x" + "00" * 19 + "fe",
        "withdrawals": [],
        "parentBeaconBlockRoot": "0x" + hashlib.sha256(b"beacon").hexdigest(),
        "slotNumber": "0x1",
    }


def cmd_init(args):
    pristine = os.path.join(args.work, "pristine")
    shutil.rmtree(pristine, ignore_errors=True)
    node = Node(args, pristine, os.path.join(args.work, "init.log"))
    start = time.time()
    genesis = node.start()
    print(f"genesis {genesis['hash']} state root {genesis['stateRoot']} loaded in {time.time() - start:.0f}s")
    node.stop()
    with open(os.path.join(args.work, "genesis-block.json"), "w") as f:
        json.dump(genesis, f)


def cmd_build(args):
    builder_dir = os.path.join(args.work, "builder")
    shutil.rmtree(builder_dir, ignore_errors=True)
    shutil.copytree(os.path.join(args.work, "pristine"), builder_dir)
    node = Node(args, builder_dir, os.path.join(args.work, "build.log"))
    genesis = node.start()
    out_dir = os.path.join(args.work, "payloads")
    os.makedirs(out_dir, exist_ok=True)
    manifest = json.load(open(os.path.join(args.work, "manifest.json")))
    try:
        for name in list(manifest["groups"]) + [group_name("empty", r) for r in range(args.warmup + args.rounds)]:
            path = os.path.join(args.work, "txs", f"{name}.hex")
            txs = [line.strip() for line in open(path)] if os.path.exists(path) else []
            rnd = int(name.rsplit("_r", 1)[1])
            attrs = attributes(rnd, name)
            result, _ = node.rpc.call("testing_buildBlockV1", [genesis["hash"], attrs, txs, None])
            payload = result["executionPayload"]
            included = len(payload["transactions"])
            if included != len(txs):
                raise RuntimeError(f"{name}: built {included} of {len(txs)} txs")
            record = {"name": name, "params": [payload, [], attrs["parentBeaconBlockRoot"], result.get("executionRequests", [])],
                      "gasUsed": int(payload["gasUsed"], 16), "txCount": included}
            with open(os.path.join(out_dir, f"{name}.json"), "w") as f:
                json.dump(record, f)
            print(f"built {name}: {included} txs, {record['gasUsed']} gas")
    finally:
        node.stop()
        shutil.rmtree(builder_dir, ignore_errors=True)


def drop_page_cache():
    subprocess.run(["sync"], check=False)
    for cmd in (["sudo", "-n", "sh", "-c", "echo 3 > /proc/sys/vm/drop_caches"], ["sh", "-c", "echo 3 > /proc/sys/vm/drop_caches"]):
        if subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0:
            return True
    return False


def slow_blocks(log_path):
    blocks = {}
    for line in open(log_path, errors="replace"):
        line = re.sub(r"\x1b\[[0-9;]*m", "", line)
        start = line.find('{"level"')
        if start < 0 or '"Slow block"' not in line:
            continue
        try:
            entry = json.loads(line[start:])
        except json.JSONDecodeError:
            continue
        blocks[entry["block"]["hash"]] = entry
    return blocks


def cmd_replay(args):
    label = args.label
    replay_dir = os.path.join(args.work, f"replay-{label}")
    shutil.rmtree(replay_dir, ignore_errors=True)
    shutil.copytree(os.path.join(args.work, "pristine"), replay_dir)
    dropped = drop_page_cache() if args.drop_cache else False
    log_path = os.path.join(args.work, f"replay-{label}.log")
    node = Node(args, replay_dir, log_path, cpus=args.cpus)
    node.start()
    rng = random.Random(args.seed)
    order = []
    for rnd in range(args.warmup + args.rounds):
        kinds = ["legacy", "frame", "approve", "touch", "empty"]
        rng.shuffle(kinds)
        order += [group_name(kind, rnd) for kind in kinds]
    rows = []
    try:
        for name in order:
            record = json.load(open(os.path.join(args.work, "payloads", f"{name}.json")))
            status, elapsed = node.engine.call("engine_newPayloadV5", record["params"])
            if status["status"] != "VALID":
                raise RuntimeError(f"{name}: {status}")
            rows.append({"name": name, "kind": name.rsplit("_r", 1)[0], "round": int(name.rsplit("_r", 1)[1]),
                         "hash": record["params"][0]["blockHash"], "txCount": record["txCount"],
                         "gasUsed": record["gasUsed"], "rttNs": elapsed})
            time.sleep(args.pause)
    finally:
        node.stop()
        shutil.rmtree(replay_dir, ignore_errors=True)
    stats = slow_blocks(log_path)
    for row in rows:
        entry = stats.get(row["hash"])
        if entry:
            row["timing"] = entry["timing"]
            row["stateReads"] = entry.get("state_reads")
            row["cache"] = entry.get("cache")
    result = {"label": label, "cpus": args.cpus, "pageCacheDropped": dropped, "warmup": args.warmup,
              "nproc": os.cpu_count(), "uname": " ".join(os.uname()), "rows": rows}
    with open(os.path.join(args.work, f"result-{label}.json"), "w") as f:
        json.dump(result, f, indent=1)
    print(f"replay {label}: {len(rows)} blocks, page cache dropped: {dropped}, slow-block entries: {sum('timing' in r for r in rows)}")


def summarize(values):
    values = sorted(values)
    q = statistics.quantiles(values, n=4) if len(values) >= 2 else [values[0]] * 3
    return {"n": len(values), "median": statistics.median(values), "min": values[0], "max": values[-1], "q1": q[0], "q3": q[2]}


def cmd_analyze(args):
    out = {}
    lines = []
    for path in args.results:
        result = json.load(open(path))
        rows = [r for r in result["rows"] if r["round"] >= result["warmup"]]
        by_round = {}
        for r in rows:
            by_round.setdefault(r["round"], {})[r["kind"]] = r
        metrics = {"rtt": lambda r: r["rttNs"] / 1e6}
        if all("timing" in r for r in rows):
            metrics["total"] = lambda r: r["timing"]["total_ms"]
        summary = {"label": result["label"], "pageCacheDropped": result["pageCacheDropped"], "cpus": result["cpus"]}
        for metric, get in metrics.items():
            per_tx = {k: [] for k in ("legacy", "frame", "approve", "touch")}
            ratio = {k: [] for k in ("frame", "approve", "touch")}
            for rnd, kinds in by_round.items():
                empty = get(kinds["empty"])
                cost = {k: (get(kinds[k]) - empty) / kinds[k]["txCount"] * 1000 for k in per_tx}
                for k in per_tx:
                    per_tx[k].append(cost[k])
                for k in ratio:
                    ratio[k].append(cost[k] / cost["legacy"])
            gas = {k: by_round[min(by_round)][k]["gasUsed"] / by_round[min(by_round)][k]["txCount"] for k in per_tx}
            summary[metric] = {"usPerTx": {k: summarize(v) for k, v in per_tx.items()},
                               "ratioToLegacy": {k: summarize(v) for k, v in ratio.items()},
                               "gasPerTx": gas,
                               "empty_ms": summarize([get(kinds["empty"]) for kinds in by_round.values()])}
            lines.append(f"{result['label']} [{metric}] cache-dropped={result['pageCacheDropped']} cpus={result['cpus'] or 'all'}")
            for k in per_tx:
                s = summary[metric]["usPerTx"][k]
                line = f"  {k:8s} {gas[k]:9.0f} gas/tx  {s['median']:8.2f} us/tx  [{s['min']:.2f}..{s['max']:.2f}] n={s['n']}"
                if k in ratio:
                    rs = summary[metric]["ratioToLegacy"][k]
                    line += f"  x legacy {rs['median']:.3f} [{rs['min']:.3f}..{rs['max']:.3f}]  legacy-gas-equivalent {21000 * rs['median']:.0f}"
                lines.append(line)
        out[result["label"]] = summary
    with open(args.out, "w") as f:
        json.dump(out, f, indent=1)
    print("\n".join(lines))


def main():
    p = argparse.ArgumentParser()
    p.add_argument("command", choices=["generate", "init", "build", "replay", "analyze"])
    p.add_argument("--work", required=False)
    p.add_argument("--nethermind")
    p.add_argument("--generator")
    p.add_argument("--template")
    p.add_argument("--genesis")
    p.add_argument("--fillers", type=int, default=1_000_000)
    p.add_argument("--gas-limit", type=int, default=60_000_000)
    p.add_argument("--rounds", type=int, default=10)
    p.add_argument("--warmup", type=int, default=2)
    p.add_argument("--legacy", type=int, default=1000)
    p.add_argument("--frame", type=int, default=1000)
    p.add_argument("--approve", type=int, default=1000)
    p.add_argument("--touch", type=int, default=60)
    p.add_argument("--label", default="prod")
    p.add_argument("--cpus")
    p.add_argument("--drop-cache", action="store_true")
    p.add_argument("--seed", type=int, default=8141)
    p.add_argument("--pause", type=float, default=0.2)
    p.add_argument("--start-timeout", type=int, default=1800)
    p.add_argument("--node-arg", action="append", default=[])
    p.add_argument("--results", nargs="*", default=[])
    p.add_argument("--out")
    args = p.parse_args()
    if args.work and not args.genesis:
        args.genesis = os.path.join(args.work, "genesis.json")
    {"generate": cmd_generate, "init": cmd_init, "build": cmd_build, "replay": cmd_replay, "analyze": cmd_analyze}[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
