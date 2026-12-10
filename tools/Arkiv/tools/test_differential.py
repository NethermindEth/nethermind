from __future__ import annotations

import collections
import concurrent.futures
import contextlib
import io
import json
import os
import stat
import subprocess
import sys
import tempfile
import unittest
import unittest.mock
import warnings
from pathlib import Path

import differential


class LoneAnswerTests(unittest.TestCase):
    def answer(self, response: object) -> dict[str, object]:
        responses = [response]
        by_id = {r["id"]: r for r in responses if isinstance(r, dict) and type(r.get("id")) is int}
        answers = collections.Counter(r["id"] for r in responses if isinstance(r, dict) and type(r.get("id")) is int)
        return differential.lone_answer(1, by_id, answers, responses)

    def test_preserves_result_and_valid_errors(self) -> None:
        cases = [
            {"id": 1, "result": None},
            {"id": 1, "result": {"value": 1}},
            {"id": 1, "error": {"code": -32000, "message": "failed"}},
            {"id": 1, "error": {"code": -32000, "message": "failed", "data": ["detail"]}},
        ]
        for response in cases:
            with self.subTest(response=response):
                self.assertEqual(self.answer(response), response)

    def test_normalizes_unexpected_error_shapes(self) -> None:
        cases = [
            None,
            "failed",
            [],
            {},
            {"message": "failed"},
            {"code": True, "message": "failed"},
            {"code": -32000, "message": 1},
        ]
        for error in cases:
            with self.subTest(error=error):
                answer = self.answer({"id": 1, "error": error})
                self.assertIsInstance(answer["error"], dict)
                self.assertIsInstance(answer["error"].get("message"), str)

    def test_keeps_duplicate_and_exclusivity_errors(self) -> None:
        duplicate = [{"id": 1, "result": 1}, {"id": 1, "result": 2}]
        by_id = {response["id"]: response for response in duplicate}
        answers = collections.Counter(response["id"] for response in duplicate)
        self.assertIn("responses for one request", differential.lone_answer(1, by_id, answers, duplicate)["error"]["message"])

        both = {"id": 1, "result": None, "error": {"code": -32000, "message": "failed"}}
        self.assertIn("not exactly one", self.answer(both)["error"]["message"])


MOVED_TEXT = "Arkiv serves state at the chain head only"


class ClientDiagnosisTests(unittest.TestCase):
    """The client's own error for a reply without one valid response is Unanswered, and only an endpoint's error
    object says that a side moved on, whatever text the client's error quotes."""

    def test_an_error_of_another_shape_is_the_clients_diagnosis(self) -> None:
        for error in (MOVED_TEXT, {"message": MOVED_TEXT}, {"code": True, "message": MOVED_TEXT}):
            with self.subTest(error=error):
                reply = [{"id": 1, "error": error}]
                answer = differential.lone_answer(1, {1: reply[0]}, collections.Counter([1]), reply)
                self.assertIsInstance(answer, differential.Unanswered)
                self.assertTrue(answer["error"]["message"].startswith("invalid error: "))

    def test_only_an_endpoint_error_object_says_a_side_moved_on(self) -> None:
        self.assertTrue(differential.moved([{"id": 1, "error": {"code": -32603, "message": MOVED_TEXT}}]))
        self.assertTrue(differential.moved([{"id": 1, "error": {"code": -32006, "message": "unavailable"}}]))
        self.assertFalse(differential.moved([{"id": 1, "error": {"code": -32000, "message": "unavailable"}},
                                             {"id": 2, "result": "0x01"}]))


SCRIPT = Path(__file__).with_name("differential.py").resolve()

