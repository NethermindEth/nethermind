import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from embedded import CASES


class RuntimeBuildTests(unittest.TestCase):
    def test_native_test_target_builds_once_and_failure_stops_publication(self):
        script = Path(__file__).with_name("build-runtime.sh")
        for failed in (False, True):
            with self.subTest(failed=failed), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                upstream, output, commands = [root / name for name in ("source", "output", "commands")]
                runtime = output / "runtime"
                for path in (upstream, runtime, commands): path.mkdir(parents=True)
                for name in ("cargo", "python3"):
                    command = commands / name
                    command.write_text("#!" + sys.executable + "\n" + DRIVER)
                    command.chmod(0o755)
                (runtime / "eez-composer").write_text("trusted native runtime")
                (runtime / "eez-composer").chmod(0o555)
                environment = {**os.environ, "PATH": str(commands) + os.pathsep + os.environ["PATH"],
                    "EEZ_PROFILE": "rollupx", "EEZ_UPSTREAM": str(upstream), "EEZ_CI_RESULT_DIR": str(output),
                    "EEZ_RUNTIME_DIR": str(runtime), "EEZ_BUILD_CALLS": str(root / "calls.jsonl"),
                    "EEZ_BUILD_FAIL": str(int(failed)), "GITHUB_WORKSPACE": str(script.parents[3]),
                    "GITHUB_PATH": str(root / "github-path")}
                result = subprocess.run(["bash", str(script)], env=environment, capture_output=True, text=True, timeout=15)
                calls = [json.loads(line) for line in (root / "calls.jsonl").read_text().splitlines()]
                builds = [call for call in calls if call[0] == "cargo"]
                self.assertEqual(1, len(builds))
                self.assertEqual(["cargo", "build", "--locked", "-p", "eez-node-e2e", "--test", "node_e2e", "--message-format=json-render-diagnostics", "--timings"], builds[0])
                self.assertEqual("embedded.py", Path(calls[0][1]).name)
                self.assertEqual(1 if failed else 0, result.returncode, result.stderr)
                self.assertEqual(not failed, (root / "github-path").exists())
                if failed:
                    self.assertIn("compiler diagnostic fixture", result.stderr)
                    self.assertEqual({"fixture": "cargo-json"}, json.loads((output / "test-build.jsonl").read_text()))
                    self.assertEqual(builds[0], calls[-1])
                else:
                    self.assertEqual("tests", calls[-1][2])
                    self.assertEqual("bundle.py", Path(calls[-1][1]).name)
                    self.assertEqual("compiler timing fixture", (output / "cargo-timing.html").read_text())

    def test_selected_tests_build_with_missing_or_prebuilt_runtime_and_failures_stop_publication(self):
        script = Path(__file__).with_name("build-runtime.sh")
        selected = list(CASES) + ["nethermind_streaming_controls"]
        for prebuilt, moved in ((False, False), (True, False), (False, True), (True, True)):
            for failed in (False, True, "signer"):
                if failed == "signer" and (prebuilt or not moved): continue
                with self.subTest(prebuilt=prebuilt, moved=moved, failed=failed), tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    upstream, output, commands = [root / name for name in ("source", "output", "commands")]
                    runtime = output / "runtime"
                    for path in (upstream, runtime, commands): path.mkdir(parents=True)
                    for name in ("cargo", "python3"):
                        command = commands / name
                        command.write_text("#!" + sys.executable + "\n" + DRIVER)
                        command.chmod(0o755)
                    if moved:
                        helper = upstream / "scripts/provers-cargo.sh"
                        helper.parent.mkdir()
                        helper.write_text('#!/bin/sh\nexec cargo "$@"\n')
                        workspace = upstream / "provers/stateful-ecdsa"
                        workspace.mkdir(parents=True)
                        (workspace / "Cargo.toml").touch()
                    if failed == "signer":
                        stale = upstream / "target/ci-e2e/eez-proof-signer"
                        stale.parent.mkdir(parents=True)
                        stale.write_text("stale signer fixture")
                        stale.chmod(0o555)
                    composer = runtime / "eez-composer"
                    if prebuilt:
                        composer.write_text("trusted imported runtime")
                        composer.chmod(0o555)
                    environment = {**os.environ, "PATH": str(commands) + os.pathsep + os.environ["PATH"],
                        "EEZ_PROFILE": "rollup0", "EEZ_UPSTREAM": str(upstream), "EEZ_CI_RESULT_DIR": str(output),
                        "EEZ_RUNTIME_DIR": str(runtime), "EEZ_BUILD_CALLS": str(root / "calls.jsonl"),
                        "EEZ_BUILD_FAIL": str(int(failed is True)), "EEZ_MOVED_SIGNER": str(int(moved)),
                        "EEZ_SIGNER_BUILD_FAIL": str(int(failed == "signer")), "GITHUB_WORKSPACE": str(script.parents[3]),
                        "GITHUB_PATH": str(root / "github-path")}
                    result = subprocess.run(["bash", str(script)], env=environment, capture_output=True, text=True, timeout=15)
                    calls = [json.loads(line) for line in (root / "calls.jsonl").read_text().splitlines()]
                    builds = [call for call in calls if call[0] == "cargo"]
                    expected_count = 1
                    if moved and not prebuilt and failed is not True:
                        expected_count = 2 if failed == "signer" else 3
                    self.assertEqual(len(builds), expected_count)
                    if len(builds) > 1:
                        self.assertEqual(builds[1], ["cargo", "build", "--profile", "ci-e2e", "--target-dir", "target", "-p", "eez-prover-stateless", "--bin", "eez-proof-signer"])
                    if len(builds) == 3:
                        self.assertEqual(builds[2], ["cargo", "--stateful", "build", "--profile", "ci-e2e", "--target-dir", "target", "-p", "eez-prover-stateful", "--bin", "eez-prover-stateful"])
                    cargo = builds[0]
                    self.assertEqual(cargo[1], "build")
                    self.assertIn("--locked", cargo)
                    self.assertIn("--timings", cargo)
                    self.assertIn("--message-format=json-render-diagnostics", cargo)
                    self.assertEqual(cargo[cargo.index("--profile") + 1], "ci-e2e")
                    self.assertCountEqual([cargo[i + 1] for i, value in enumerate(cargo) if value == "--test"], selected)
                    packages = [cargo[i + 1] for i, value in enumerate(cargo) if value == "-p"]
                    self.assertEqual(packages, ["eez-node-e2e"] + ([] if prebuilt else ["eez-node", "eez-follower"] + ([] if moved else ["eez-prover-stateless"])))
                    self.assertEqual("--bins" in cargo, not prebuilt)
                    self.assertEqual("--examples" in cargo, not prebuilt)
                    self.assertEqual(Path(calls[0][1]).name, "embedded.py")
                    self.assertEqual(Path(calls[1][1]).name, "controls.py")
                    self.assertEqual(calls[2], cargo, "observation adapters must be installed before compilation")
                    self.assertEqual(result.returncode, 1 if failed else 0, result.stderr)
                    if failed is True:
                        self.assertIn("compiler diagnostic fixture", result.stderr)
                        self.assertEqual({"fixture": "cargo-json"}, json.loads((output / "test-build.jsonl").read_text()))
                        self.assertEqual(calls[-1], cargo, "failed compilation must stop inventory and runtime publication")
                        self.assertFalse((root / "github-path").exists())
                        if not prebuilt: self.assertEqual(list(runtime.iterdir()), [])
                    elif failed == "signer":
                        self.assertIn("compiler diagnostic fixture", result.stderr)
                        self.assertFalse((root / "github-path").exists())
                        self.assertEqual(list(runtime.iterdir()), [])
                        self.assertEqual(stale.read_text(), "stale signer fixture")
                        self.assertEqual(calls[-1], builds[-1])
                    else:
                        self.assertEqual((output / "cargo-timing.html").read_text(), "compiler timing fixture")
                        self.assertEqual(Path(calls[3][1]).name, "bundle.py")
                        self.assertEqual(calls[3][2], "tests")
                        self.assertEqual((root / "github-path").read_text().strip(), str(runtime))
                        records = [call for call in calls if Path(call[1]).name == "upstream.py"]
                        self.assertEqual(len(records), 0 if prebuilt else 1)
                        if prebuilt:
                            self.assertEqual(composer.read_text(), "trusted imported runtime")
                        else:
                            names = ["eez-composer", "eez-follower", "eez-proof-signer", "eez-genesis-state-root", "eez-genesis-block-hash"]
                            if moved: names.append("eez-prover-stateful")
                            self.assertEqual(sorted(path.name for path in runtime.iterdir()),
                                sorted(names))


