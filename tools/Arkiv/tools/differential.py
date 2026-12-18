#!/usr/bin/env python3
"""differential.py --node URL [--reference URL] [--samples N] [--vectors samples.jsonl] [--no-live] [--seed S] [--out report.json]

Differential test of a Nethermind Arkiv node against the reference (the public Rabdi RPC, arkiv-reth):

  history  N random block heights in [1, the lower of the two heads]: the block (hashes and full transactions), every
           transaction's receipt, and eth_getLogs over a window from it. All historical on both sides.
  vectors  the ground truth tools/reference_sampler.sh recorded at the reference's head X, replayed against the node
           at block X: balances, nonces, entities, entity counts and query counts. The reference serves state at its
           head only, so this is how past state is checked.
  live     at a block X that is the reference's head and, with the same hash, a block whose state the node retains
           (its head, or with HoldHeadBlock the committed parent of the block it holds): balances, nonces,
           eth_getStorageAt, eth_getCode, arkiv_getEntity, entity counts and arkiv_query pages and counts. A slot in
           which either side's block at X has another hash after the calls (a reorg at that height) is discarded. The
           entityNonce view (eth_call) runs at the chain head only on the node, so it is compared only when the node's
           head is X too; while the node's head is another block hash (it holds the next block) it is counted as
           skipped. Block hashes (the pairing reads, the node's head before and after the chain-head calls, and the
           rereads at X) are used only when they are block hashes (0x and 64 hex digits), compared in lowercase, so
           two spellings of one hash are one block. Every call needs exactly one response for its id: a JSON-RPC 2.0
           response ("jsonrpc": "2.0") with exactly one of result and error, the error an error object with an integer
           code (not a boolean) and a string message. A reply member that is not a JSON object or whose id is not an
           integer answers nothing, and a call left without such a response (none, two, another version, both or
           neither) gets the client's own error saying why; so does an error of another shape, normalized to a
           diagnostic with a message ("invalid error: ..."). Such an error is a failure, never one of the call's answers
           (a vector's included), and never says that a side moved on: only an endpoint's error object (-32006 or "chain
           head only") does. A lookup of the node's head that gives no block hash (an error, no block, a malformed hash,
           or no answer after the RPC client's attempts) is retried with the slot, never taken for a held block; if no
           slot gets past it, the chain-head calls count as failed. A pairing read or reread at X that gives an error or
           a malformed hash (or a reference head without a block number), and a compared call at X, chain-head calls
           included, that gets no valid response on either side, leave the slot unresolved: it is retried, and if no
           slot gets past it the section fails. When the pairing reads recorded an error, a malformed hash or a
           reference head without a block number, the failure names the read ("the reference's head", say) and quotes
           the last such observation; a block that is absent (null) in every slot leaves only the failure saying that no
           block was found. A failure of the compared calls names the last such call (its side, method and request id)
           with the client's diagnosis, truncated, and the written report keeps it (see below). A result of another type
           than the call's, and any call but the starting heights and the node's head lookup that gets no answer after
           the RPC client's attempts (the reference's head read included), can still stop the tool without a report.
           --no-live skips the section.
  proofs   eth_getProof on the node for at most 30 (block, account) points whose balance the reference gave (the live
           block's and the vectors'), the highest block first, points at one height in the order they were found (a
           vector's block can be above the live block): the balance, and the nonce where the reference gave one,
           must be the reference's, and the account proof must be a non-empty list of hex-encoded nodes. The Merkle
           path itself is not verified. (The reference has no eth_getProof, and its account proofs would be against
           GolemDB's root.)

Fields compared are the consensus ones; presentation-only fields one client adds and the other does not are listed
separately, not counted as mismatches. A call that fails on either side, or a block or receipt either side lacks, is
counted as failed, never as compared, and so is a failed fetch of the blocks and receipts the live and proof checks take
their addresses and entities from. A recorded error is the reference's answer and is compared whole with the node's
answer (a node error against a recorded result fails). A vector call fails instead when its node reply holds no valid
response, or when its recorded response is not one: a JSON-RPC 2.0 response whose id is an integer no other entry of its
sample has, with exactly one of result and error, an error being an error object. For each request, the sampler writes
one entry per reply member whose id matches that request's id under jq equality, as it came (4.0 matches 4), so each
recorded member is checked. A member whose id matches no request (a string, an absent id, or one no request has) is not
written, and a request with no matching member has no entry and is not replayed. A query vector the node answers -32006
at a block below its head, as neither client keeps past query state, is counted as skipped. A starting head
(eth_blockNumber on either side) is decided by the first value that decodes, checked once: an error (the client's own
included) or a result that is not a minimal hex quantity (0x0, or 0x and a nonzero first digit) is a startup failure at
once. Transport errors and JSON decoder exceptions are retried within the RPC client's attempts, and are a startup
failure once they run out; Python's decoder takes NaN and Infinity, so such a reply is checked, not retried. No section
then runs, and the report is still written. The report holds at most 200 failure details (failed_count counts them all):
past that, the live section's own failures are kept and the others fill the remaining places in the order found. The
exit code is 1 when anything mismatched or failed, or when a section that ran (history, vectors when given, live unless
--no-live) compared nothing.
"""
import argparse, collections, concurrent.futures, json, random, re, subprocess, sys, time

