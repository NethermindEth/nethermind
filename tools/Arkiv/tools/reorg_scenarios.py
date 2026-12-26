#!/usr/bin/env python3
"""reorg_scenarios.py BUILDER NODE... [--scenarios late,flip,burst,deep] [--timeout 1800] [--report FILE]

A consensus-layer mock that puts execution clients through the forks arkiv#287 describes, from their common head:

  late   a block, then a competing one at its height that wins (a late block replaced); the chain goes on from it
  flip   the same two blocks, but forkchoice goes back to the first, and the chain goes on from that one
  burst  six blocks at one height (a signing stall releasing them at once), forkchoice through each, then a child
  deep   two blocks, then a competing two-block branch from their parent that wins (a two-block reorg)

Each NODE is name=rpc_url,engine_url; BUILDER names the node that builds the payloads (forkchoiceUpdatedV3 with
attributes, then getPayloadV4) and must be one of them. The nodes that are not stuck get the same sequence of target
states: the same payloads (engine_newPayloadV4) and forkchoice heads, with safe and finalized at the scenario's
starting head, the common ancestor of every branch it builds, so no node is told a block is final that a later step
abandons. Only the builder gets payload attributes; the other nodes get that forkchoice without them. How often a
node's forkchoice is sent again depends on when its own head reaches the target, so the number of calls differs
between nodes. A step is done for a node when its head is the block forkchoice named; the time that took is reported,
and a node that has not shown it by --timeout is reported stuck and skips the later steps. --timeout is an acceptance
deadline on the monotonic clock: only a head seen before it counts. It is not a bound on the elapsed time: every call
made while polling gets the time that remains as its socket timeout, with a floor of 0.1 s, but a socket timeout
covers each blocking socket operation, not the whole call, so name resolution, connecting, a slow or trickling server
and scheduling can make a step end later. Building a payload and submitting payloads use their own timeouts. A
scenario that cannot go on (a node stopped answering while a payload was built or a starting head read: the builder,
say) stops the run there. Once the nodes' common head has been read, the report holds the steps run so far, stuck
nodes included: it is written when the scenarios have run or one stopped, before the final heads are read; a final
head that cannot be read is reported in the result summary. The exit code is 1 when a node got stuck in a requested
step, a scenario stopped, or a final head could not be read. JWT is the shared secret's file (env JWT, default
jwt.hex), read once the arguments are parsed, so --help needs no file.
"""
import argparse, base64, hashlib, hmac, json, os, sys, time, urllib.request

SECRET = None  # read by main() once the arguments are parsed (so --help needs no file), or at the first engine call


def load_secret():
    """The shared secret from JWT's file (env JWT, default jwt.hex)."""
    return bytes.fromhex(open(os.environ.get("JWT", "jwt.hex")).read().strip().removeprefix("0x"))


def jwt():
    global SECRET
    if SECRET is None:
        SECRET = load_secret()
    enc = lambda b: base64.urlsafe_b64encode(b).rstrip(b"=")
    h, p = enc(b'{"alg":"HS256","typ":"JWT"}'), enc(json.dumps({"iat": int(time.time())}).encode())
    return (h + b"." + p + b"." + enc(hmac.new(SECRET, h + b"." + p, hashlib.sha256).digest())).decode()


def rpc(url, method, *params, auth=False, timeout=60):
    req = urllib.request.Request(url, json.dumps({"jsonrpc": "2.0", "id": 1, "method": method, "params": list(params)}).encode(),
                                 {"content-type": "application/json", **({"authorization": "Bearer " + jwt()} if auth else {})})
    r = json.load(urllib.request.urlopen(req, timeout=timeout))
    if "error" in r: raise RuntimeError(f"{method}: {r['error']}")
    return r["result"]


class Node:
    def __init__(self, spec):
        self.name, urls = spec.split("=", 1)
        self.rpc, self.engine = urls.split(",")
        self.stuck = None

    def head(self, timeout=60):
        return rpc(self.rpc, "eth_getBlockByNumber", "latest", False, timeout=timeout)


ROOT = "0x" + "22" * 32
randao = iter(range(1, 1 << 30))


