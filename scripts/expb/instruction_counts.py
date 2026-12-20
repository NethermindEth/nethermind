#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

"""Per-block instruction counts of an EXPB run in the instructions mode, and their comparison with master.

A client run with NETHERMIND_COUNT_INSTRUCTIONS=1 logs one `EXPB-COUNT block=...` line per processed block: the
user-space instructions and cycles its processing thread retired, the bytes it allocated, and the split into
transaction execution, roots and commit.

  parse LOG CSV                                      keep the block lines of a run log as a CSV
  verify --log LOG --payloads FILE --indices FILE    keep exactly the measured block lines
  report --pr FILE [--master FILE]                   print the markdown section for the PR comment or the step summary

report reads either a run log (or its EXPB-COUNT lines) or a CSV written by parse.
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import re
import statistics
import sys
from pathlib import Path

ANSI = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")
BLOCK_LINE = re.compile(r"EXPB-COUNT block=(\d+)(.*)$")
FIELD = re.compile(r"(\w+)=(\S+)")
HEX_BLOCK = re.compile(r"0x[0-9a-fA-F]+\Z")

COLUMNS = [
    "block", "txs", "gas", "instr", "cycles", "alloc",
    "exec", "roots", "commit", "exec_cycles", "roots_cycles", "commit_cycles",
    "gc", "mux", "jit",
]
INTEGER_FIELDS = ("txs", "gas", "instr", "cycles", "alloc", "exec", "roots", "commit", "mux", "jit")

# (label, column): the instruction rows of the table, the whole block first.
PHASES = [
    ("Instructions, whole block", "instr"),
    ("transaction execution", "exec"),
    ("receipts and state root", "roots"),
    ("commit", "commit"),
]

# The same split in cycles; the phases come from the `cyc=exec/roots/commit` field.
CYCLE_PHASES = [
    ("Cycles, whole block", "cycles"),
    ("transaction execution", "exec_cycles"),
    ("receipts and state root", "roots_cycles"),
    ("commit", "commit_cycles"),
]

TOP_BLOCKS = 5
MINIMUM_CLEAN_COVERAGE = 0.9

DIAGNOSTIC_NOTE = (
    "Instruction and cycle counts are diagnostic-only measurements from the block-processing thread. They do not "
    "replace the regular wall-clock benchmark comparison and cannot establish a CPU-only verdict."
)


def parse_log(text: str) -> list[dict]:
    """The block lines of a run log, one row per block number (a block processed twice keeps its last line)."""
    if "EXPB-COUNT stopped:" in ANSI.sub("", text):
        raise ValueError("The instruction counter stopped; refusing incomplete counts.")
    rows: dict[int, dict] = {}
    for raw in text.splitlines():
        match = BLOCK_LINE.search(ANSI.sub("", raw))
        if not match:
            continue
        fields = dict(FIELD.findall(match.group(2)))
        if "instr" not in fields:
            continue
        row: dict = {"block": int(match.group(1))}
        for key in INTEGER_FIELDS:
            value = fields.get(key)
            row[key] = int(value) if value is not None and value.lstrip("-").isdigit() else None
        cycles = fields.get("cyc", "").split("/")
        for key, value in zip(("exec_cycles", "roots_cycles", "commit_cycles"), cycles if len(cycles) == 3 else []):
            row[key] = int(value) if value.isdigit() else None
        row["gc"] = fields.get("gc", "")
        rows[row["block"]] = row
    return [rows[number] for number in sorted(rows)]


def read_request_indices(path: Path) -> list[int]:
    """Read the unique zero-based EXPB payload indices from the validated timing table."""
    indices = []
    seen = set()
    for line_number, raw in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        value = raw.strip()
        if not value or not value.isdigit():
            raise ValueError(f"request index line {line_number} is not a non-negative integer")
        index = int(value)
        if index in seen:
            raise ValueError(f"request index {index} occurs more than once")
        seen.add(index)
        indices.append(index)
    if not indices:
        raise ValueError("the timing table contains no request indices")
    return indices


def read_expected_blocks(payloads: Path, indices: Path, data_dir: Path | None = None) -> list[int]:
    """Read JSON-RPC newPayload block numbers at EXPB's exact zero-based payload positions."""
    payloads = payloads if payloads.is_absolute() or data_dir is None else data_dir / payloads
    request_indices = read_request_indices(indices)
    wanted = set(request_indices)
    blocks = {}
    with payloads.open(encoding="utf-8") as handle:
        for line_index, raw in enumerate(handle):
            if line_index not in wanted:
                continue
            try:
                payload = json.loads(raw)
                block_number = payload["params"][0]["blockNumber"]
            except (KeyError, IndexError, TypeError, json.JSONDecodeError) as error:
                raise ValueError(f"payload line {line_index} has no newPayload blockNumber") from error
            if not isinstance(block_number, str) or not HEX_BLOCK.fullmatch(block_number):
                raise ValueError(f"payload line {line_index} has an invalid blockNumber")
            blocks[line_index] = int(block_number, 16)
            if len(blocks) == len(wanted):
                break
    missing = sorted(wanted.difference(blocks))
    if missing:
        raise ValueError(f"payload file has no line for request index {missing[0]}")
    expected_blocks = [blocks[index] for index in request_indices]
    if len(set(expected_blocks)) != len(expected_blocks):
        raise ValueError("request indices resolve to duplicate block numbers")
    return expected_blocks