REFERENCE = "https://rpc.rabdi.db-chain.testnet.arkiv.network"
ARKIV = "0x4400000000000000000000000000000000000044"
BLOCK_FIELDS = ["number", "hash", "parentHash", "sha3Uncles", "miner", "stateRoot", "transactionsRoot", "receiptsRoot",
                "logsBloom", "difficulty", "gasLimit", "gasUsed", "timestamp", "extraData", "mixHash", "nonce",
                "baseFeePerGas", "withdrawalsRoot", "blobGasUsed", "excessBlobGas", "parentBeaconBlockRoot", "requestsHash",
                "transactions", "withdrawals", "uncles"]
TX_FIELDS = ["hash", "type", "chainId", "nonce", "from", "to", "value", "gas", "maxFeePerGas", "maxPriorityFeePerGas",
             "gasPrice", "input", "accessList", "r", "s", "yParity", "v", "blockHash", "blockNumber", "transactionIndex"]
RECEIPT_FIELDS = ["transactionHash", "transactionIndex", "blockHash", "blockNumber", "from", "to", "cumulativeGasUsed",
                  "gasUsed", "effectiveGasPrice", "contractAddress", "logs", "logsBloom", "type", "status"]
LOG_FIELDS = ["address", "topics", "data", "blockNumber", "blockHash", "transactionHash", "transactionIndex", "logIndex", "removed"]
BLOCK_HASH = re.compile(r"0x[0-9a-fA-F]{64}")


class Rpc:
    def __init__(self, url, pace=0.0):
        self.url, self.pace, self.ids = url, pace, 0

    def batch(self, calls):
        out = []
        for i in range(0, len(calls), 50):
            chunk = calls[i:i + 50]
            body = [{"jsonrpc": "2.0", "id": self.ids + j, "method": m, "params": p} for j, (m, p) in enumerate(chunk)]
            self.ids += len(chunk)
            for attempt in range(8):
                try:
                    # curl as the transport: the public endpoint's edge refuses some HTTP stacks outright.
                    r = subprocess.run(["curl", "-sf", "-m", "120", "-X", "POST", "-H", "content-type: application/json",
                                        "--data-binary", "@-", self.url], input=json.dumps(body).encode(), capture_output=True, check=True)
                    res = json.loads(r.stdout)
                    break
                except Exception:
                    time.sleep(2 * (attempt + 1))
            else:
                raise RuntimeError(f"{self.url}: batch failed")
            # A member that is not a JSON object, or whose id is not an integer, answers nothing.
            by_id = {r["id"]: r for r in res if isinstance(r, dict) and type(r.get("id")) is int} if isinstance(res, list) else {}
            # by_id keeps the last of two responses for one id; the count tells lone_answer there was more than one.
            answers = collections.Counter(r["id"] for r in res if isinstance(r, dict) and type(r.get("id")) is int) if isinstance(res, list) else {}
            # A response that does not say it is JSON-RPC 2.0 ("jsonrpc": "2.0") is no endpoint answer: its call gets
            # the client's own error, whatever else answers that id.
            off_version = {}
            for r in res if isinstance(res, list) else []:
                if isinstance(r, dict) and type(r.get("id")) is int and r.get("jsonrpc") != "2.0":
                    off_version.setdefault(r["id"], r)
            for b in body:
                a = (Unanswered(error={"message": f"not a JSON-RPC 2.0 response: {json.dumps(off_version[b['id']])[:200]}"})
                     if b["id"] in off_version else lone_answer(b["id"], by_id, answers, res))
                if isinstance(a, Unanswered):
                    a.request = (b["method"], b["id"])  # what was asked, for the live section's diagnostic
                out.append(a)
            if self.pace:
                time.sleep(self.pace)
        return out

    def call(self, method, params):
        return self.batch([(method, params)])[0]


class Unanswered(dict):
    """What a call gets when the reply holds no valid response for it: an error, as every caller expects, but the
    client's own diagnosis rather than the endpoint's answer, so its text (which quotes the reply) never counts as
    anything the endpoint said (see `moved`), nor is compared as its answer (see `vectors`). Rpc.batch sets `request`
    to the (method, id) it was asked."""


def endpoint_error(e):
    """Whether `e` is a JSON-RPC 2.0 error object: an object with an integer code (not a bool) and a string message."""
    return isinstance(e, dict) and type(e.get("code")) is int and isinstance(e.get("message"), str)


