#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Coverage for the instruction-count report of the EXPB instructions mode.

The report is what a PR author reads to tell a code change from run-to-run noise, so the parse of the client's
EXPB-COUNT lines and the block pairing between the two runs are pinned here.
"""

import importlib.util
import io
import json
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "expb" / "instruction_counts.py"

_spec = importlib.util.spec_from_file_location("instruction_counts", SCRIPT)
counts = importlib.util.module_from_spec(_spec)
sys.modules["instruction_counts"] = counts
_spec.loader.exec_module(counts)


def count_line(block, instr, *, txs=10, gas=1_000_000, cycles=None, alloc=4_000_000, gc="0/0/0", mux=0):
    """One EXPB-COUNT line as the client logs it, with the phases splitting the whole block 50/30/20."""
    cycles = cycles if cycles is not None else instr // 2
    exec_, roots = instr // 2, instr * 3 // 10
    commit = instr - exec_ - roots
    return (
        f"30 Sep 06:51:30 | EXPB-COUNT block={block} txs={txs} gas={gas} instr={instr} cycles={cycles} "
        f"alloc={alloc} gc={gc} mux={mux} jit=0 exec={exec_} roots={roots} commit={commit} "
        f"cyc={cycles // 2}/{cycles // 4}/{cycles - cycles // 2 - cycles // 4}"
    )


def report(*args):
    output = io.StringIO()
    with redirect_stdout(output):
        exit_code = counts.main(["report", *map(str, args)])
    assert exit_code == 0
    return output.getvalue()


class ParseTests(unittest.TestCase):
    def test_reads_the_block_lines_through_colors_and_other_output(self):
        text = "\n".join([
            "EXPB-COUNT armed: user-space instructions and cycles per block",
            "\x1b[97m" + count_line(101, 1_000_000) + "\x1b[0m",
            "some other client output",
            count_line(100, 2_000_000),
        ])
        rows = counts.parse_log(text)
        self.assertEqual([100, 101], [row["block"] for row in rows])
        first = rows[0]
        self.assertEqual(2_000_000, first["instr"])
        self.assertEqual((1_000_000, 600_000, 400_000), (first["exec"], first["roots"], first["commit"]))
        self.assertEqual(1_000_000, first["cycles"])
        self.assertEqual((500_000, 250_000, 250_000), (first["exec_cycles"], first["roots_cycles"], first["commit_cycles"]))
        self.assertEqual("0/0/0", first["gc"])

    def test_adjacent_warmup_cannot_replace_a_measured_block_after_counting_stops(self):
        text = "\n".join([count_line(block, 1000) for block in (99, 100, 101)] + ["EXPB-COUNT stopped: read failed"])
        with self.assertRaisesRegex(ValueError, "counter stopped"):
            counts.parse_log(text)

    def test_a_block_processed_twice_keeps_its_last_count(self):
        rows = counts.parse_log("\n".join([count_line(100, 1_000_000), count_line(100, 1_500_000)]))
        self.assertEqual([1_500_000], [row["instr"] for row in rows])

    def test_the_csv_holds_what_the_log_held(self):
        rows = counts.parse_log("\n".join(count_line(100 + index, 1_000_000 + index) for index in range(3)))
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "counts.csv"
            counts.write_csv(rows, path)
            self.assertEqual(rows, counts.load(path))

    def test_csv_duplicate_block_rows_keep_only_the_last_measurement(self):
        rows = counts.parse_log("\n".join([count_line(100, 1_000_000), count_line(100, 1_500_000)]))
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "counts.csv"
            counts.write_csv(rows, path)
            original = path.read_text(encoding="utf-8")
            path.write_text(original + original.splitlines()[1] + "\n", encoding="utf-8")
            loaded = counts.load(path)
            self.assertEqual([100], [row["block"] for row in loaded])
            self.assertEqual(1_500_000, loaded[0]["instr"])

    def test_measured_keeps_the_last_blocks_by_number(self):
        rows = counts.parse_log("\n".join(count_line(block, 1_000_000) for block in (103, 100, 102, 101)))
        self.assertEqual([102, 103], [row["block"] for row in counts.measured(rows, 2)])
        self.assertEqual(4, len(counts.measured(rows, None)))

    def test_expected_blocks_use_the_exact_zero_based_payload_positions(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            data = root / "data"
            data.mkdir()
            payloads = data / "payloads.jsonl"
            payloads.write_text(
                "\n".join(
                    json.dumps({"jsonrpc": "2.0", "method": "engine_newPayloadV3", "params": [{"blockNumber": hex(block)}]})
                    for block in (99, 100, 101, 102)
                )
                + "\n",
                encoding="utf-8",
            )
            indices = root / "indices.txt"
            indices.write_text("1\n2\n3\n", encoding="utf-8")
            self.assertEqual([100, 101, 102], counts.read_expected_blocks(Path("payloads.jsonl"), indices, data))
            self.assertEqual([100, 101, 102], counts.read_expected_blocks(payloads, indices))

            duplicate_payloads = data / "duplicate.jsonl"
            duplicate_payloads.write_text(
                "\n".join(
                    json.dumps({"jsonrpc": "2.0", "method": "engine_newPayloadV3", "params": [{"blockNumber": hex(block)}]})
                    for block in (99, 100, 100, 102)
                )
                + "\n",
                encoding="utf-8",
            )
            duplicate_indices = root / "duplicate-indices.txt"
            duplicate_indices.write_text("1\n2\n", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "duplicate block numbers"):
                counts.read_expected_blocks(duplicate_payloads, duplicate_indices)

    def test_count_filter_requires_every_expected_block_and_tolerates_duplicates(self):
        duplicate = count_line(101, 1_000_000)
        text = "\n".join(
            [count_line(99, 900_000), count_line(100, 1_000_000), count_line(101, 1_000_000),
             duplicate, count_line(102, 1_000_000)]
        )
        filtered = counts.filter_count_lines(text, [100, 101, 102])
        self.assertEqual([100, 101, 102], [int(counts.BLOCK_LINE.search(line).group(1)) for line in filtered])
        self.assertIn("instr=1000000", filtered[1])
        with self.assertRaisesRegex(ValueError, "expected block 102"):
            counts.filter_count_lines("\n".join(count_line(block, 1_000_000) for block in (99, 100, 101)), [100, 101, 102])
        with self.assertRaisesRegex(ValueError, "counter stopped"):
            counts.filter_count_lines("\n".join(count_line(block, 1_000_000) for block in (100, 101, 102)) + "\nEXPB-COUNT stopped: read failed", [100, 101, 102])

    def test_count_filter_rejects_nonpositive_whole_block_counters(self):
        with self.assertRaisesRegex(ValueError, "instruction count"):
            counts.filter_count_lines(count_line(100, 0).replace("cycles=0", "cycles=1"), [100])
        with self.assertRaisesRegex(ValueError, "cycle count"):
            counts.filter_count_lines(count_line(100, 1_000_000, cycles=0), [100])

    def test_count_filter_allows_identical_duplicate_lines_but_rejects_conflicts(self):
        line = count_line(100, 1_000_000)
        self.assertEqual([line], counts.filter_count_lines(f"{line}\n{line}", [100]))
        with self.assertRaisesRegex(ValueError, "conflicting count lines"):
            counts.filter_count_lines(f"{line}\n{count_line(100, 1_100_000)}", [100])


class ReportTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)

    def write(self, name, lines):
        path = self.root / name
        path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return path

    def test_compares_the_same_blocks_and_names_the_baseline(self):
        master = self.write("master.log", [count_line(block, 1_000_000) for block in (100, 101, 102)])
        pr = self.write("pr.log", [count_line(100, 1_000_000), count_line(101, 1_000_000), count_line(102, 1_030_000)])
        text = report("--pr", pr, "--master", master, "--measured", "3", "--master-sha", "a" * 40, "--base-sha", "a" * 40)
        self.assertIn("| per block, mean of 3 clean paired blocks | master | PR | Δ |", text)
        self.assertIn("| **Instructions, whole block** | 1.00M | 1.01M | +1.00% |", text)
        self.assertIn("| **Cycles, whole block** | 0.50M | 0.51M | +1.00% |", text)
        self.assertIn("| &nbsp;&nbsp;transaction execution | 0.25M | 0.25M | +1.00% |", text)
        self.assertIn("Diagnostic per-block instruction deltas: median +0.00%, p90 +3.00%.", text)
        self.assertIn("| 102 | 10 | 1,000,000 | 1.00M | 1.03M | +3.00% |", text)
        self.assertIn("Baseline: master `aaaaaaaaaaaa`, the PR's base.", text)

    def test_mismatched_measured_sets_report_no_delta(self):
        master = self.write("master.log", [count_line(block, 1_000_000) for block in (100, 101, 102)])
        pr = self.write("pr.log", [count_line(block, 1_000_000) for block in (100, 101, 103)])
        text = report("--pr", pr, "--master", master, "--measured", "3")
        self.assertIn("Comparison unavailable (diagnostic-only)", text)
        self.assertIn("master-only blocks [102]", text)
        self.assertIn("PR-only blocks [103]", text)
        self.assertNotIn("| master | PR | Δ |", text)
        self.assertNotIn("+0.00%", text)

    def test_comparable_transaction_metadata_mismatch_report_no_delta(self):
        master = self.write("master.log", [count_line(100, 1_000_000, gas=1_000)])
        pr = self.write("pr.log", [count_line(100, 1_000_000, gas=2_000)])
        text = report("--pr", pr, "--master", master)
        self.assertIn("comparable transaction metadata differs", text)
        self.assertNotIn("| master | PR | Δ |", text)

    def test_missing_comparable_transaction_metadata_report_no_delta(self):
        master = self.write("master.log", [count_line(100, 1_000_000)])
        pr = self.write("pr.log", [count_line(100, 1_000_000).replace("gas=1000000 ", "")])
        text = report("--pr", pr, "--master", master)
        self.assertIn("comparable transaction metadata differs", text)
        self.assertNotIn("| master | PR | Δ |", text)

    def test_zero_whole_block_counter_is_unusable(self):
        master = self.write("master.log", [count_line(100, 1_000_000)])
        pr = self.write("pr.log", [count_line(100, 0).replace("cycles=0", "cycles=1")])
        text = report("--pr", pr, "--master", master)
        self.assertIn("missing instruction metrics", text)
        self.assertNotIn("| master | PR | Δ |", text)

    def test_says_when_master_is_not_the_prs_base(self):
        master = self.write("master.log", [count_line(100, 1_000_000)])
        pr = self.write("pr.log", [count_line(100, 1_000_000)])
        text = report("--pr", pr, "--master", master, "--master-sha", "b" * 40, "--base-sha", "a" * 40)
        self.assertIn("Baseline: master `bbbbbbbbbbbb`. The PR's base is `aaaaaaaaaaaa`", text)
        # Identical runs list no changed blocks.
        self.assertNotIn("<details>", text)

    def test_a_missing_baseline_shows_the_pr_run_alone(self):
        pr = self.write("pr.log", [count_line(100, 1_000_000)])
        text = report("--pr", pr, "--master", self.root / "absent.log")
        self.assertIn("| per block, mean of 1 usable blocks | PR |", text)
        self.assertIn("No master baseline with instruction counts was cached yet", text)
        # Without --master nothing was asked to compare, so nothing is said about a baseline.
        self.assertNotIn("No master baseline", report("--pr", pr))

    def test_labels_name_the_two_runs(self):
        first = self.write("run1.log", [count_line(100, 1_000_000)])
        second = self.write("run2.log", [count_line(100, 1_000_000)])
        text = report("--pr", second, "--master", first, "--labels", "run 1,run 2", "--title", "Run 2 against run 1")
        self.assertTrue(text.startswith("#### Run 2 against run 1\n"))
        self.assertIn("| per block, mean of 1 clean paired blocks | run 1 | run 2 | Δ |", text)
        self.assertNotIn("Baseline", text)
        missing = report("--pr", second, "--master", self.root / "absent.log", "--labels", "run 1,run 2")
        self.assertIn("run 1 has no counts to compare with; this is diagnostic-only run 2 data", missing)
        self.assertNotIn("master", missing)

    def test_windows_with_a_collection_or_multiplexed_counters_are_left_out_on_both_sides(self):
        master = self.write("master.log", [count_line(100, 1_000_000), count_line(101, 9_000_000, gc="1/0/0"), count_line(102, 1_000_000)])
        pr = self.write("pr.log", [count_line(100, 1_000_000), count_line(101, 1_000_000), count_line(102, 1_000_000, mux=1)])
        text = report("--pr", pr, "--master", master)
        # Block 101 is invalid in master and 102 in the PR: the clean shortfall is diagnostic-only.
        self.assertNotIn("| master | PR | Δ |", text)
        self.assertIn("⚠️ 2 blocks excluded from usable coverage (1 GC, 1 multiplexed counters).", text)
        self.assertIn("Paired clean coverage: 1/3 paired clean blocks; no deltas are reported.", text)

    def test_every_window_invalid_keeps_the_blocks_and_says_so(self):
        pr = self.write("pr.log", [count_line(100, 1_000_000, gc="1/0/0"), count_line(101, 1_000_000, mux=1)])
        text = report("--pr", pr)
        self.assertIn("| per block, mean of 0 usable blocks | PR |", text)
        self.assertIn("⚠️ Every measured block is contaminated or unusable", text)

    def test_a_baseline_of_other_blocks_shows_the_pr_run_alone(self):
        # A master run cached from another payload set or snapshot shares no block numbers with the PR run.
        master = self.write("master.log", [count_line(500, 1_000_000)])
        pr = self.write("pr.log", [count_line(100, 1_000_000), count_line(101, 1_000_000)])
        text = report("--pr", pr, "--master", master, "--master-sha", "b" * 40)
        self.assertIn("| per block, mean of 2 usable blocks | PR |", text)
        self.assertIn("Comparison unavailable (diagnostic-only)", text)
        self.assertIn("master-only blocks [500]", text)
        self.assertNotIn("Baseline: master", text)

    def test_nine_in_ten_is_the_ninetieth_percentile(self):
        # Ten blocks changed by 1% to 10%: nine of them are within 9%, not the maximum of 10%.
        master = self.write("master.log", [count_line(100 + i, 1_000_000) for i in range(10)])
        pr = self.write("pr.log", [count_line(100 + i, 1_000_000 + (i + 1) * 10_000) for i in range(10)])
        self.assertIn("p90 +9.00%.", report("--pr", pr, "--master", master))

    def test_phase_delta_requires_paired_phase_coverage(self):
        master = self.write("master.log", [count_line(100 + i, 1_000_000) for i in range(10)])
        pr_lines = [count_line(100 + i, 1_000_000) for i in range(10)]
        pr_lines[0] = pr_lines[0].replace(" cyc=250000/125000/125000", "")
        pr_lines[1] = pr_lines[1].replace(" cyc=250000/125000/125000", "")
        pr = self.write("pr.log", pr_lines)
        text = report("--pr", pr, "--master", master)
        self.assertIn("| **Instructions, whole block** | 1.00M | 1.00M | +0.00% |", text)
        self.assertIn("| &nbsp;&nbsp;transaction execution |  |  |  |", text)
        self.assertIn("Phase coverage shortfall (minimum 90% paired values)", text)

    def test_jit_windows_are_excluded_from_paired_coverage(self):
        master = self.write("master.log", [count_line(100, 1_000_000), count_line(101, 1_000_000, gc="", mux=0)])
        pr = self.write("pr.log", [count_line(100, 1_000_000), count_line(101, 1_000_000)])
        # JIT is not exposed by count_line; pin it in the serialized log to model Window.TryStop.
        master.write_text(
            "\n".join(
                line.replace("jit=0", "jit=1") if "block=101" in line else line
                for line in master.read_text(encoding="utf-8").splitlines()
            )
            + "\n",
            encoding="utf-8",
        )
        text = report("--pr", pr, "--master", master)
        self.assertIn("JIT", text)
        self.assertIn("Paired clean coverage: 1/2 paired clean blocks; no deltas are reported.", text)

    def test_a_run_without_counts_says_so(self):
        self.assertIn("No instruction counts were produced", report("--pr", self.root / "absent.log"))
        empty = self.write("empty.log", ["EXPB-COUNT unavailable: perf_event_open failed"])
        self.assertIn("No instruction counts were produced", report("--pr", empty))


if __name__ == "__main__":  # pragma: no cover
    unittest.main()