# A stub curl first on PATH: it answers each JSON-RPC batch the script sends as a node and a reference that both hold
# block 1 (hash 0xab..ab), and varies one reply by STUB_MODE. The URL's last path segment names the side.
CURL = r'''#!/usr/bin/env python3
import json, os, sys
mode = os.environ["STUB_MODE"]
node = sys.argv[-1].endswith("/node")
X, OTHER = "0x" + "ab" * 32, "0x" + "ac" * 32
MOVE = {"code": -32603, "message": "Arkiv serves state at the chain head only"}
out, calls = [], 0
for req in json.loads(sys.stdin.read()):
    f, p, r, extra = req["method"], req["params"], {"jsonrpc": "2.0", "id": req["id"]}, []
    if f == "eth_blockNumber":
        r["result"] = "0x1"
        if mode == "initial-dup" and node:
            extra = [dict(r)]
        if mode == "padded-height" and node:
            r["result"] = "0x01"
    elif f == "eth_getBlockByNumber":
        r["result"] = {"hash": X, "number": "0x1", "transactions": []}
        latest = p[0] == "latest"
        if mode == "error-plus-ref" and not node and latest:
            r["error"] = {"code": -32603, "message": "failed block read"}
        if node and latest and mode == "list-id":
            r["id"] = [req["id"]]
        if node and latest and mode == "duplicate-tip":
            extra = [dict(r, result=dict(r["result"], hash=OTHER))]
    elif f == "eth_call":
        r["result"] = "0x01" if node else "0x00"
        calls += 1
        if node and calls == 1 and mode in ("first-move", "unversioned-move", "v1-move"):
            # Only the batch's first call says the head moved; the other answers, unlike the reference.
            r = {"id": req["id"], "error": MOVE}
            if mode != "unversioned-move":
                r["jsonrpc"] = "1.0" if mode == "v1-move" else "2.0"
        elif node and mode == "valid-move":
            r = {"jsonrpc": "2.0", "id": req["id"], "error": MOVE}
        elif node and mode == "contradictory-move":
            r["error"] = MOVE
        elif node and mode == "string-error-move":
            r = {"jsonrpc": "2.0", "id": req["id"], "error": MOVE["message"]}
        elif node and mode == "codeless-error-move":
            r = {"jsonrpc": "2.0", "id": req["id"], "error": {"message": MOVE["message"]}}
        elif not node and mode == "ref-duplicate-move":
            out.append({"jsonrpc": "2.0", "id": req["id"], "error": MOVE})
        elif node and mode in ("duplicate-move-first", "duplicate-neutral"):
            out.append({"jsonrpc": "2.0", "id": req["id"],
                        "error": MOVE if mode == "duplicate-move-first" else {"code": -32000, "message": "unavailable"}})
        elif node and mode == "duplicate-move-last":
            extra = [{"jsonrpc": "2.0", "id": req["id"], "error": MOVE}]
    elif f == "eth_getBalance" and node and mode == "duplicate-calls":
        r["result"] = "0x0"
        out.append({"jsonrpc": "2.0", "id": req["id"], "error": MOVE})
    elif node and (mode == "duplicate-count" and f == "arkiv_getEntityCount"
                   or mode == "duplicate-page" and f == "arkiv_query" and "limit" in p[1]):
        r["result"] = "0x0"
        extra = [dict(r)]
        with open(os.environ["STUB_LOG"], "a") as log:
            print(f, req["id"], file=log)
    elif f == "eth_getProof":
        r["result"] = {"accountProof": ["0xc0"], "balance": "0x0", "nonce": "0x0"}
    elif f == "eth_getLogs":
        r["result"] = []
    else:
        r["result"] = "0x0"
    out += [r] + extra
sys.stdout.write(json.dumps(out))
'''

MODES = (
    "valid", "valid-move", "duplicate-move-first", "duplicate-move-last", "contradictory-move", "duplicate-neutral",
    "string-error-move", "codeless-error-move", "ref-duplicate-move", "duplicate-calls", "duplicate-tip",
    "error-plus-ref", "initial-dup", "list-id", "first-move", "unversioned-move", "v1-move", "padded-height",
    "duplicate-count", "duplicate-page",
)


