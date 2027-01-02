from __future__ import annotations

import json
import os
import shutil
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("record_corpus.sh").resolve()


def write_executable(path: Path, content: str) -> None:
    path.write_text(content, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)


class RecordCorpusTests(unittest.TestCase):
    def run_recorder(self, response: list[dict[str, object]] | str) -> tuple[subprocess.CompletedProcess[str], str | None]:
        if os.name == "nt":
            self.skipTest("record_corpus.sh requires a POSIX shell")

        if shutil.which("jq") is None:
            self.skipTest("jq is required")

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            bin_dir = root / "bin"
            bin_dir.mkdir()
            response_path = root / "response.json"
            # A string is the response body as sent, for bodies that are not one JSON document.
            response_path.write_text(response if isinstance(response, str) else json.dumps(response), encoding="utf-8")

            write_executable(
                bin_dir / "curl",
                "#!/usr/bin/env python3\n"
                "from pathlib import Path\n"
                "import sys\n"
                "sys.stdin.buffer.read()\n"
                f"sys.stdout.buffer.write(Path({str(response_path)!r}).read_bytes())\n",
            )
            write_executable(
                root / "payloads",
                "#!/usr/bin/env python3\n"
                "from pathlib import Path\n"
                "import sys\n"
                "sys.stdout.buffer.write(Path(sys.argv[2]).read_bytes())\n",
            )
            environment = os.environ.copy()
            environment["PATH"] = os.pathsep.join((str(bin_dir), environment["PATH"]))
            environment["PAYLOADS_BIN"] = "payloads"
            output_path = root / "corpus.jsonl"
            result = subprocess.run(
                [str(SCRIPT), "http://127.0.0.1:8545", "1", "3", str(output_path)],
                cwd=root,
                env=environment,
                text=True,
                capture_output=True,
                check=False,
                timeout=30,
            )
            output = output_path.read_text(encoding="utf-8") if output_path.exists() else None
            return result, output

    def test_rejects_short_duplicate_and_out_of_range_responses(self) -> None:
        cases = {
            "short": [1, 2],
            "duplicate": [1, 2, 2],
            "out_of_range": [1, 2, 4],
        }
        for name, ids in cases.items():
            with self.subTest(name=name):
                result, output = self.run_recorder(
                    [{"id": block, "result": f"payload-{block}"} for block in ids]
                )

                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(output)

    def test_keeps_order_for_reordered_responses(self) -> None:
        result, output = self.run_recorder(
            [
                {"id": 3, "result": "payload-3"},
                {"id": 1, "result": "payload-1"},
                {"id": 2, "result": "payload-2"},
            ]
        )

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(output, "payload-1\npayload-2\npayload-3\n")

    def test_rejects_a_member_carrying_an_error(self) -> None:
        for name, error in {"error_object": {"code": -32603, "message": "failed"}, "error_null": None}.items():
            with self.subTest(name=name):
                response = [{"id": block, "result": f"payload-{block}"} for block in (1, 2, 3)]
                response[1]["error"] = error
                result, output = self.run_recorder(response)

                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(output)

    def test_rejects_a_response_that_is_not_one_json_array(self) -> None:
        valid = json.dumps([{"id": block, "result": f"payload-{block}"} for block in (3, 1, 2)])
        cases = {
            "two_arrays": valid + "\n" + valid,
            "short_then_valid": json.dumps([{"id": 3, "result": "payload-3"}]) + "\n" + valid,
            "valid_then_number": valid + "\n1",
            "object": json.dumps({"id": 1, "result": "payload-1"}),
        }
        for name, body in cases.items():
            with self.subTest(name=name):
                result, output = self.run_recorder(body)

                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(output)

    def test_rejects_a_result_that_is_not_one_line_of_text(self) -> None:
        for name, value in {"object": {"block": 2}, "number": 2, "two_lines": "payload-2\npayload-9"}.items():
            with self.subTest(name=name):
                response = [{"id": block, "result": f"payload-{block}"} for block in (1, 2, 3)]
                response[1]["result"] = value
                result, output = self.run_recorder(response)

                self.assertNotEqual(result.returncode, 0)
                self.assertIsNone(output)


if __name__ == "__main__":
    unittest.main()