def lone_answer(rid, by_id, answers, res):
    """The response to request `rid` when `res` holds one response for its id with exactly one of result and error, an
    error being an error object: an integer code (bool excluded) and a string message (JSON-RPC 2.0). Otherwise an
    Unanswered error saying what was wrong: no response, more than one, both or neither, or, for an error of another
    shape, a diagnostic normalized from it ("invalid error: ..."). So no caller takes one of two answers, a result that
    came with an error, or an error whose shape can break error handling. Rpc.batch checks the response's version
    ("jsonrpc": "2.0") before it asks here."""
    r = by_id.get(rid)
    if r is None:
        return Unanswered(error={"message": f"no response: {json.dumps(res)[:200]}"})
    if answers[rid] > 1:
        return Unanswered(error={"message": f"{answers[rid]} responses for one request: {json.dumps(res)[:200]}"})
    if ("result" in r) == ("error" in r):
        return Unanswered(error={"message": f"not exactly one of result and error: {json.dumps(r)[:200]}"})
    if "error" in r and not endpoint_error(r["error"]):
        return Unanswered(error={"message": f"invalid error: {json.dumps(r['error'])[:200]}"})
    return r


def recorded_answers(calls):
    """Each recorded call's reference response taken as Rpc.batch takes a reply member (recorded_answer), the sample's
    members counted per id as Rpc.batch counts a reply's: an object whose id is an integer (bool excluded)."""
    ids = collections.Counter(c["response"]["id"] for c in calls
                              if isinstance(c.get("response"), dict) and type(c["response"].get("id")) is int)
    return [recorded_answer(c.get("response"), ids) for c in calls]


def recorded_answer(response, ids):
    """A vector's recorded reference response taken as Rpc.batch takes a reply member: the response when it is a JSON
    object, a JSON-RPC 2.0 response ("jsonrpc": "2.0") whose id is an integer (bool excluded) and no other member of
    its sample has (`ids` counts them), with exactly one of result and error, an error being an error object.
    Otherwise an Unanswered error saying why (another version, an invalid response id, or lone_answer's diagnoses), so
    the call fails on the reference's side. The id is checked before anything is keyed on it."""
    if not isinstance(response, dict) or response.get("jsonrpc") != "2.0":
        return Unanswered(error={"message": f"not a JSON-RPC 2.0 response: {json.dumps(response)[:200]}"})
    rid = response.get("id")
    if type(rid) is not int:
        return Unanswered(error={"message": f"invalid response id: {json.dumps(rid)[:200]}"})
    return lone_answer(rid, {rid: response}, ids, [response])


def moved(rs):
    """Whether a side said it no longer serves state at the block asked: an endpoint's error object with code -32006
    or the plugin's "chain head only" text. The live section asks only of replies with no Unanswered member (see
    `ambiguous` there), so the text searched is the endpoint's, never a reply quoted in the client's own error."""
    return any("error" in r and (r["error"]["code"] == -32006 or "chain head only" in json.dumps(r["error"])) for r in rs)


def block_hash(block):
    """The block's hash in lowercase when `block` is a block whose hash is a block hash (0x and 64 hex digits), else
    None. Lowercase, so two spellings of one hash compare equal."""
    h = block.get("hash") if isinstance(block, dict) else None
    return h.lower() if isinstance(h, str) and BLOCK_HASH.fullmatch(h) else None


def pick(obj, fields):
    return {f: obj.get(f) for f in fields if obj is not None and f in obj}


def norm_block(b, full):
    if b is None:
        return None
    out = pick(b, BLOCK_FIELDS)
    if full:
        out["transactions"] = [pick(t, TX_FIELDS) for t in b.get("transactions", [])]
    return out


def norm_receipt(r):
    if r is None:
        return None
    out = pick(r, RECEIPT_FIELDS)
    out["logs"] = [pick(l, LOG_FIELDS) for l in r.get("logs", [])]
    return out


def extra_fields(a, b):
    if not isinstance(a, dict) or not isinstance(b, dict):
        return set(), set()
    return set(a) - set(b), set(b) - set(a)


def diff(a, b, path=""):
    """First differences between two JSON values, as (path, node, reference)."""
    if type(a) != type(b):
        return [(path, a, b)]
    if isinstance(a, dict):
        out = []
        for k in sorted(set(a) | set(b)):
            if k not in a or k not in b:
                out.append((f"{path}.{k}", a.get(k, "<absent>"), b.get(k, "<absent>")))
            else:
                out.extend(diff(a[k], b[k], f"{path}.{k}"))
        return out
    if isinstance(a, list):
        if len(a) != len(b):
            return [(f"{path}.length", len(a), len(b))]
        return [d for i, (x, y) in enumerate(zip(a, b)) for d in diff(x, y, f"{path}[{i}]")]
    if isinstance(a, str) and isinstance(b, str) and a.startswith("0x") and b.startswith("0x"):
        return [] if a.lower() == b.lower() else [(path, a, b)]
    return [] if a == b else [(path, a, b)]


def section(kind):
    head = kind.split(":")[0]
    return ("vectors" if head in ("vector", "vectors") else "live" if head == "live" else "startup" if head == "startup"
            else "proofs" if kind.startswith("eth_getProof") else "history")