def run_differential(mode: str) -> tuple[int, dict | None, str, str]:
    """The real script against the stub, one sample; its exit code, its report (None if none was written), the end of
    its output, and the last line of the stub's log (the last call it answered twice; empty if none)."""
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        bin_dir = root / "bin"
        bin_dir.mkdir()
        curl = bin_dir / "curl"
        curl.write_text(CURL, encoding="utf-8")
        curl.chmod(curl.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
        environment = os.environ.copy()
        environment["PATH"] = os.pathsep.join((str(bin_dir), environment["PATH"]))
        environment["STUB_MODE"] = mode
        log_path = root / "stub.log"
        environment["STUB_LOG"] = str(log_path)
        report_path = root / "report.json"
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--node", "http://127.0.0.1:8545/node", "--reference",
             "http://127.0.0.1:8545/ref", "--samples", "1", "--out", str(report_path)],
            cwd=root, env=environment, text=True, capture_output=True, check=False, timeout=600,
        )
        report = json.loads(report_path.read_text(encoding="utf-8")) if report_path.exists() else None
        logged = log_path.read_text(encoding="utf-8").splitlines() if log_path.exists() else [""]
        return result.returncode, report, (result.stdout + result.stderr)[-300:], logged[-1]


class DifferentialReplyTests(unittest.TestCase):
    runs: dict[str, tuple[int, dict | None, str, str]] = {}

    @classmethod
    def setUpClass(cls) -> None:
        if os.name == "nt":
            raise unittest.SkipTest("the stub curl needs a POSIX shell")
        # Unresolved slots are retried with real pauses; the modes run side by side.
        with concurrent.futures.ThreadPoolExecutor(len(MODES)) as pool:
            cls.runs = dict(zip(MODES, pool.map(run_differential, MODES)))

    def outcome(self, mode: str) -> tuple[int, dict]:
        code, report, tail, _ = self.runs[mode]
        self.assertIsNotNone(report, f"{mode}: no report ({tail!r})")
        return code, report

    @staticmethod
    def failures(report: dict, kind: str) -> str:
        return json.dumps([f for f in report["failures"] if f["kind"] == kind])

    def test_a_valid_divergent_answer_is_compared(self) -> None:
        code, report = self.outcome("valid")
        self.assertEqual(code, 1)
        self.assertEqual(report["mismatch_count"], 2)
        self.assertEqual(report["checks"].get("live:eth_call"), 2)

    def test_an_endpoint_error_saying_the_head_moved_skips_the_call(self) -> None:
        code, report = self.outcome("valid-move")
        self.assertEqual(code, 0, report["failures"])
        self.assertEqual(report["skipped"], {"live:eth_call": {"chain-head call: a side moved on during it": 2}})

    def test_an_ambiguous_chain_head_call_is_never_skipped(self) -> None:
        for mode in ("duplicate-move-first", "duplicate-move-last", "contradictory-move", "duplicate-neutral",
                     "string-error-move", "codeless-error-move", "ref-duplicate-move"):
            with self.subTest(mode=mode):
                code, report = self.outcome(mode)
                self.assertEqual(code, 1)
                self.assertEqual(report["skipped"], {})
                self.assertNotIn("live:eth_call", report["checks"])
                self.assertIn("compared call without one valid response", self.failures(report, "live"))

    def test_an_ambiguous_call_at_the_paired_block_leaves_the_slot_unresolved(self) -> None:
        code, report = self.outcome("duplicate-calls")
        self.assertEqual(code, 1)
        self.assertNotIn("live:eth_getBalance", report["checks"])
        self.assertIn("the calls at X: 2 responses for one request", self.failures(report, "live"))

    def test_two_answers_to_the_head_lookup_are_a_failed_lookup(self) -> None:
        code, report = self.outcome("duplicate-tip")
        self.assertEqual(code, 1)
        self.assertEqual(report["skipped"], {})
        self.assertIn("2 responses for one request", self.failures(report, "live:eth_call"))

    def test_a_pairing_read_with_a_result_and_an_error_is_no_observation(self) -> None:
        code, report = self.outcome("error-plus-ref")
        self.assertEqual(code, 1)
        self.assertNotIn("live:eth_call", report["checks"])
        self.assertIn("not exactly one of result and error", self.failures(report, "live"))

    def test_an_ambiguous_starting_height_is_a_startup_failure(self) -> None:
        code, report = self.outcome("initial-dup")
        self.assertEqual(code, 1)
        self.assertIsNone(report["node_head"])
        self.assertEqual(report["random_heights"], 0)
        self.assertIn("2 responses for one request", self.failures(report, "startup"))

    def test_a_reply_id_that_is_not_an_integer_answers_nothing(self) -> None:
        code, report = self.outcome("list-id")
        self.assertEqual(code, 1)
        self.assertIn("no response", self.failures(report, "live:eth_call"))

    def test_a_valid_movement_error_for_one_call_skips_the_chain_head_calls(self) -> None:
        code, report = self.outcome("first-move")
        self.assertEqual(code, 0, report["failures"])
        self.assertEqual(report["mismatch_count"], 0)
        self.assertEqual(report["skipped"], {"live:eth_call": {"chain-head call: a side moved on during it": 2}})

    def test_a_movement_error_that_is_not_json_rpc_2_0_skips_nothing(self) -> None:
        # The other call's answer differs from the reference's: skipping it would hide that behind exit 0.
        for mode in ("unversioned-move", "v1-move"):
            with self.subTest(mode=mode):
                code, report = self.outcome(mode)
                self.assertEqual(code, 1)
                self.assertEqual(report["skipped"], {})
                self.assertNotIn("live:eth_call", report["checks"])
                self.assertIn("not a JSON-RPC 2.0 response", self.failures(report, "live"))
                self.assertIn("(the node's eth_call, request id", self.failures(report, "live"))

    def test_a_starting_height_with_a_leading_zero_is_a_startup_failure(self) -> None:
        code, report = self.outcome("padded-height")
        self.assertEqual(code, 1)
        self.assertIsNone(report["node_head"])
        self.assertEqual(report["random_heights"], 0)
        self.assertIn('not a block number: \\"0x01\\"', self.failures(report, "startup"))

    def test_the_live_failure_names_the_last_unanswered_call(self) -> None:
        reasons = {}
        for mode, method in (("duplicate-count", "arkiv_getEntityCount"), ("duplicate-page", "arkiv_query")):
            with self.subTest(mode=mode):
                code, report = self.outcome(mode)
                logged_method, logged_id = self.runs[mode][3].split()
                self.assertEqual(code, 1)
                self.assertEqual(logged_method, method)
                reasons[mode] = self.failures(report, "live")
                self.assertIn(f"(the node's {method}, request id {logged_id})", reasons[mode])
        self.assertNotEqual(reasons["duplicate-count"], reasons["duplicate-page"])