def filter_count_lines(text: str, expected_blocks: list[int]) -> list[str]:
    """Keep the last valid count line for every expected block, rejecting incomplete runs."""
    clean = ANSI.sub("", text)
    if "EXPB-COUNT stopped:" in clean:
        raise ValueError("the instruction counter stopped; refusing incomplete counts")

    expected = set(expected_blocks)
    rows = {}
    signatures = {}
    for raw in clean.splitlines():
        match = BLOCK_LINE.search(raw)
        if not match:
            continue
        block = int(match.group(1))
        if block not in expected:
            continue
        fields = dict(FIELD.findall(match.group(2)))
        instruction_count = fields.get("instr")
        if instruction_count is None or not instruction_count.isdigit() or int(instruction_count) <= 0:
            raise ValueError(f"count line for expected block {block} has no valid instruction count")
        cycles = fields.get("cycles")
        if cycles is None or not cycles.isdigit() or int(cycles) <= 0:
            raise ValueError(f"count line for expected block {block} has no valid cycle count")
        signature = tuple(sorted(fields.items()))
        previous = signatures.get(block)
        if previous is not None and previous != signature:
            raise ValueError(f"conflicting count lines for expected block {block}")
        signatures[block] = signature
        rows[block] = raw

    missing = [block for block in expected_blocks if block not in rows]
    if missing:
        raise ValueError(f"no instruction count was logged for expected block {missing[0]}")
    return [rows[block] for block in sorted(expected)]


