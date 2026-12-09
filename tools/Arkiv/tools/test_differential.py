from __future__ import annotations

import collections
import concurrent.futures
import json
import os
import stat
import subprocess
import sys
import tempfile
import unittest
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
out = []
for req in json.loads(sys.stdin.read()):
    f, p, r, extra = req["method"], req["params"], {"jsonrpc": "2.0", "id": req["id"]}, []
    if f == "eth_blockNumber":
        r["result"] = "0x1"
        if mode == "initial-dup" and node:
            extra = [dict(r)]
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
        if node and mode == "valid-move":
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
    "error-plus-ref", "initial-dup", "list-id",
)


def run_differential(mode: str) -> tuple[int, dict | None, str]:
    """The real script against the stub, one sample; its exit code, its report (None if none was written) and the
    end of its output."""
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
        report_path = root / "report.json"
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--node", "http://127.0.0.1:8545/node", "--reference",
             "http://127.0.0.1:8545/ref", "--samples", "1", "--out", str(report_path)],
            cwd=root, env=environment, text=True, capture_output=True, check=False, timeout=600,
        )
        report = json.loads(report_path.read_text(encoding="utf-8")) if report_path.exists() else None
        return result.returncode, report, (result.stdout + result.stderr)[-300:]


class DifferentialReplyTests(unittest.TestCase):
    runs: dict[str, tuple[int, dict | None, str]] = {}

    @classmethod
    def setUpClass(cls) -> None:
        if os.name == "nt":
            raise unittest.SkipTest("the stub curl needs a POSIX shell")
        # Unresolved slots are retried with real pauses; the modes run side by side.
        with concurrent.futures.ThreadPoolExecutor(len(MODES)) as pool:
            cls.runs = dict(zip(MODES, pool.map(run_differential, MODES)))

    def outcome(self, mode: str) -> tuple[int, dict]:
        code, report, tail = self.runs[mode]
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


if __name__ == "__main__":
    unittest.main()