class VersionTests(unittest.TestCase):
    """Rpc.batch takes a response as an endpoint's answer only when it says it is JSON-RPC 2.0."""

    def batch(self, response: dict) -> dict:
        reply = subprocess.CompletedProcess([], 0, json.dumps([response]).encode())
        with unittest.mock.patch.object(differential.subprocess, "run", return_value=reply):
            return differential.Rpc("http://127.0.0.1:8545/").batch([("eth_call", [])])[0]

    def test_a_response_of_another_version_is_the_clients_diagnosis(self) -> None:
        for body in ({"result": "0x01"}, {"error": {"code": -32006, "message": MOVED_TEXT}}):
            for version in ({}, {"jsonrpc": "1.0"}, {"jsonrpc": 2.0}):
                with self.subTest(body=body, version=version):
                    answer = self.batch({"id": 0, **body, **version})
                    self.assertIsInstance(answer, differential.Unanswered)
                    self.assertTrue(answer["error"]["message"].startswith("not a JSON-RPC 2.0 response: "))
                    self.assertEqual(answer.request, ("eth_call", 0))

    def test_a_json_rpc_2_0_response_is_the_endpoints_answer(self) -> None:
        for response in ({"jsonrpc": "2.0", "id": 0, "result": "0x01"},
                         {"jsonrpc": "2.0", "id": 0, "error": {"code": -32006, "message": MOVED_TEXT}}):
            with self.subTest(response=response):
                answer = self.batch(response)
                self.assertNotIsInstance(answer, differential.Unanswered)
                self.assertEqual(answer, response)