def build(builder, nodes, parent, finalized, timeout, offset=2):
    """A payload on `parent` from the builder; a fresh prevRandao each time, so every build is a distinct block. The
    other nodes get the same forkchoice (their head is `parent` already, so it moves nothing)."""
    attrs = {"timestamp": hex(int(parent["timestamp"], 16) + offset), "prevRandao": "0x" + f"{next(randao):064x}",
             "suggestedFeeRecipient": "0x" + "c0" * 20, "withdrawals": [], "parentBeaconBlockRoot": ROOT}
    state = {"headBlockHash": parent["hash"], "safeBlockHash": finalized, "finalizedBlockHash": finalized}
    for node in nodes:
        if node is not builder and not node.stuck:
            try:
                rpc(node.engine, "engine_forkchoiceUpdatedV3", state, None, auth=True, timeout=timeout)
            except Exception as e:
                print(f"  {node.name:12s} forkchoice {parent['hash'][:10]} before a build: error: {e}", flush=True)
    payload_id = rpc(builder.engine, "engine_forkchoiceUpdatedV3", state, attrs, auth=True, timeout=timeout)["payloadId"]
    time.sleep(0.5)
    built = rpc(builder.engine, "engine_getPayloadV4", payload_id, auth=True)
    p = built["executionPayload"]
    p["_requests"] = built.get("executionRequests", [])
    p["hash"] = p["blockHash"]
    return p


def new_payload(node, p):
    body = {k: v for k, v in p.items() if not k.startswith("_") and k != "hash"}
    t = time.time()
    try:
        s = rpc(node.engine, "engine_newPayloadV4", body, [], ROOT, p["_requests"], auth=True, timeout=1800)
        status = s["status"] + (f" ({s['validationError']})" if s.get("validationError") else "")
    except Exception as e:
        status = f"error: {e}"
    return status, time.time() - t


def forkchoice(node, head_hash, finalized, timeout, slot=2.0):
    """Forkchoice to `head_hash`, sent again every slot as a consensus client does, until the node's head is that block.
    Nethermind answers newPayload SYNCING when processing takes longer than its timeout, and a forkchoice that arrives
    before the block is processed does not wait for it. `timeout` is an acceptance deadline on the monotonic clock: a
    head seen after it does not count as reached. Each call gets the time that remains as its socket timeout, with a
    floor of 0.1 s; that bounds each blocking socket operation, not the call, so the step can end later than the
    deadline (name resolution, connecting, a slow server, scheduling)."""
    t = time.monotonic()
    elapsed = lambda: time.monotonic() - t
    left = lambda: max(0.1, timeout - elapsed())
    status, sent = None, None
    while elapsed() < timeout:
        if sent is None or time.monotonic() - sent >= slot:
            sent = time.monotonic()
            try:
                f = rpc(node.engine, "engine_forkchoiceUpdatedV3",
                        {"headBlockHash": head_hash, "safeBlockHash": finalized, "finalizedBlockHash": finalized}, None, auth=True, timeout=left())
                status = status or f["payloadStatus"]["status"]
            except Exception as e:
                status = status or f"error: {e}"
        if elapsed() >= timeout:
            break
        try:
            there = node.head(timeout=left())["hash"] == head_hash
        except Exception:
            there = False
        if elapsed() >= timeout:
            break  # the answer came after the deadline
        if there:
            return status, elapsed(), True
        time.sleep(max(0.0, min(0.2, timeout - elapsed())))
    return status, elapsed(), False


def step(nodes, label, payloads, head_hash, finalized, timeout, log):
    """Every node gets `payloads` (newPayload each) and then forkchoice to `head_hash`."""
    for node in nodes:
        if node.stuck: continue
        parts = []
        for p in payloads:
            status, took = new_payload(node, p)
            parts.append(f"newPayload #{int(p['blockNumber'], 16)} {p['hash'][:10]} {status} {took:.2f}s")
        status, took, there = forkchoice(node, head_hash, finalized, timeout)
        parts.append(f"forkchoice {head_hash[:10]} {status}, head there after {took:.2f}s" if there else f"forkchoice {head_hash[:10]} {status}, head NOT there after {took:.0f}s")
        if not there: node.stuck = label
        line = f"  {node.name:12s} {label}: " + "; ".join(parts)
        print(line, flush=True)
        log.append({"node": node.name, "step": label, "detail": parts, "reached": there, "seconds": took})


SCENARIOS = ("late", "flip", "burst", "deep")