def write_csv(rows: list[dict], path: Path) -> None:
    with path.open("w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=COLUMNS)
        writer.writeheader()
        for row in rows:
            writer.writerow({key: "" if row.get(key) is None else row[key] for key in COLUMNS})


def read_csv(path: Path) -> list[dict]:
    rows: dict[int, dict] = {}
    with path.open(newline="", encoding="utf-8") as handle:
        for record in csv.DictReader(handle):
            row: dict = {"block": int(record["block"]), "gc": record.get("gc", "")}
            for key in COLUMNS:
                if key in ("block", "gc"):
                    continue
                value = record.get(key, "")
                row[key] = int(value) if value not in ("", None) else None
            rows[row["block"]] = row
    return [rows[number] for number in sorted(rows)]


def load(path: Path) -> list[dict]:
    """The rows of a CSV written by parse, or of a run log."""
    text = path.read_text(encoding="utf-8", errors="replace")
    return read_csv(path) if text.startswith("block,") else parse_log(text)


def measured(rows: list[dict], count: int | None) -> list[dict]:
    """The blocks EXPB measures: the last `count` blocks by number, after the snapshot's warm-up blocks."""
    rows = sorted(rows, key=lambda row: row["block"])
    return rows[-count:] if count and count < len(rows) else rows


def is_valid(row: dict) -> bool:
    """Counts are representative only when the counter window was not contaminated."""
    return (
        row.get("gc") in ("", "0/0/0")
        and row.get("mux") in (None, 0)
        and row.get("jit") in (None, 0)
    )


def invalid_reasons(row: dict) -> list[str]:
    """Return counter-window contamination reasons for a row."""
    reasons = []
    if row.get("gc") not in ("", "0/0/0"):
        reasons.append("GC")
    if row.get("mux") not in (None, 0):
        reasons.append("multiplexed counters")
    if row.get("jit") not in (None, 0):
        reasons.append("JIT")
    return reasons


def usable_metric(row: dict, key: str) -> bool:
    """Whether a metric is present and non-negative, with positive whole-block counters."""
    value = row.get(key)
    if not isinstance(value, int) or value < 0:
        return False
    return value > 0 if key in ("instr", "cycles") else True


def metric_pairs(master: list[dict], pr: list[dict], key: str) -> list[tuple[dict, dict]]:
    """Return rows with a valid counter window and the requested metric in both arms."""
    return [
        (before, after)
        for before, after in zip(master, pr)
        if is_valid(before) and is_valid(after) and usable_metric(before, key) and usable_metric(after, key)
    ]


def per_block(rows: list[dict], key: str) -> float | None:
    """The mean over usable values in one arm."""
    values = [row[key] for row in rows if usable_metric(row, key)]
    return sum(values) / len(values) if values else None


def change(before: float | None, after: float | None) -> str:
    if before is None or after is None or before == 0:
        return ""
    return f"{(after - before) / before * 100:+.2f}%"


def millions(value: float | None) -> str:
    return "" if value is None else f"{value / 1e6:,.2f}M"


def megabytes(value: float | None) -> str:
    return "" if value is None else f"{value / 1e6:,.2f} MB"


def percentile(values: list[float], share: float) -> float:
    """The nearest-rank percentile: the smallest value that `share` of the values do not exceed."""
    ordered = sorted(values)
    return ordered[max(0, math.ceil(share * len(ordered)) - 1)]


def block_set_mismatch(
    master: list[dict], pr: list[dict], expected_count: int | None,
) -> list[str]:
    """Describe why two measured arms cannot be compared."""
    reasons = []
    master_blocks = [row["block"] for row in master]
    pr_blocks = [row["block"] for row in pr]
    if expected_count is not None:
        if len(master_blocks) != expected_count:
            reasons.append(f"{len(master_blocks)}/{expected_count} measured blocks in the master arm")
        if len(pr_blocks) != expected_count:
            reasons.append(f"{len(pr_blocks)}/{expected_count} measured blocks in the PR arm")
    if len(master_blocks) != len(set(master_blocks)) or len(pr_blocks) != len(set(pr_blocks)):
        reasons.append("duplicate measured block numbers")
    missing_instructions = [
        f"{arm} block {row['block']} has no instruction count"
        for arm, rows in (("master", master), ("PR", pr))
        for row in rows
        if not usable_metric(row, "instr")
    ]
    if missing_instructions:
        reasons.append("missing instruction metrics: " + ", ".join(missing_instructions[:TOP_BLOCKS]))
    master_set = set(master_blocks)
    pr_set = set(pr_blocks)
    if master_set != pr_set:
        only_master = sorted(master_set - pr_set)
        only_pr = sorted(pr_set - master_set)
        if only_master:
            reasons.append(f"master-only blocks {only_master[:TOP_BLOCKS]}")
        if only_pr:
            reasons.append(f"PR-only blocks {only_pr[:TOP_BLOCKS]}")
    if master_set == pr_set:
        by_master = {row["block"]: row for row in master}
        by_pr = {row["block"]: row for row in pr}
        metadata_mismatches = []
        for block in sorted(master_set):
            for key in ("txs", "gas"):
                before = by_master[block].get(key)
                after = by_pr[block].get(key)
                if (before is None) != (after is None):
                    metadata_mismatches.append(f"block {block} {key} is missing in one arm")
                elif before is not None and after is not None and before != after:
                    metadata_mismatches.append(f"block {block} {key} {before} != {after}")
        if metadata_mismatches:
            reasons.append("comparable transaction metadata differs: " + ", ".join(metadata_mismatches[:TOP_BLOCKS]))
    return reasons


def render(
    title: str,
    pr: list[dict],
    master: list[dict] | None,
    *,
    labels: tuple[str, str] = ("master", "PR"),
    baseline_missing: bool = False,
    master_sha: str = "",
    base_sha: str = "",
    expected_count: int | None = None,
) -> str:
    """Render diagnostic counts and a comparison only when measured arms are safely pairable.

    `baseline_missing` says a comparison was asked for but there was no baseline to compare with. A comparison
    requires the exact measured block set, matching comparable transaction metadata, and at least
    90% paired clean coverage for every metric row that gets a delta.
    """
    before_label, after_label = labels
    lines = [f"#### {title}", ""]
    if not pr:
        lines.append(DIAGNOSTIC_NOTE)
        lines.append("")
        lines.append("No instruction counts were produced: the client logged no `EXPB-COUNT` block lines.")
        return "\n".join(lines) + "\n"

    original_pr = pr
    original_master = master
    shared = bool(master)
    comparison_issues: list[str] = []
    coverage_shortfall: str | None = None
    paired_coverage: list[str] = []
    if shared:
        comparison_issues = block_set_mismatch(master, pr, expected_count)
        if not comparison_issues:
            by_block = {row["block"]: row for row in master}
            paired = [(by_block[row["block"]], row) for row in pr]
            master = [before for before, _ in paired]
            pr = [after for _, after in paired]
        else:
            # Never turn a partial overlap into a favorable comparison. Keep the PR arm diagnostic-only.
            shared = False

    if shared:
        clean_pairs = [(before, after) for before, after in zip(master, pr) if is_valid(before) and is_valid(after)]
        report_pr = [after for _, after in clean_pairs]
        report_master = [before for before, _ in clean_pairs]
        excluded = len(pr) - len(clean_pairs)
        total_blocks = len(pr)
        paired_coverage = [
            f"{label.lower()} {len(metric_pairs(report_master, report_pr, key))}/{total_blocks}"
            for label, key in PHASES + CYCLE_PHASES
        ]
        if total_blocks and len(clean_pairs) / total_blocks < MINIMUM_CLEAN_COVERAGE:
            coverage_shortfall = f"{len(clean_pairs)}/{total_blocks} paired clean blocks"
            comparison_issues.append(
                f"paired clean coverage is {coverage_shortfall}; required {MINIMUM_CLEAN_COVERAGE:.0%}"
            )
            shared = False
            report_pr = [row for row in pr if is_valid(row)]
            report_master = []
    else:
        report_pr = [row for row in pr if is_valid(row)]
        report_master = []
        excluded = len(original_pr) - len(report_pr)
        total_blocks = len(original_pr)

    lines.append(DIAGNOSTIC_NOTE)
    lines.append("")

    if shared:
        lines.append(f"| per block, mean of {len(report_pr)} clean paired blocks | {before_label} | {after_label} | Δ |")
        lines.append("|---|---:|---:|---:|")
    else:
        lines.append(f"| per block, mean of {len(report_pr)} usable blocks | {after_label} |")
        lines.append("|---|---:|")

    def row(label: str, before: str, after: str, delta: str) -> None:
        lines.append(f"| {label} | {before} | {after} | {delta} |" if shared else f"| {label} | {after} |")

    phase_shortfalls: list[str] = []

    def paired_means(key: str, label: str) -> tuple[float | None, float | None]:
        pairs = metric_pairs(report_master, report_pr, key)
        required = math.ceil(total_blocks * MINIMUM_CLEAN_COVERAGE)
        if total_blocks and len(pairs) < required:
            phase_shortfalls.append(f"{label} {len(pairs)}/{total_blocks}")
            return None, None
        return (
            per_block([pair[0] for pair in pairs], key),
            per_block([pair[1] for pair in pairs], key),
        )

    for index, (label, key) in enumerate(PHASES):
        name = f"**{label}**" if index == 0 else f"&nbsp;&nbsp;{label}"
        if shared:
            before, after = paired_means(key, label)
        else:
            before = None
            after = per_block(report_pr, key)
        row(name, millions(before), millions(after), change(before, after))

    # Cycles per phase: a phase that runs beside another thread's work can take more cycles for the same instructions.
    for index, (label, key) in enumerate(CYCLE_PHASES):
        name = f"**{label}**" if index == 0 else f"&nbsp;&nbsp;{label}"
        if shared:
            before, after = paired_means(key, label)
        else:
            before = None
            after = per_block(report_pr, key)
        row(name, millions(before), millions(after), change(before, after))
    if shared:
        alloc_before, alloc_after = paired_means("alloc", "allocated")
    else:
        alloc_before = None
        alloc_after = per_block(report_pr, "alloc")
    row("Allocated", megabytes(alloc_before), megabytes(alloc_after), change(alloc_before, alloc_after))
    lines.append("")

    if shared:
        deltas = [
            ((after["instr"] - before["instr"]) / before["instr"], before, after)
            for before, after in metric_pairs(report_master, report_pr, "instr")
            if before["instr"]
        ]
        if deltas:
            changes = [item[0] * 100 for item in deltas]
            lines.append(
                f"Diagnostic per-block instruction deltas: median {statistics.median(changes):+.2f}%, "
                f"p90 {percentile(changes, 0.9):+.2f}%."
            )
            lines.append("")
        largest = sorted(deltas, key=lambda item: abs(item[0]), reverse=True)[:TOP_BLOCKS]
        if largest and largest[0][0] != 0:
            lines.append("<details><summary>Blocks that changed most</summary>")
            lines.append("")
            lines.append(f"| block | txs | gas | {before_label} | {after_label} | Δ |")
            lines.append("|---:|---:|---:|---:|---:|---:|")
            for _, before, after in largest:
                txs = "" if after.get("txs") is None else after["txs"]
                gas = "" if after.get("gas") is None else f"{after['gas']:,}"
                lines.append(
                    f"| {after['block']} | {txs} | {gas} | {millions(before['instr'])} | "
                    f"{millions(after['instr'])} | {change(before['instr'], after['instr'])} |"
                )
            lines.append("")
            lines.append("</details>")
            lines.append("")

    if total_blocks and excluded and report_pr:
        reasons = {}
        if shared or coverage_shortfall is not None:
            master_by_block = {row["block"]: row for row in original_master}
            pr_by_block = {row["block"]: row for row in original_pr}
            rows_to_explain = [
                (master_by_block.get(block), pr_by_block.get(block))
                for block in sorted(set(master_by_block) | set(pr_by_block))
            ]
            reason_sets = [
                {
                    reason
                    for candidate in pair
                    if candidate is not None
                    for reason in invalid_reasons(candidate)
                }
                for pair in rows_to_explain
            ]
        else:
            reason_sets = [set(invalid_reasons(row)) for row in original_pr]
        for row_reasons in reason_sets:
            for reason in row_reasons:
                reasons[reason] = reasons.get(reason, 0) + 1
        reason_text = ", ".join(f"{count} {reason}" for reason, count in reasons.items())
        lines.append(
            f"⚠️ {excluded} block{'s' if excluded != 1 else ''} excluded from usable coverage"
            + (f" ({reason_text})" if reason_text else "")
            + "."
        )
        lines.append("")
    elif excluded:
        lines.append("⚠️ Every measured block is contaminated or unusable; no comparison delta is reported.")
        lines.append("")

    if total_blocks:
        if coverage_shortfall is not None:
            lines.append(f"Paired clean coverage: {coverage_shortfall}; no deltas are reported.")
            lines.append("Paired valid coverage: " + "; ".join(paired_coverage) + ".")
        elif shared:
            lines.append("Paired valid coverage: " + "; ".join(paired_coverage) + ".")
        else:
            lines.append(f"Usable PR coverage: {len(report_pr)}/{total_blocks} measured blocks.")
        lines.append("")

    if phase_shortfalls:
        lines.append(
            "⚠️ Phase coverage shortfall (minimum 90% paired values): "
            + "; ".join(phase_shortfalls)
            + "; affected deltas are not reported."
        )
        lines.append("")

    if comparison_issues:
        lines.append(
            "⚠️ Comparison unavailable (diagnostic-only): the measured data does not satisfy paired block, metadata, "
            "or clean-coverage requirements; no deltas are reported."
        )
        lines.append("Details: " + "; ".join(comparison_issues) + ".")
        lines.append("")

    if shared and master_sha:
        if base_sha and master_sha != base_sha:
            lines.append(
                f"Baseline: master `{master_sha[:12]}`. The PR's base is `{base_sha[:12]}`, so commits merged in "
                "between count as part of the change."
            )
        else:
            lines.append(f"Baseline: master `{master_sha[:12]}`, the PR's base.")
        lines.append("")
    elif baseline_missing and labels == ("master", "PR"):
        lines.append(
            "No master baseline with instruction counts was cached yet; this is diagnostic-only PR data, not a "
            "comparison. The next successful `master` push run creates one."
        )
        lines.append("")
    elif baseline_missing:
        lines.append(f"{before_label} has no counts to compare with; this is diagnostic-only {after_label} data, not a comparison.")
        lines.append("")

    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)

    parse = commands.add_parser("parse", help="keep a run log's block lines as a CSV")
    parse.add_argument("log", type=Path)
    parse.add_argument("csv", type=Path)

    verify = commands.add_parser("verify", help="keep exactly the measured block lines from a run log")
    verify.add_argument("--log", type=Path, required=True)
    verify.add_argument("--payloads", type=Path, required=True, help="the scenario's JSONL payload file")
    verify.add_argument("--indices", type=Path, required=True, help="validated zero-based timing-table request indices")
    verify.add_argument("--data-dir", type=Path, help="base directory for a relative payloads path")
    verify.add_argument("--output", type=Path, required=True)

    report = commands.add_parser("report", help="print the markdown section")
    report.add_argument("--pr", type=Path, required=True, help="the run to report")
    report.add_argument("--master", type=Path, help="the run to compare with; a missing file says there is no baseline")
    report.add_argument("--title", default="Instruction counts")
    report.add_argument("--labels", default="master,PR", help="column names of the two runs, BEFORE,AFTER")
    report.add_argument("--measured", type=int, help="compare only the last N blocks, the ones EXPB measures")
    report.add_argument("--master-sha", default="")
    report.add_argument("--base-sha", default="")

    args = parser.parse_args(argv)
    if args.command == "parse":
        rows = parse_log(args.log.read_text(encoding="utf-8", errors="replace"))
        write_csv(rows, args.csv)
        print(f"{len(rows)} blocks counted")
        return 0

    if args.command == "verify":
        try:
            expected_blocks = read_expected_blocks(args.payloads, args.indices, args.data_dir)
            lines = filter_count_lines(args.log.read_text(encoding="utf-8", errors="replace"), expected_blocks)
        except (OSError, ValueError) as error:
            print(f"Instruction count validation failed: {error}", file=sys.stderr)
            return 2
        args.output.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return 0

    before_label, _, after_label = args.labels.partition(",")
    pr = measured(load(args.pr), args.measured) if args.pr.is_file() else []
    master = measured(load(args.master), args.measured) if args.master and args.master.is_file() else None
    sys.stdout.write(
        render(
            args.title,
            pr,
            master,
            labels=(before_label or "master", after_label or "PR"),
            baseline_missing=args.master is not None and not master,
            master_sha=args.master_sha,
            base_sha=args.base_sha,
            expected_count=args.measured,
        )
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