class StartHeightTests(unittest.TestCase):
    """A starting head is a minimal hex quantity: 0x0, or 0x and a nonzero first digit."""

    class Endpoint:
        def __init__(self, result: object) -> None:
            self.result = result

        def call(self, method: str, params: list) -> dict:
            return {"jsonrpc": "2.0", "id": 0, "result": self.result}

    class Report:
        def __init__(self) -> None:
            self.failures: list[tuple] = []

        def fail(self, kind: str, label: object, reason: object) -> None:
            self.failures.append((kind, label, reason))

    def start(self, result: object) -> tuple[int | None, list[tuple]]:
        report = self.Report()
        return differential.start_height(self.Endpoint(result), "node", report), report.failures

    def test_a_minimal_quantity_is_the_head(self) -> None:
        for result, head in (("0x0", 0), ("0x1", 1), ("0x1f", 31), ("0xAB", 171)):
            with self.subTest(result=result):
                self.assertEqual(self.start(result), (head, []))

    def test_any_other_result_is_a_startup_failure(self) -> None:
        for result in ("0x00", "0x01", "0x", "1", "0X1", " 0x1", 1, None):
            with self.subTest(result=result):
                head, failures = self.start(result)
                self.assertIsNone(head)
                self.assertEqual([kind for kind, _, _ in failures], ["startup"])


def run_main(argv: list[str], answer) -> tuple[object, dict | None]:
    """differential.main() in process with curl replaced: `answer(side, request)` gives each request's reply members
    (side is "node" or "ref"). Its exit code and its report."""
    def wire(args, input, **kwargs):
        out = [m for q in json.loads(input) for m in answer(args[-1], q)]
        return subprocess.CompletedProcess(args, 0, json.dumps(out).encode())

    with tempfile.TemporaryDirectory() as directory:
        out = Path(directory) / "report.json"
        args = ["differential.py", "--node", "node", "--reference", "ref", "--out", str(out)] + argv
        with unittest.mock.patch.object(differential.subprocess, "run", wire), \
                unittest.mock.patch.object(differential.time, "sleep", lambda _: None), \
                unittest.mock.patch.object(sys, "argv", args), contextlib.redirect_stdout(io.StringIO()), \
                warnings.catch_warnings():
            # The tool leaves the vectors file and the report to be closed when they are released.
            warnings.simplefilter("ignore", ResourceWarning)
            try:
                differential.main()
                code = 0
            except SystemExit as stop:
                code = stop.code
        return code, json.loads(out.read_text(encoding="utf-8")) if out.exists() else None


def chain(q: dict) -> dict:
    """A reply member for a chain both sides hold: block 1 (hash 0xab..ab), empty logs, a proof, "0x0" otherwise."""
    f, r = q["method"], {"jsonrpc": "2.0", "id": q["id"], "result": "0x0"}
    if f == "eth_blockNumber":
        r["result"] = "0x1"
    elif f == "eth_getBlockByNumber":
        r["result"] = {"hash": "0x" + "ab" * 32, "number": "0x1", "transactions": []}
    elif f == "eth_getLogs":
        r["result"] = []
    elif f == "eth_getProof":
        r["result"] = {"accountProof": ["0xc0"], "balance": "0x0", "nonce": "0x0"}
    return r