DRIVER = '''
import json
import os
from pathlib import Path
import sys

name = Path(sys.argv[0]).name
with Path(os.environ["EEZ_BUILD_CALLS"]).open("a") as stream:
    stream.write(json.dumps([name, *sys.argv[1:]]) + "\\n")
if name == "cargo":
    if os.environ["EEZ_BUILD_FAIL"] == "1" or (os.environ.get("EEZ_SIGNER_BUILD_FAIL") == "1" and "--bin" in sys.argv):
        print(json.dumps({"fixture": "cargo-json"}))
        print("compiler diagnostic fixture", file=sys.stderr)
        sys.exit(1)
    timing = Path(os.environ["EEZ_UPSTREAM"]) / "target/cargo-timings/cargo-timing.html"
    timing.parent.mkdir(parents=True, exist_ok=True)
    timing.write_text("compiler timing fixture")
    if "--bins" in sys.argv:
        for relative in ("eez-composer", "eez-follower", "eez-proof-signer", "examples/genesis_state_root", "examples/genesis_block_hash"):
            if relative == "eez-proof-signer" and os.environ.get("EEZ_MOVED_SIGNER") == "1": continue
            path = Path(os.environ["EEZ_UPSTREAM"]) / "target/ci-e2e" / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("compiled runtime fixture")
            path.chmod(0o555)
    if "--bin" in sys.argv:
        binary = sys.argv[sys.argv.index("--bin") + 1]
        path = Path(os.environ["EEZ_UPSTREAM"]) / "target/ci-e2e" / binary
        path.write_text("compiled signer fixture")
        path.chmod(0o555)
'''