class Report:
    def __init__(self):
        self.checks, self.mismatches, self.extras, self.reference_findings, self.unavailable = {}, [], {}, {}, {}
        self.failed, self.failures, self.skipped = {}, [], {}

    def compare(self, kind, label, node, ref):
        self.checks[kind] = self.checks.get(kind, 0) + 1
        d = diff(node, ref)
        if d:
            self.mismatches.append({"kind": kind, "at": label, "differences": d[:5]})
        return not d

    def fail(self, kind, label, reason):
        self.failed[kind] = self.failed.get(kind, 0) + 1
        self.failures.append({"kind": kind, "at": label, "reason": reason})

    def skip(self, kind, reason):
        self.skipped.setdefault(kind, {}).setdefault(reason, 0)
        self.skipped[kind][reason] += 1

    def compare_calls(self, kind, label, node_response, ref_response, norm=lambda r: r, required=True):
        """Compares the results of one call on both sides. An error on either side is a failure, and so is a null
        result where one is `required` (a block or receipt both must have): neither is compared."""
        reasons = {}
        for side, r in (("node", node_response), ("reference", ref_response)):
            if "error" in r or "result" not in r:
                reasons[side] = r.get("error", "no result")
            elif required and r["result"] is None:
                reasons[side] = "null result"
        if reasons:
            self.fail(kind, label, reasons)
            return False
        return self.compare(kind, label, norm(node_response["result"]), norm(ref_response["result"]))

    def sections(self):
        out = {}
        for counts, key in ((self.checks, "compared"), (self.failed, "failed")):
            for kind, n in counts.items():
                s = out.setdefault(section(kind), {"compared": 0, "mismatched": 0, "failed": 0, "skipped": 0})
                s[key] += n
        for m in self.mismatches:
            out[section(m["kind"])]["mismatched"] += 1
        for kind, reasons in self.skipped.items():
            out.setdefault(section(kind), {"compared": 0, "mismatched": 0, "failed": 0, "skipped": 0})["skipped"] += sum(reasons.values())
        return out

    def note_extra(self, kind, node_raw, ref_raw):
        only_node, only_ref = extra_fields(node_raw, ref_raw)
        if only_node or only_ref:
            e = self.extras.setdefault(kind, {"node_only": set(), "reference_only": set()})
            e["node_only"] |= only_node
            e["reference_only"] |= only_ref