class VectorReplayTests(unittest.TestCase):
    """A vector call is compared only between two endpoint answers: one whose node reply holds no valid response, or
    whose recorded response is not one, fails. A recorded error object is still compared whole, data included."""

    VALID = {"code": -32000, "message": "unavailable", "data": ["detail"]}

    def replay(self, recorded: object, node: dict) -> tuple[object, dict]:
        def answer(side: str, q: dict) -> list[dict]:
            if side == "node" and q["method"] == "arkiv_getEntity":
                return [dict(node, id=q["id"])]
            return [chain(q)]

        with tempfile.TemporaryDirectory() as directory:
            samples = Path(directory) / "samples.jsonl"
            sample = {"block": 1, "calls": [{"method": "arkiv_getEntity", "params": ["key", 1], "response": recorded}]}
            samples.write_text(json.dumps(sample) + "\n", encoding="utf-8")
            code, report = run_main(["--samples", "1", "--no-live", "--vectors", str(samples)], answer)
        self.assertIsNotNone(report)
        return code, report

    def outcome(self, report: dict) -> tuple[int, int, str]:
        failures = json.dumps([f for f in report["failures"] if f["kind"] == "vector:arkiv_getEntity"])
        return report["checks"].get("vector:arkiv_getEntity", 0), report["mismatch_count"], failures

    def test_a_recorded_error_object_is_compared_whole(self) -> None:
        recorded = {"jsonrpc": "2.0", "id": 0, "error": self.VALID}
        code, report = self.replay(recorded, {"jsonrpc": "2.0", "error": self.VALID})
        self.assertEqual((code, self.outcome(report)), (0, (1, 0, "[]")))
        code, report = self.replay(recorded, {"jsonrpc": "2.0", "error": dict(self.VALID, data=["different"])})
        self.assertEqual((code, self.outcome(report)), (1, (1, 1, "[]")))

    def test_a_node_reply_without_a_valid_response_fails_the_call(self) -> None:
        recorded = {"jsonrpc": "2.0", "id": 0, "error": self.VALID}
        for node in ({"jsonrpc": "2.0", "error": "unavailable"}, {"jsonrpc": "1.0", "error": self.VALID}):
            with self.subTest(node=node):
                code, report = self.replay(recorded, node)
                compared, mismatches, failures = self.outcome(report)
                self.assertEqual((code, compared, mismatches), (1, 0, 0))
                self.assertIn('"node"', failures)
                self.assertNotIn('"reference"', failures)

    def test_a_diagnosis_matching_the_recorded_error_is_no_pass(self) -> None:
        recorded = {"jsonrpc": "2.0", "id": 0, "error": {"message": 'invalid error: "unavailable"'}}
        code, report = self.replay(recorded, {"jsonrpc": "2.0", "error": "unavailable"})
        compared, mismatches, failures = self.outcome(report)
        self.assertEqual((code, compared, mismatches), (1, 0, 0))
        self.assertIn('"node"', failures)
        self.assertIn('"reference"', failures)

    def test_a_recorded_response_that_is_not_valid_fails_the_call(self) -> None:
        for recorded in ({"jsonrpc": "2.0", "id": 0, "error": "unavailable"}, {"jsonrpc": "1.0", "id": 0, "error": self.VALID},
                         {"jsonrpc": "2.0", "id": 0, "result": "0x0", "error": self.VALID},
                         {"jsonrpc": "2.0", "id": [], "error": self.VALID}, {"jsonrpc": "2.0", "id": {}, "error": self.VALID},
                         {"jsonrpc": "2.0", "error": self.VALID}, {"jsonrpc": "2.0", "id": True, "error": self.VALID},
                         {"jsonrpc": "2.0", "id": "0", "error": self.VALID}, {"jsonrpc": "2.0", "id": 0.0, "error": self.VALID},
                         {"jsonrpc": "2.0", "id": None, "error": self.VALID}):
            with self.subTest(recorded=recorded):
                code, report = self.replay(recorded, {"jsonrpc": "2.0", "error": self.VALID})
                compared, mismatches, failures = self.outcome(report)
                self.assertEqual((code, compared, mismatches), (1, 0, 0))
                self.assertIn('"reference"', failures)
                self.assertNotIn('"node"', failures)

    def test_a_recorded_response_that_is_not_an_object_fails_the_call(self) -> None:
        for recorded in ([], ["0x0"], "0x0", None):
            with self.subTest(recorded=recorded):
                code, report = self.replay(recorded, {"jsonrpc": "2.0", "result": "0x0"})
                compared, mismatches, failures = self.outcome(report)
                self.assertEqual((code, compared, mismatches, report["failed"]), (1, 0, 0, {"vector:arkiv_getEntity": 1}))
                self.assertIn('"reference"', failures)

    def test_a_recorded_id_that_is_not_an_integer_fails_the_call(self) -> None:
        # The wire takes only an integer id (bool excluded); a recorded one is checked the same way, before any use. The
        # cases above cover the other shapes; these add false and a list holding an integer, with results, and the
        # diagnosis; an integer id compares.
        for rid in (False, [0]):
            with self.subTest(id=rid):
                code, report = self.replay({"jsonrpc": "2.0", "id": rid, "result": "0x0"}, {"jsonrpc": "2.0", "result": "0x0"})
                compared, mismatches, failures = self.outcome(report)
                self.assertEqual((code, compared, mismatches, report["failed"]), (1, 0, 0, {"vector:arkiv_getEntity": 1}))
                self.assertIn("invalid response id", failures)
        code, report = self.replay({"jsonrpc": "2.0", "id": 4, "result": "0x0"}, {"jsonrpc": "2.0", "result": "0x0"})
        self.assertEqual((code, self.outcome(report)), (0, (1, 0, "[]")))

    def replay_calls(self, block: int, calls: list[dict], node_error: dict | None = None) -> tuple[object, dict]:
        """The sample {block, calls} replayed with --no-live (heads 1); `node_error` answers the node's arkiv_query."""
        def answer(side: str, q: dict) -> list[dict]:
            if side == "node" and q["method"] == "arkiv_query" and node_error is not None:
                return [{"jsonrpc": "2.0", "id": q["id"], "error": node_error}]
            return [chain(q)]

        with tempfile.TemporaryDirectory() as directory:
            samples = Path(directory) / "samples.jsonl"
            samples.write_text(json.dumps({"block": block, "calls": calls}) + "\n", encoding="utf-8")
            code, report = run_main(["--samples", "1", "--no-live", "--vectors", str(samples)], answer)
        self.assertIsNotNone(report)
        return code, report

    def test_a_recorded_call_without_a_response_fails_the_call(self) -> None:
        entity = {"method": "arkiv_getEntity", "params": ["key", 1], "response": {"jsonrpc": "2.0", "id": 0, "result": "0x0"}}
        code, report = self.replay_calls(1, [entity, {"method": "arkiv_getEntityCount", "params": [{"block": 1}]}])
        self.assertEqual((code, report["checks"].get("vector:arkiv_getEntity"), report["failed"]),
                         (1, 1, {"vector:arkiv_getEntityCount": 1}))
        self.assertEqual([list(f["reason"]) for f in report["failures"]], [["reference"]])

    def test_a_request_recorded_twice_fails_both_entries(self) -> None:
        # For each request, the sampler writes one entry per reply member whose id matches that request's id under jq
        # equality: a request the reference answered twice is two entries.
        count = {"method": "arkiv_getEntityCount", "params": [{"block": 1}], "response": {"jsonrpc": "2.0", "id": 4, "result": "0x0"}}
        balance = {"method": "eth_getBalance", "params": ["0x" + "11" * 20, "0x1"],
                   "response": {"jsonrpc": "2.0", "id": 0, "result": "0x0"}}
        code, report = self.replay_calls(1, [balance, count, count])
        self.assertEqual((code, report["checks"].get("vector:arkiv_getEntityCount", 0), report["mismatch_count"]), (1, 0, 0))
        self.assertEqual((report["checks"].get("vector:eth_getBalance"), report["failed"]),
                         (1, {"vector:arkiv_getEntityCount": 2}))
        failures = [f for f in report["failures"] if f["kind"] == "vector:arkiv_getEntityCount"]
        self.assertEqual([list(f["reason"]) for f in failures], [["reference"], ["reference"]])
        self.assertIn("2 responses for one request", json.dumps(failures))
        code, report = self.replay_calls(1, [balance, count])
        self.assertEqual((code, report["checks"].get("vector:arkiv_getEntityCount"), report["failed"]), (0, 1, {}))
        # A boolean id is not the integer it equals in Python: id false beside id 0 fails alone, and id 0 still compares.
        code, report = self.replay_calls(1, [balance, dict(count, response={"jsonrpc": "2.0", "id": False, "result": "0x0"})])
        self.assertEqual((code, report["checks"].get("vector:eth_getBalance", 0), report["failed"]),
                         (1, 1, {"vector:arkiv_getEntityCount": 1}))

    def test_a_past_block_skip_never_hides_an_unusable_recorded_response(self) -> None:
        # A valid -32006 from the node at a past block skips a query vector only when the recorded response is one.
        query = {"method": "arkiv_query", "params": ["*", {"atBlock": "0x0"}]}
        entity = {"method": "arkiv_getEntity", "params": ["key", 0], "response": {"jsonrpc": "2.0", "id": 0, "result": "0x0"}}
        moved = {"code": -32006, "message": "past block"}
        code, report = self.replay_calls(0, [entity, dict(query, response={"jsonrpc": "2.0", "id": 1, "result": "0x0"})], moved)
        self.assertEqual((code, report["skipped"], report["failed"]),
                         (0, {"vector:arkiv_query": {"-32006 at a past block, as on the reference": 1}}, {}))
        # The entity (id 0) compares unless the query repeats its id; a boolean id is not a repeat.
        for recorded, entity_compared in (({"jsonrpc": "1.0", "id": 1, "result": "0x0"}, 1),
                                          ({"jsonrpc": "2.0", "id": False, "result": "0x0"}, 1),
                                          ({"jsonrpc": "2.0", "id": 0, "result": "0x0"}, 0)):
            with self.subTest(recorded=recorded):
                code, report = self.replay_calls(0, [entity, dict(query, response=recorded)], moved)
                failed = {"vector:arkiv_query": 1} | ({} if entity_compared else {"vector:arkiv_getEntity": 1})
                self.assertEqual((code, report["skipped"], report["checks"].get("vector:arkiv_getEntity", 0), report["failed"]),
                                 (1, {}, entity_compared, failed))
                self.assertEqual([list(f["reason"]) for f in report["failures"] if f["kind"] == "vector:arkiv_query"],
                                 [["reference"]])


