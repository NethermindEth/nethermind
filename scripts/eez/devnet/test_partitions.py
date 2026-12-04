import copy
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import partitions
import prepare


class PartitionTests(unittest.TestCase):
    def test_partition_captures_genesis_then_runs_scenario_before_full_prefix(self):
        first = 'bash "$NETHERMIND_OBSERVE_SCRIPT" verify-eezl2-deployment'
        scenario = 'bash "$HERE/scripts/run-protocol-e2e.sh"'
        selected = 'bash "$NETHERMIND_OBSERVE_SCRIPT" run-protocol-e2e'
        source = first + "\n" + scenario + "\n" + selected
        changed = prepare.partition_observations(source, ["verify-eezl2-deployment", "run-protocol-e2e"])
        genesis = 'bash "$NETHERMIND_OBSERVE_SCRIPT" genesis'
        self.assertLess(changed.index(genesis), changed.index(scenario))
        self.assertLess(changed.index(scenario), changed.index(first))
        self.assertLess(changed.index(first), changed.index(selected))
        for value, names in ((source.replace(first, ""), ["initial", "run-protocol-e2e"]),
                             (source + selected, ["initial", "run-protocol-e2e"]), (source, ["initial"])):
            with self.subTest(source=value, names=names), self.assertRaises(ValueError):
                prepare.partition_observations(value, names)

    def test_driver_keeps_selected_script_and_removes_only_other_suite_calls(self):
        driver = self.driver()
        with tempfile.TemporaryDirectory() as directory:
            changed, hooks = partitions.adapt_driver(driver, Path(directory), "rollup0", "ingress")
        self.assertEqual(["verify-eezl2-deployment", "verify-ingress-admission"], hooks)
        self.assertIn('bash "$HERE/scripts/verify-ingress-admission.sh"', changed)
        self.assertNotIn('bash "$HERE/scripts/run-protocol-e2e.sh"', changed)
        self.assertNotIn('bash "$NETHERMIND_OBSERVE_SCRIPT" recovery', changed)
        self.assertNotIn("misleading-full-pass", changed)
        with self.assertRaises(AssertionError):
            partitions.adapt_driver(driver + 'bash "$NETHERMIND_OBSERVE_SCRIPT" new-suite\n', Path("unused"), "rollup0", "ingress")
        with self.assertRaises(ValueError):
            partitions.adapt_driver(driver.replace('bash "$HERE/scripts/verify-ingress-admission.sh"', ""), Path("unused"), "rollup0", "ingress")

    def test_driver_retains_cleanup_and_failure_status_but_leaves_teardown_to_outer_wrapper(self):
        for status in (0, 7):
            with self.subTest(status=status), tempfile.TemporaryDirectory() as directory:
                changed, _ = partitions.adapt_driver(self.driver(), Path(directory), "rollup0", "ingress")
                result = subprocess.run(["bash", "-c", changed], capture_output=True, text=True, timeout=10,
                    env={**os.environ, "HERE": directory, "RESULT_DIR": directory,
                         "NETHERMIND_OBSERVE_SCRIPT": "observe", "EEZ_PARTITION_SCRIPT": "scope",
                         "EEZ_SUITE": "ingress", "SCENARIO_EXIT": str(status)})
                self.assertEqual(result.returncode, status, result.stderr)
                self.assertEqual(result.stdout.count("upstream-cleanup:" + str(status)), 1)
                self.assertNotIn("unexpected-teardown", result.stdout)
                self.assertEqual("upstream-result:pass" in result.stdout, status == 0)
        teardown = '    bash "$HERE/stop.sh" || true\n'
        for source in (self.driver().replace(teardown, ""), self.driver().replace(teardown, teardown * 2),
                       self.driver().replace(teardown, teardown + "    changed_cleanup_step\n")):
            with self.subTest(source=source), self.assertRaises(ValueError):
                partitions.adapt_driver(source, Path("unused"), "rollup0", "ingress")

    def test_report_requires_original_result_candidate_and_every_observation(self):
        for mutation in (None, "missing-observation", "failed-observation", "failed-result", "wrong-source", "missing-candidate"):
            with self.subTest(mutation=mutation), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                manifest = {"profile": "rollup0", "revision": "a" * 40, "core_revision": "b" * 40}
                plan = self.coverage_plan("rollup0")
                plan["upstream"] = manifest
                result = {"profile": "rollup0", "suite": "wave-mixed", "result": "pass", "exit_code": 0,
                          "commits": {"root": manifest["revision"], "protocol": manifest["core_revision"]}}
                if mutation == "failed-result": result["result"] = "fail"
                if mutation == "wrong-source": result["commits"]["root"] = "c" * 40
                files = {"upstream.json": manifest, "partitions.json": plan, "result.json": result,
                         "scenario-hooks.json": ["verify-eezl2-deployment", "verify-cross-chain-waves"],
                         "verify-eezl2-deployment.json": {"result": "pass"},
                         "verify-cross-chain-waves.json": {"result": "fail" if mutation == "failed-observation" else "pass"},
                         "candidate-prover.json": {"result": "pass"}}
                if mutation == "missing-observation": del files["verify-cross-chain-waves.json"]
                if mutation == "missing-candidate": del files["candidate-prover.json"]
                for name, value in files.items(): (root / name).write_text(json.dumps(value))
                with patch.dict(os.environ, {"EEZ_PROFILE": "rollup0", "EEZ_SUITE": "wave-mixed", "GITHUB_SHA": "d" * 40}):
                    if mutation is None:
                        partitions.report(root)
                        self.assertEqual("pass", json.loads((root / "partition.json").read_text())["result"])
                    else:
                        with self.assertRaises((AssertionError, ValueError, FileNotFoundError)):
                            partitions.report(root)
                        self.assertFalse((root / "partition.json").exists())

    def test_composer_report_requires_a_passed_candidate_composer(self):
        for composer in ("pass", "fail", None):
            with self.subTest(composer=composer), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                manifest = {"profile": "rollupx", "revision": "a" * 40, "core_revision": "b" * 40}
                plan = self.coverage_plan("rollupx")
                plan["upstream"] = manifest
                files = {"upstream.json": manifest, "partitions.json": plan,
                         "result.json": {"profile": "rollupx", "suite": "composer", "result": "pass", "exit_code": 0,
                                         "commits": {"root": manifest["revision"], "protocol": manifest["core_revision"]}},
                         "scenario-hooks.json": ["verify-eezl2-deployment", "verify-cross-chain-waves"],
                         "verify-eezl2-deployment.json": {"result": "pass"}, "verify-cross-chain-waves.json": {"result": "pass"},
                         "candidate-follower.json": {"result": "pass"}}
                if composer: files["composer/composer.json"] = {"result": composer}
                for name, value in files.items():
                    (root / name).parent.mkdir(exist_ok=True)
                    (root / name).write_text(json.dumps(value))
                with patch.dict(os.environ, {"EEZ_PROFILE": "rollupx", "EEZ_SUITE": "composer", "GITHUB_SHA": "d" * 40}):
                    if composer == "pass":
                        partitions.report(root)
                    else:
                        with self.assertRaises((AssertionError, ValueError, FileNotFoundError)):
                            partitions.report(root)
                self.assertEqual(composer == "pass", (root / "partition.json").exists())

    def test_plan_uses_current_supported_targets_and_assigns_each_once(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            driver = root / "testing/kurtosis/scripts/run-protocol-e2e.sh"
            driver.parent.mkdir(parents=True)
            driver.write_text("SUPPORTED_TARGETS=(\n one_way # comment\n multi_tx\n new_target\n)\n")
            result = partitions.plan(root, {"profile": "rollup0"})
            targets = result["suites"]["protocol"]["targets"]
            self.assertCountEqual(["one_way", "multi_tx", "new_target"], targets)
            self.assertEqual(len(targets), len(set(targets)))

    def test_native_plan_includes_marked_scenarios_in_the_complete_upstream_inventory(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            names = ["bridge", "bridgeL2", "case2", "case3", "case4", "excluded"]
            for name in names:
                path = root / "eez-core-protocol/script/e2e/scenarios/group" / name / "E2E.s.sol"
                path.parent.mkdir(parents=True)
                path.write_text("// E2E_EXCLUDE_FROM_ALL: local only\n" if name == "excluded" else "original assertion")
            result = partitions.plan(root, {"profile": "rollupx"})
            self.assertCountEqual(names, result["protocol_cases"])
            self.assertEqual(result["protocol_cases"], result["suites"]["protocol"]["targets"])

    def test_scope_cannot_claim_unexecuted_full_suite(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            value = {"result": "pass", "exit_code": 0, "commits": {}, "images": {}, "proof_flow": {},
                     "state_chaining": "pass", "modes": ["inbound", "outbound"], "safe_head_convergence": "pass"}
            (root / "result.json").write_text(json.dumps(value))
            with patch.dict(os.environ, {"EEZ_PROFILE": "rollupx", "EEZ_SUITE": "wave-mixed", "GITHUB_SHA": "a" * 40}):
                partitions.scope(root)
            result = json.loads((root / "result.json").read_text())
            self.assertFalse(result["suite_complete"])
            self.assertNotIn("state_chaining", result)
            self.assertNotIn("modes", result)

    def test_wave_partitions_keep_original_command_arguments(self):
        original = '''#!/usr/bin/env bash
for mode in inbound outbound mixed; do
    run_check "cross-chain-wave-$mode" env EEZ_WAVE_MODE="$mode" EEZ_WAVE_COUNT=1 EEZ_INCLUDE_REVERTS=1 bash "$HERE/cross-chain-wave.sh"
done

run_check "cross-chain-wave-mixed-pure" env EEZ_WAVE_MODE=mixed-pure EEZ_WAVE_COUNT="${EEZ_MIXED_PURE_WAVE_COUNT:-3}" bash "$HERE/cross-chain-wave.sh"

run_check "state-chaining" bash "$HERE/verify-state-chaining.sh"
'''
        for suite, selected in partitions.wave_groups("rollupx").items():
            with self.subTest(selected=selected), tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "waves.sh"
                path.write_text(original)
                partitions.adapt_waves(path, selected)
                adapted = path.read_text()
                self.assertIn("EEZ_INCLUDE_REVERTS=1", adapted)
                self.assertIn("EEZ_WAVE_COUNT=1", adapted)
                modes = "inbound outbound" if suite == "recovery" else "inbound mixed" if suite == "wave-mixed" else "inbound"
                self.assertIn("for mode in " + modes + "; do", adapted)
                if suite == "wave-mixed-pure":
                    self.assertIn("${EEZ_MIXED_PURE_WAVE_COUNT:-3}", adapted)
                    self.assertLess(adapted.index("for mode in inbound; do"), adapted.index('run_check "cross-chain-wave-mixed-pure"'))
                elif suite == "wave-state-chaining":
                    self.assertIn('bash "$HERE/verify-state-chaining.sh"', adapted)
                    self.assertLess(adapted.index("for mode in inbound; do"), adapted.index('run_check "state-chaining"'))

    def test_aggregate_rejects_missing_duplicate_failed_or_changed_partitions(self):
        revision = "a" * 40
        for failure in (None, "missing", "duplicate", "failed", "candidate", "source", "plan", "missing-target", "duplicate-target", "missing-inbound"):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                records = []
                for profile in partitions.PROFILES:
                    plan = self.coverage_plan(profile)
                    if failure == "missing-target": plan["suites"]["protocol"]["targets"] = ["bridge"]
                    if failure == "duplicate-target": plan["suites"]["protocol"]["targets"] = ["bridge", "bridge"]
                    if failure == "missing-inbound": plan["suites"]["wave-mixed"]["waves"] = ["mixed"]
                    for suite in partitions.suites(profile):
                        records.append({"result": "pass", "profile": profile, "suite": suite,
                                        "candidate_revision": revision, "upstream": plan["upstream"], "plan": copy.deepcopy(plan)})
                if failure == "missing": records.pop()
                if failure == "duplicate": records.append(copy.deepcopy(records[0]))
                if failure == "failed": records[0]["result"] = "fail"
                if failure == "candidate": records[0]["candidate_revision"] = "b" * 40
                if failure == "source": records[0]["upstream"] = {"profile": "other"}
                if failure == "plan": records[0]["plan"]["unexpected"] = True
                for index, record in enumerate(records):
                    path = root / str(index)
                    path.mkdir()
                    (path / "partition.json").write_text(json.dumps(record))
                with patch.dict(os.environ, {"GITHUB_SHA": revision}):
                    if failure is None:
                        partitions.aggregate(root)
                        self.assertEqual("pass", json.loads((root / "summary.json").read_text())["result"])
                    else:
                        with self.assertRaises((ValueError, AssertionError)):
                            partitions.aggregate(root)
                        self.assertFalse((root / "summary.json").exists())

    def test_smoke_retains_live_prover_and_native_reorg_coverage(self):
        self.assertEqual(["recovery"], partitions.suites("rollup0", "smoke"))
        self.assertEqual(["embedded-queue_reorg"], partitions.suites("rollupx", "smoke"))
        with self.assertRaises(ValueError):
            partitions.suites("rollup0", "unknown")

    def test_smoke_requires_both_profiles_and_cannot_claim_full_coverage(self):
        for failure in (None, "missing", "duplicate", "candidate"):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                records = []
                for profile in partitions.PROFILES:
                    plan = self.coverage_plan(profile)
                    for suite in partitions.suites(profile, "smoke"):
                        records.append({"result": "pass", "profile": profile, "suite": suite,
                                        "candidate_revision": "a" * 40, "upstream": plan["upstream"], "plan": plan})
                if failure == "missing": records.pop()
                if failure == "duplicate": records.append(copy.deepcopy(records[0]))
                if failure == "candidate": records[0]["candidate_revision"] = "b" * 40
                for index, record in enumerate(records):
                    path = root / str(index)
                    path.mkdir()
                    (path / "partition.json").write_text(json.dumps(record))
                with patch.dict(os.environ, {"GITHUB_SHA": "a" * 40}):
                    with self.assertRaises(ValueError):
                        partitions.aggregate(root)
                    if failure is None:
                        partitions.aggregate(root, "smoke")
                        self.assertEqual("smoke", json.loads((root / "summary.json").read_text())["selection"])
                    else:
                        with self.assertRaises((ValueError, AssertionError)):
                            partitions.aggregate(root, "smoke")
                        self.assertFalse((root / "summary.json").exists())

    def test_full_native_protocol_cannot_pass_with_missing_or_incomplete_evidence(self):
        for failure in (None, "targets", "passed", "duplicate", "suite", "causal"):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                manifest = {"profile": "rollupx", "revision": "a" * 40, "core_revision": "b" * 40}
                plan = self.coverage_plan("rollupx")
                plan["upstream"] = manifest
                protocol = {"protocol_commit": manifest["core_revision"], "targets": ["bridge", "bridgeL2"],
                    "passed": ["bridge", "bridgeL2"], "failed": [], "suite": {"complete": True},
                    "evidence_complete": True, "accounting": {"valid": True},
                    "causal_coverage": {"complete": True}, "semantic_blob_coverage": {"complete": True}}
                if failure == "targets": protocol["targets"] = ["bridge"]
                if failure == "passed": protocol["passed"] = ["bridge"]
                if failure == "duplicate": protocol["passed"].append("bridge")
                if failure == "suite": protocol["suite"]["complete"] = False
                if failure == "causal": protocol["causal_coverage"]["complete"] = False
                files = {"upstream.json": manifest, "partitions.json": plan,
                    "result.json": {"result": "pass", "exit_code": 0, "profile": "rollupx", "suite": "protocol",
                        "commits": {"root": manifest["revision"], "protocol": manifest["core_revision"]}},
                    "scenario-hooks.json": ["verify-eezl2-deployment", "run-protocol-e2e"],
                    "verify-eezl2-deployment.json": {"result": "pass"},
                    "run-protocol-e2e.json": {"result": "pass"}, "candidate-follower.json": {"result": "pass"},
                    "protocol-e2e/summary.json": protocol}
                for name, value in files.items():
                    target = root / name
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_text(json.dumps(value))
                with patch.dict(os.environ, {"EEZ_PROFILE": "rollupx", "EEZ_SUITE": "protocol", "GITHUB_SHA": "d" * 40}):
                    if failure is None:
                        partitions.report(root)
                        self.assertEqual("pass", json.loads((root / "partition.json").read_text())["result"])
                    else:
                        with self.assertRaises((ValueError, AssertionError)):
                            partitions.report(root)
                        self.assertFalse((root / "partition.json").exists())

    def test_fault_restart_waits_for_front_transport_without_replaying_transactions(self):
        for permanent_failure in (False, True):
            with self.subTest(permanent_failure=permanent_failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                scripts = root / "scripts"
                scripts.mkdir()
                original = """set -euo pipefail
L1F=http://front.test
wait_l2_rpc() { :; }
retry() { for attempt in 1 2 3; do if "$@"; then return 0; fi; done; return 1; }
wait_l2_rpc
replayed=original
[[ "$replayed" == original ]]
[[ -s "$RESULT_DIR/probes" && "$(cat "$RESULT_DIR/probes")" -ge 2 ]]
printf 'original-safe-prefix-and-fresh-transaction-assertions\\n'
"""
                script = scripts / "verify-fault-recovery.sh"
                script.write_text(original)
                library = scripts / "lib.sh"
                raw = 'resp=$(curl "$front" -d "$raw" 2>/dev/null); rc=$?'
                library.write_text(raw)
                probe = root / "cast"
                probe.write_text("""#!/usr/bin/env bash
[[ "$*" == 'chain-id --rpc-url http://front.test' ]] || exit 9
count=$(cat "$RESULT_DIR/probes" 2>/dev/null || echo 0)
count=$((count + 1))
echo "$count" > "$RESULT_DIR/probes"
[[ "$PERMANENT_FAILURE" == false && "$count" -ge 2 ]] || exit 56
echo 7331
""")
                probe.chmod(0o755)
                changed, hooks = partitions.adapt_driver(self.driver(), root, "rollup0", "faults")
                self.assertEqual(["verify-eezl2-deployment", "verify-fault-recovery"], hooks)
                self.assertIn('bash "$HERE/scripts/verify-fault-recovery.sh"', changed)
                addition = 'retry timeout 5s cast chain-id --rpc-url "$L1F" >/dev/null\n'
                self.assertEqual(original, script.read_text().replace(addition, ""), "original scenario and assertions remain unchanged")
                self.assertEqual(raw, library.read_text(), "the upstream submission and transport error handling remain unchanged")
                result = subprocess.run(["bash", str(script)], capture_output=True, text=True, timeout=10,
                    env={**os.environ, "PATH": str(root) + os.pathsep + os.environ["PATH"], "RESULT_DIR": str(root),
                         "PERMANENT_FAILURE": str(permanent_failure).lower()})
                if permanent_failure:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertNotIn("original-safe-prefix-and-fresh-transaction-assertions", result.stdout)
                else:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertIn("original-safe-prefix-and-fresh-transaction-assertions", result.stdout)
                self.assertEqual(int((root / "probes").read_text()), 3 if permanent_failure else 2)

    def test_fault_readiness_preserves_legacy_and_current_submission_helpers(self):
        for raw in ('resp=$(curl "$front" -d "$raw" 2>/dev/null); rc=$?',
                    'if resp=$(curl "$front" -d "$raw" 2>/dev/null); then rc=0; else rc=$?; fi'):
            with self.subTest(raw=raw), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                scripts = root / "scripts"
                scripts.mkdir()
                library = scripts / "lib.sh"
                library.write_text(raw)
                script = scripts / "verify-fault-recovery.sh"
                original = "wait_l2_rpc\nreplayed=original\n"
                script.write_text(original)

                partitions.adapt_fault_readiness(root)

                self.assertEqual(library.read_text(), raw, "upstream transport and submission behavior is not rewritten")
                self.assertEqual(script.read_text().replace('retry timeout 5s cast chain-id --rpc-url "$L1F" >/dev/null\n', ""), original)

    def test_fault_readiness_rejects_missing_or_ambiguous_upstream_boundaries(self):
        for malformed in ("missing-ready", "duplicate-ready"):
            with self.subTest(malformed=malformed), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                scripts = root / "scripts"
                scripts.mkdir()
                ready = "wait_l2_rpc\nreplayed=original\n"
                (scripts / "verify-fault-recovery.sh").write_text("" if malformed == "missing-ready" else ready * (2 if malformed == "duplicate-ready" else 1))
                before = {p: p.read_text() for p in scripts.iterdir()}
                with self.assertRaises(ValueError):
                    partitions.adapt_fault_readiness(root)
                self.assertEqual(before, {p: p.read_text() for p in scripts.iterdir()}, "failed adaptation must not partially rewrite the source")

    @staticmethod
    def coverage_plan(profile):
        result = {"upstream": {"profile": profile}, "protocol_cases": ["bridge", "bridgeL2"],
                  "suites": {suite: {} for suite in partitions.suites(profile)}}
        result["suites"]["protocol"]["targets"] = ["bridge", "bridgeL2"]
        for suite, waves in partitions.wave_groups(profile).items():
            result["suites"][suite]["waves"] = list(waves)
        return result

    @staticmethod
    def driver():
        driver = '''set -euo pipefail
bash() {
    if [[ "$1" == */stop.sh ]]; then echo unexpected-teardown; return 0; fi
    if [[ "$1" == */verify-ingress-admission.sh ]]; then return "${SCENARIO_EXIT:-0}"; fi
}
python3() { :; }
write_result() { echo "upstream-result:$1"; }
cleanup() {
    local status=$?
    trap - EXIT
    echo "upstream-cleanup:$status"
    bash "$HERE/stop.sh" || true
    exit "$status"
}
trap cleanup EXIT
'''
        for name in ("verify-eezl2-deployment", "verify-cross-chain-waves", "run-protocol-e2e",
                     "verify-ingress-admission", "verify-fault-recovery"):
            driver += 'bash "$HERE/scripts/' + name + '.sh"\nbash "$NETHERMIND_OBSERVE_SCRIPT" ' + name + '\n'
        driver += 'bash "$NETHERMIND_OBSERVE_SCRIPT" recovery\nwrite_result pass 0\n'
        return driver + 'if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then\n echo misleading-full-pass\nfi\n'