def scenario(name, builder, nodes, timeout, log):
    base = builder.head()
    # Safe and finalized for every forkchoice of the scenario, the builder's included: the common ancestor.
    final = base["hash"]
    make = lambda parent, offset=2: build(builder, nodes, parent, final, timeout, offset)
    print(f"== {name} from #{int(base['number'], 16)} {base['hash'][:10]}", flush=True)
    if name in ("late", "flip"):
        a, b = make(base), make(base)
        step(nodes, "A", [a], a["hash"], final, timeout, log)
        step(nodes, "B (competes with A)", [b], b["hash"], final, timeout, log)
        winner = b if name == "late" else a
        if name == "flip": step(nodes, "back to A", [], a["hash"], final, timeout, log)
        child = make(winner)
        step(nodes, f"child of {'B' if winner is b else 'A'}", [child], child["hash"], final, timeout, log)
    elif name == "burst":
        siblings = [make(base) for _ in range(6)]
        for i, s in enumerate(siblings):
            step(nodes, f"sibling {i + 1}/6", [s], s["hash"], final, timeout, log)
        child = make(siblings[-1])
        step(nodes, "child of sibling 6", [child], child["hash"], final, timeout, log)
    elif name == "deep":
        # Both branches' first blocks are built over the base before either is imported. B2 is built once B1 is the
        # head, as a proposer on that branch would; that is a reorg on the builder too.
        a1, b1 = make(base), make(base, offset=4)
        step(nodes, "A1", [a1], a1["hash"], final, timeout, log)
        a2 = make(a1)
        step(nodes, "A2", [a2], a2["hash"], final, timeout, log)
        step(nodes, "B1 (competes with A1)", [b1], b1["hash"], final, timeout, log)
        b2 = make(b1)
        step(nodes, "B2 (B branch wins, 2-block reorg)", [b2], b2["hash"], final, timeout, log)


def main():
    ap = argparse.ArgumentParser(description="A consensus-layer mock that drives execution clients through tip reorgs.",
                                 epilog="A scenario that cannot go on (a node stopped answering while a payload was "
                                        "built or a starting head read) stops the run. The report needs the nodes' "
                                        "common head: once that has been read, the report holds the steps run so far "
                                        "and is written before the final heads are read. A final head that cannot be "
                                        "read is reported in the result summary. Exit 1: a node got stuck in a step, "
                                        "a scenario stopped, or a final head could not be read.")
    ap.add_argument("builder", help="the name of the node that builds the payloads")
    ap.add_argument("nodes", nargs="+", metavar="NODE", help="name=rpc_url,engine_url")
    ap.add_argument("--scenarios", default=",".join(SCENARIOS), help="comma-separated, from " + ", ".join(SCENARIOS))
    ap.add_argument("--timeout", type=float, default=1800, help="seconds a node may take to reach a step's head")
    ap.add_argument("--report", help="write the steps run so far as JSON to this file (see below)")
    args = ap.parse_intermixed_args()
    names = args.scenarios.split(",")
    if any(n not in SCENARIOS for n in names): ap.error(f"unknown scenario in {args.scenarios}; known: {', '.join(SCENARIOS)}")
    nodes = [Node(s) for s in args.nodes]
    builder = next((n for n in nodes if n.name == args.builder), None)
    if builder is None: ap.error(f"the builder {args.builder} is not one of the nodes")
    global SECRET
    SECRET = load_secret()  # before any call: a missing or unreadable file stops the run here
    timeout = args.timeout
    log = []
    heads = {n.name: n.head()["hash"] for n in nodes}
    if len(set(heads.values())) != 1: sys.exit(f"the nodes do not share a head: {heads}")
    problems = []
    try:
        for name in names:
            scenario(name, builder, nodes, timeout, log)
    except Exception as e:  # a node stopped answering where the scenario cannot go on (building, the starting head)
        problems.append(f"scenario {name} stopped: {type(e).__name__}: {e}")
        print(f"== {problems[-1]}", flush=True)
    if args.report:  # the steps run so far, before the final heads are asked for
        with open(args.report, "w") as f: json.dump(log, f, indent=1)
    print("== result", flush=True)
    for node in nodes:
        mark = f" STUCK since '{node.stuck}'" if node.stuck else ""
        try:
            head = node.head()
            print(f"  {node.name:12s} head #{int(head['number'], 16)} {head['hash'][:10]} root {head['stateRoot'][:10]}"
                  + mark, flush=True)
        except Exception as e:
            problems.append(f"{node.name}: no final head: {type(e).__name__}: {e}")
            print(f"  {node.name:12s} no final head ({type(e).__name__}: {e}){mark}", flush=True)
    stuck = [f"{n.name} since '{n.stuck}'" for n in nodes if n.stuck]
    if stuck:
        problems.insert(0, "stuck: " + ", ".join(stuck))
    if problems:
        sys.exit("; ".join(problems))


if __name__ == "__main__":
    main()