class WrittenFailuresTests(unittest.TestCase):
    """The report holds at most 200 failure details; past that the live section's own failures are kept."""

    def test_under_the_cap_every_detail_is_written(self) -> None:
        failures = [{"kind": "eth_getBlockByNumber(full)", "at": i, "reason": "x"} for i in range(200)]
        self.assertEqual(differential.written_failures(failures), failures)

    def test_past_the_cap_the_live_failures_are_kept_in_order(self) -> None:
        early = [{"kind": "eth_getBlockByNumber(full)", "at": i, "reason": "x"} for i in range(250)]
        live = [{"kind": "live:eth_getBalance", "at": "9:[]", "reason": "x"}, {"kind": "live:eth_call", "at": None,
                "reason": "lookup"}, {"kind": "live", "at": None, "reason": "unresolved"}]
        late = [{"kind": "eth_getProof", "at": "9:0x", "reason": "x"}]
        written = differential.written_failures(early + live + late)
        self.assertEqual(written, early[:197] + live)
        self.assertEqual(differential.written_failures(early[:150] + live + late), early[:150] + live + late)

    def test_a_long_report_names_the_last_unanswered_call(self) -> None:
        # 220 failed historical blocks, 40 failed discovery fetches, and a count the node answers twice in every slot.
        twice = []

        def answer(side: str, q: dict) -> list[dict]:
            r = chain(q)
            if q["method"] == "eth_blockNumber":
                r["result"] = "0xdc"
            if side == "node" and q["method"] == "eth_getBlockByNumber" and q["params"][1] is True:
                r = {"jsonrpc": "2.0", "id": q["id"], "error": {"code": -32000, "message": "historical block unavailable"}}
            if side == "node" and q["method"] == "arkiv_getEntityCount":
                twice.append(q["id"])
                return [r, dict(r)]
            return [r]

        code, report = run_main(["--samples", "220"], answer)
        self.assertEqual(code, 1)
        self.assertGreater(report["failed_count"], 200)
        self.assertEqual(len(report["failures"]), 200)
        self.assertIn(f"(the node's arkiv_getEntityCount, request id {twice[-1]})",
                      json.dumps([f for f in report["failures"] if f["kind"] == "live"]))


if __name__ == "__main__":
    unittest.main()