def history(node, ref, report, heights, top):
    calls = [("eth_getBlockByNumber", [hex(h), True]) for h in heights]
    nb, rb = node.batch(calls), ref.batch(calls)
    tx_hashes = []
    for h, a, b in zip(heights, nb, rb):
        report.note_extra("block", a.get("result"), b.get("result"))
        report.compare_calls("eth_getBlockByNumber(full)", h, a, b, lambda r: norm_block(r, True))
        tx_hashes += [t["hash"] for t in (b.get("result") or {}).get("transactions", [])]
    calls = [("eth_getBlockByNumber", [hex(h), False]) for h in heights]
    for h, a, b in zip(heights, node.batch(calls), ref.batch(calls)):
        report.compare_calls("eth_getBlockByNumber", h, a, b, lambda r: norm_block(r, False))
    calls = [("eth_getTransactionReceipt", [t]) for t in tx_hashes]
    for t, a, b in zip(tx_hashes, node.batch(calls), ref.batch(calls)):
        report.note_extra("receipt", a.get("result"), b.get("result"))
        report.compare_calls("eth_getTransactionReceipt", t, a, b, norm_receipt)
    # The reference's eth_getLogs fails ("golemdb segment_range_of(transactions): NotImplemented"), so the node's
    # eth_getLogs is checked against the logs of the reference's own receipts for every block of the window. A window
    # whose expected logs the reference cannot give in full, or whose eth_getLogs the node fails, is a failure.
    windows = heights[: max(1, len(heights) // 4)]
    reference_logs_error = None
    for h in windows:
        span = list(range(h, min(h + 15, top) + 1))
        flt = {"fromBlock": hex(span[0]), "toBlock": hex(span[-1]), "address": ARKIV}
        blocks = ref.batch([("eth_getBlockByNumber", [hex(n), False]) for n in span])
        receipts = ref.batch([("eth_getTransactionReceipt", [t]) for b in blocks for t in (b.get("result") or {}).get("transactions", [])])
        missing = [r.get("error", "null result") for r in blocks + receipts if r.get("result") is None]
        if missing:
            report.fail("eth_getLogs", flt["fromBlock"], {"reference": missing[0], "calls_without_result": len(missing)})
            continue
        expected = [pick(l, LOG_FIELDS) for r in receipts for l in r["result"].get("logs", []) if l["address"].lower() == ARKIV]
        got = node.call("eth_getLogs", [flt])
        if "error" in got or not isinstance(got.get("result"), list):
            report.fail("eth_getLogs", flt["fromBlock"], {"node": got.get("error", got.get("result"))})
        else:
            report.compare("eth_getLogs", flt["fromBlock"], [pick(l, LOG_FIELDS) for l in got["result"]], expected)
        if reference_logs_error is None:
            reference_logs_error = ref.call("eth_getLogs", [flt]).get("error")
    report.reference_findings["eth_getLogs"] = reference_logs_error


def vectors(node, report, path, node_head, accounts):
    """Replays the samples the node has reached; adds the (block, address) -> balance / nonce the reference gave to
    `accounts`, for the proof check. A call whose node reply holds no valid response for it, or whose recorded response
    is not one (recorded_answer: its id included, and unique in the sample), fails; it is neither compared nor
    skipped. Each recorded member is checked, not the batch it came from: the sampler writes no entry for a request
    the reference left unanswered, so such a request is not replayed."""
    used = 0
    for line in open(path):
        sample = json.loads(line)
        if sample["block"] > node_head:
            report.skip("vector", "past the node's head")
            continue
        used += 1
        calls = [(c["method"], c["params"]) for c in sample["calls"]]
        for c, a, recorded in zip(sample["calls"], node.batch(calls), recorded_answers(sample["calls"])):
            kind, label = f"vector:{c['method']}", f"{sample['block']}:{json.dumps(c['params'])[:80]}"
            # Only endpoint answers are compared or skipped. A call the node left without one valid response, or whose
            # recorded response is not one (the sampler keeps the reference's reply as it came), fails: the client's
            # own diagnosis (Unanswered) is never an answer, though it may read like the other side's. This comes before
            # the -32006 skip below, so a past-block skip never hides an unusable recorded response.
            if isinstance(a, Unanswered) or isinstance(recorded, Unanswered):
                report.fail(kind, label, {side: r["error"] for side, r in (("node", a), ("reference", recorded))
                                          if isinstance(r, Unanswered)})
                continue
            expected = recorded.get("result", recorded.get("error"))
            got = a.get("result", a.get("error"))
            # Query results at a past block: neither client keeps them (GolemDB v1.0.0 reads at its head only). The
            # reference answered because the block was its head then; the node answers -32006 as the reference does
            # now. Counted apart: a capability neither has, not a divergence. A sample at the node's head is not a
            # past block: there -32006 is the node's failure.
            if (c["method"] in ("arkiv_query", "arkiv_getEntityCount") and sample["block"] < node_head
                    and "error" in a and isinstance(got, dict) and got.get("code") == -32006):
                report.unavailable[c["method"]] = report.unavailable.get(c["method"], 0) + 1
                report.skip(kind, "-32006 at a past block, as on the reference")
                continue
            # A recorded error is the reference's answer and is compared as one; a node error against a recorded
            # result is a failure.
            if "error" in a and "error" not in c["response"]:
                report.fail(kind, label, {"node": a["error"]})
                continue
            # Block fields are picked from two results only: an error object is compared whole, so two different
            # errors never normalize to the same empty block.
            if c["method"] == "eth_getBlockByNumber" and "error" not in a and "error" not in c["response"]:
                expected, got = norm_block(expected, False), norm_block(got, False)
            report.compare(kind, label, got, expected)
            if c["method"] in ("eth_getBalance", "eth_getTransactionCount") and "result" in c["response"]:
                field = "balance" if c["method"] == "eth_getBalance" else "nonce"
                accounts.setdefault((sample["block"], c["params"][0].lower()), {})[field] = c["response"]["result"]
    return used


def live(node, ref, report, addresses, entity_keys, accounts):
    """Head to head at one block X, the reference's head. Both answer arkiv_query only at the block whose state they
    retain: the reference at its head, the node at its head or, while it holds its head block (HoldHeadBlock), at that
    block's committed parent. Rabdi moves every 2 s, so a slot is used when the node has the reference's head block
    (the same hash at X), and one batch of at most 50 calls both can serve at X goes to each; a slot in which either
    does not answer state at X (-32006 / "chain head only": it moved on, or the node holds X) is retried, and so is one
    in which either side's block at X has another hash after the batch (a reorg at that height: the answers may mix
    two blocks). The node serves eth_call at its chain head only (an explicit call at the parent of a held block is
    refused), so the entityNonce view is called separately, and compared only when the node's head is X as well, both
    executing it over block X; while the node holds the next block it is counted as skipped. Every block hash the
    section reads (the reference's head and the node's block at its number, the node's head before and after the
    chain-head calls, both sides' block at X after the calls) is used only when it is a block hash (0x and 64 hex
    digits), in lowercase, so a different spelling of X's hash is X, and only from a reply that is the one valid
    response for its call's id (Rpc.batch makes anything else an Unanswered error). Only such a hash other than X's in
    the node's head reply is evidence of a head other than X; a lookup that gives anything else (an error, no block, a
    hash that is not a block hash, or no answer after the RPC client's own attempts) is a failed lookup: the slot is
    retried, and if no slot gets past it the chain-head calls are counted as failed and the report is still written.
    An error or a malformed hash in the other block reads retries the slot as well, and so does a compared call, a
    chain-head call included, that got an Unanswered error on either side: it is neither compared nor skipped, as only
    an endpoint's error object can say that a side moved on. Each is recorded as a failure of the section if no slot
    gets past it. Adds the balances and nonces the reference gave at X to `accounts`, for the proof check."""
    unpaced = Rpc(ref.url)
    lookup_failures = []  # the node's head lookups that gave no block hash
    unusable = []  # pairing and reread observations that gave an error or a malformed block hash
    unanswered = []  # slots in which a compared call got no valid response on either side

    def ambiguous(what, node_replies, ref_replies):
        """Whether a compared call got no valid response (Unanswered) on either side: the slot is then unresolved and
        retried, never compared, skipped or taken for a side that moved on. `unanswered` records the last such call
        (the node's in batch order, then the reference's): the client's diagnosis, truncated, then its side, method
        and request id."""
        bad = [(side, r) for side, rs in (("node", node_replies), ("reference", ref_replies))
               for r in rs if isinstance(r, Unanswered)]
        if bad:
            side, r = bad[-1]
            method, rid = getattr(r, "request", ("a call", None))
            unanswered.append(f"{what}: {r['error']['message'][:160]} (the {side}'s {method}, request id {rid})")
        return bool(bad)

    def observed(block, what):
        """`block`'s hash in lowercase (block_hash); None when there is no block, or when its hash is not a block hash
        (that one is recorded in `unusable`): either way the caller retries the slot."""
        h = block_hash(block)
        if h is None and block is not None:
            got = block.get("hash") if isinstance(block, dict) else block
            unusable.append(f"{what}: not a block hash: {json.dumps(got)[:80]}")
        return h

    def block_at(rpc, at, what):
        """`rpc`'s block `at`, or None. A reply with an error (an endpoint's error, or the Unanswered one Rpc.batch
        gives a call without one valid response) is no observation: it is recorded in `unusable`, and the caller
        retries the slot, as for a malformed hash."""
        r = rpc.call("eth_getBlockByNumber", [at, False])
        if "error" in r:
            unusable.append(f"{what}: an error: {json.dumps(r['error'])[:120]}")
            return None
        return r.get("result")

    def hash_at(rpc, at, what):
        return observed(block_at(rpc, at, what), what)

    def node_tip():
        """The node's head hash in lowercase, or None when the lookup failed (recorded in `lookup_failures`)."""
        try:
            r = node.call("eth_getBlockByNumber", ["latest", False])
        except RuntimeError as e:  # the transport gave up after its attempts
            lookup_failures.append(f"no answer: {e}")
            return None
        block = r.get("result")
        h = block_hash(block) if "error" not in r else None
        if h is not None:
            return h
        got = block.get("hash") if isinstance(block, dict) else None
        lookup_failures.append(r.get("error") or ("no head block" if not isinstance(block, dict) else f"not a block hash: {json.dumps(got)[:80]}"))
        return None

    def both(calls):
        # Both at once: a full entity count takes ~1 s on either client, and the slot is 2 s.
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            fn, fr = pool.submit(node.batch, calls), pool.submit(unpaced.batch, calls)
            return fn.result(), fr.result()

    for attempt in range(60):
        head = block_at(unpaced, "latest", "the reference's head")
        x_hash = observed(head, "the reference's head")
        hx = head.get("number") if x_hash else None
        if x_hash and not (isinstance(hx, str) and re.fullmatch(r"0x[0-9a-fA-F]+", hx)):
            unusable.append(f"the reference's head: not a block number: {json.dumps(hx)[:40]}")
            x_hash = None
        mine = block_at(node, hx, "the node's block at the reference's head") if x_hash else None
        if x_hash is None or observed(mine, "the node's block at the reference's head") != x_hash:
            time.sleep(0.2)
            continue
        x = int(hx, 16)
        calls = []
        for a in addresses[:6]:
            calls += [("eth_getBalance", [a, hx]), ("eth_getTransactionCount", [a, hx]),
                      ("eth_getStorageAt", [a, "0x0", hx]), ("eth_getCode", [a, hx])]
        for k in entity_keys[:6]:
            calls.append(("arkiv_getEntity", [k, x]))
        calls += [("arkiv_getEntityCount", [{"block": x}]), ("arkiv_query", ["*", {"atBlock": hx, "select": {"count": True}}]),
                  ("arkiv_query", ["*", {"atBlock": hx, "limit": "0x14", "select": {"key": True, "owner": True, "expiresAt": True, "attributes": True}}])]
        tip = [("eth_call", [{"to": ARKIV, "data": entity_nonce_calldata(a)}, hx]) for a in addresses[:6]]
        na, ra = both(calls)
        if ambiguous("the calls at X", na, ra) or moved(na) or moved(ra):
            time.sleep(0.2)
            continue
        nt = rt = None
        before = node_tip()
        if before is None:
            time.sleep(0.2)
            continue
        if before != x_hash:
            tip_skipped = "chain-head call: the node's head is past the paired block (it holds the next one)"
        else:
            nt, rt = both(tip)
            tip_skipped = "chain-head call: a side moved on during it"
            if ambiguous("the chain-head calls", nt, rt):
                time.sleep(0.2)
                continue
            after = node_tip()
            if after is None:
                time.sleep(0.2)
                continue
            if moved(nt) or moved(rt) or after != x_hash:
                nt = rt = None
        if hash_at(node, hx, "the node's block at X after the calls") != x_hash \
                or hash_at(unpaced, hx, "the reference's block at X after the calls") != x_hash:
            time.sleep(0.2)
            continue
        for (m, p), a, b in zip(calls, na, ra):
            report.compare_calls(f"live:{m}", f"{x}:{json.dumps(p)[:80]}", a, b, required=False)
            if m in ("eth_getBalance", "eth_getTransactionCount") and "result" in b:
                accounts.setdefault((x, p[0].lower()), {})["balance" if m == "eth_getBalance" else "nonce"] = b["result"]
        for (m, p), a, b in zip(tip, nt or [None] * len(tip), rt or [None] * len(tip)):
            if a is None:
                report.skip(f"live:{m}", tip_skipped)
            else:
                report.compare_calls(f"live:{m}", f"{x}:{json.dumps(p)[:80]}", a, b, required=False)
        return x
    if lookup_failures:
        report.fail("live:eth_call", None, {"node": f"the lookup of the node's head failed {len(lookup_failures)} times "
                                                   f"(last: {lookup_failures[-1]}); the chain-head calls were never compared"})
    if unusable:
        report.fail("live", None, f"{len(unusable)} block reads at the paired height gave no usable block hash (last: "
                                  f"{unusable[-1]}); no slot was compared")
    if unanswered:
        report.fail("live", None, f"{len(unanswered)} slots had a compared call without one valid response (last: "
                                  f"{unanswered[-1]}); no slot was compared")
    return None


# `cast sig 'entityNonce(address)'`, as arkiv-bindings documents it.
ENTITY_NONCE_SELECTOR = "36917bfd"


def entity_nonce_calldata(address):
    return "0x" + ENTITY_NONCE_SELECTOR + "0" * 24 + address[2:].lower()


def encoded_nodes(proof):
    """A non-empty list of hex-encoded byte strings: the shape of an account proof, not a check of its Merkle path."""
    return isinstance(proof, list) and bool(proof) and all(isinstance(n, str) and re.fullmatch(r"0x(?:[0-9a-fA-F]{2})+", n) for n in proof)


def proofs(node, report, accounts, limit=30):
    """The node's eth_getProof for at most `limit` (block, account) points whose balance the reference gave, the
    highest block first (points at one height keep the order they were found in; a vector's block can be above the
    live block): the
    proof's balance must be the reference's, its nonce too where the reference gave one, and its accountProof must be
    a non-empty list of hex-encoded nodes (an absent account has one too: the path that shows it absent). The Merkle
    path is not verified against a state root."""
    points = sorted(((b, a, v) for (b, a), v in accounts.items() if "balance" in v), key=lambda p: -p[0])[:limit]
    for block, address, ref in points:
        label = f"{block}:{address}"
        r = node.call("eth_getProof", [address, [], hex(block)])
        p = r.get("result")
        if "error" in r or not isinstance(p, dict):
            report.fail("eth_getProof", label, {"node": r.get("error", "null result")})
        elif not p.get("accountProof") or "balance" not in p or not encoded_nodes(p["accountProof"]):
            report.fail("eth_getProof", label, {"node": "no account proof" if not p.get("accountProof") else "no balance"
                                                if "balance" not in p else "account proof is not a list of encoded nodes"})
        else:
            report.compare("eth_getProof(balance)", label, p["balance"], ref["balance"])
            if "nonce" in ref:
                report.compare("eth_getProof(nonce)", label, p.get("nonce"), ref["nonce"])
    return len(points)


def written_failures(failures, cap=200):
    """The failure details the report holds (failed_count counts them all): every one up to `cap`. Past it, the live
    section's own failures are kept (kind "live", the section's summaries, and "live:<method>", the head lookup and the
    calls at the one compared block: a few dozen at most), and the others fill the remaining places in the order they
    were found. History and discovery failures can precede the live ones; proof failures and the final section checks
    follow them. The details written keep the order found."""
    if len(failures) <= cap:
        return failures
    live = [f["kind"] == "live" or f["kind"].startswith("live:") for f in failures]
    kept = [f for f, own in zip(failures, live) if own][-cap:]
    kept += [f for f, own in zip(failures, live) if not own][:cap - len(kept)]
    kept_ids = {id(f) for f in kept}
    return [f for f in failures if id(f) in kept_ids]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--node", required=True)
    ap.add_argument("--reference", default=REFERENCE)
    ap.add_argument("--samples", type=int, default=200)
    ap.add_argument("--vectors")
    ap.add_argument("--seed", type=int, default=7)
    ap.add_argument("--no-live", action="store_true", help="skip the live section (and the proofs at its block)")
    ap.add_argument("--out")
    args = ap.parse_args()
    node, ref = Rpc(args.node), Rpc(args.reference, pace=0.2)
    rng = random.Random(args.seed)
    report = Report()

    started = time.time()
    node_head, ref_head = start_height(node, "node", report), start_height(ref, "reference", report)
    heights, used_vectors, live_block, proof_points = [], 0, None, 0
    if node_head is not None and ref_head is not None:
        heights, used_vectors, live_block, proof_points = sections_run(node, ref, report, args, rng, node_head, ref_head)
    result = {
        "node": args.node, "reference": args.reference, "node_head": node_head, "reference_head": ref_head,
        "random_heights": len(heights), "seed": args.seed, "vectors_replayed": used_vectors, "live_block": live_block,
        "proof_accounts": proof_points, "sections": report.sections(),
        "checks": report.checks, "mismatch_count": len(report.mismatches), "mismatches": report.mismatches[:200],
        "failed": report.failed, "failed_count": len(report.failures), "failures": written_failures(report.failures),
        "skipped": report.skipped,
        "reference_errors": report.reference_findings,
        "historical_queries_unavailable_on_both": report.unavailable,
        "presentation_fields": {k: {kk: sorted(vv) for kk, vv in v.items()} for k, v in report.extras.items()},
        "seconds": round(time.time() - started, 1),
    }
    text = json.dumps(result, indent=2, default=str)
    if args.out:
        open(args.out, "w").write(text)
    print(json.dumps({k: result[k] for k in ("node_head", "reference_head", "random_heights", "vectors_replayed", "live_block",
                                             "proof_accounts", "sections", "mismatch_count", "failed_count")}, indent=1))
    sys.exit(1 if report.mismatches or report.failures else 0)


def start_height(rpc, side, report):
    """`rpc`'s head number from eth_blockNumber, or None after recording a startup failure. The first value that decodes
    is checked once, without a retry: an error (the client's own included, such as two responses or another version) or
    a result that is not a minimal hex quantity (0x0, or 0x and a nonzero hex digit first: "0x01" is not one) fails. A
    transport error or a JSON decoder exception is retried within the RPC client's attempts, and failing them all fails
    too (Python's decoder takes NaN and Infinity: such a reply is checked, not retried). The sections then do not run,
    and the report is still written."""
    try:
        r = rpc.call("eth_blockNumber", [])
    except RuntimeError as e:  # the transport gave up after its attempts
        r = {"error": {"message": f"no answer: {e}"}}
    h = r.get("result")
    if "error" not in r and isinstance(h, str) and re.fullmatch(r"0x(0|[1-9a-fA-F][0-9a-fA-F]*)", h):
        return int(h, 16)
    report.fail("startup", None, {side: r.get("error") or f"not a block number: {json.dumps(h)[:40]}"})
    return None


def sections_run(node, ref, report, args, rng, node_head, ref_head):
    """The history, vectors, live and proof sections from the two starting heads; returns the sampled heights, the
    vectors replayed, the live block and the proof points."""
    top = min(node_head, ref_head)
    heights = sorted(rng.sample(range(1, top + 1), min(args.samples, top)))
    history(node, ref, report, heights, top)

    accounts = {}
    used_vectors = vectors(node, report, args.vectors, node_head, accounts) if args.vectors else 0

    # Addresses and entities from the sampled blocks, for the live and proof checks; a fetch that fails is a failure,
    # not an empty block.
    found = node.batch([("eth_getBlockByNumber", [hex(h), True]) for h in heights[-40:]])
    for h, b in zip(heights[-40:], found):
        if "error" in b or not b.get("result"):
            report.fail("discovery:eth_getBlockByNumber", h, {"node": b.get("error", "null result")})
    blocks = [b.get("result") or {} for b in found]
    addresses = sorted({t["from"] for b in blocks for t in b.get("transactions", [])} | {"0x000000000000000000000000000000000000dead", ARKIV})[:15]
    tx_hashes = [t["hash"] for b in blocks for t in b.get("transactions", [])][:60]
    receipts = node.batch([("eth_getTransactionReceipt", [t]) for t in tx_hashes])
    for t, r in zip(tx_hashes, receipts):
        if "error" in r or not r.get("result"):
            report.fail("discovery:eth_getTransactionReceipt", t, {"node": r.get("error", "null result")})
    keys = sorted({l["topics"][1] for r in receipts for l in (r.get("result") or {}).get("logs", []) if l["address"].lower() == ARKIV and len(l["topics"]) > 1})[:15]
    live_block = None if args.no_live else live(node, ref, report, addresses, keys, accounts)
    if not args.no_live and live_block is None:
        report.fail("live", None, "no block at which the node retains the reference's head block and both answer state at it, in 60 tries")
    proof_points = proofs(node, report, accounts)

    sections = report.sections()
    for name, requested in (("history", True), ("vectors", bool(args.vectors)), ("live", not args.no_live)):
        if requested and not sections.get(name, {}).get("compared") and not sections.get(name, {}).get("failed"):
            report.fail(name, None, "the section compared nothing")
    if proof_points and not sections.get("proofs", {}).get("compared"):
        report.fail("eth_getProof", None, "no proof could be compared")
    return heights, used_vectors, live_block, proof_points


if __name__ == "__main__":
    main()
