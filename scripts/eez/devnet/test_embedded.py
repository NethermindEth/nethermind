import contextlib
import copy
import io
import json
import os
import subprocess
from pathlib import Path
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

import embedded
from test_canonical_snapshot import Node


class EmbeddedCoverageTests(unittest.TestCase):
    def test_rollup0_launcher_uses_explicit_runtime_paths_for_both_cargo_layouts(self):
        for layout in ("target/ci-e2e/deps", "target/ci-e2e/build/eez-node-e2e/161b2421e2796da0/out"):
            with self.subTest(layout=layout), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                upstream = root / "upstream"
                binary = upstream / layout / "native_system-fixture"
                binary.parent.mkdir(parents=True)
                binary.write_text('''#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
keys = ("EEZ_TEST_PROOF_SIGNER_BIN", "CARGO_BIN_EXE_eez-composer", "CARGO_BIN_EXE_eez-follower")
Path(os.environ["TRACE"]).write_text(json.dumps({key: os.environ.get(key) for key in keys}))
sys.exit(42)
''')
                binary.chmod(0o755)
                docker = root / "docker"
                docker.write_text('''#!/usr/bin/env bash
set -euo pipefail
if [[ "$1" == image && "$2" == inspect ]]; then
    echo "sha256:fixture"
elif [[ "$1" != ps ]]; then
    exit 99
fi
''')
                docker.chmod(0o755)
                results = root / "results"
                (results / "embedded").mkdir(parents=True)
                (results / "embedded/inventory.json").write_text("{}")
                (results / "upstream.json").write_text(json.dumps({"streaming": {"skip_consensus_layer_calls": True}}))
                (results / "test-binaries.json").write_text(json.dumps({"native_system": str(binary.relative_to(upstream))}))
                runtime = root / "runtime"
                trace = root / "trace.json"
                environment = dict(os.environ, PATH=str(root) + os.pathsep + os.environ["PATH"],
                    EEZ_UPSTREAM=str(upstream), EEZ_RUNTIME_DIR=str(runtime), EEZ_CI_RESULT_DIR=str(results),
                    EEZ_NETHERMIND_BASE_IMAGE="fixture", EEZ_PROFILE="rollup0", EEZ_SUITE="embedded-native_system",
                    GITHUB_RUN_ID="1", GITHUB_RUN_ATTEMPT="1", TRACE=str(trace))
                result = subprocess.run(["bash", str(Path(__file__).with_name("embedded.sh"))],
                    env=environment, capture_output=True, text=True, timeout=10)
                self.assertEqual(42, result.returncode, result.stderr)
                self.assertEqual({"EEZ_TEST_PROOF_SIGNER_BIN": str(runtime / "eez-proof-signer"),
                                  "CARGO_BIN_EXE_eez-composer": str(runtime / "eez-composer"),
                                  "CARGO_BIN_EXE_eez-follower": str(runtime / "eez-follower")}, json.loads(trace.read_text()))

    def test_candidate_helper_only_references_the_selected_upstream_testkit_api(self):
        rollup0, native = [embedded.candidate_helper(profile) for profile in ("rollup0", "rollupx")]
        self.assertIn("world.follower_env()", rollup0)
        self.assertNotIn("world.partial_follower_env()", rollup0)
        self.assertIn("world.partial_follower_env()", native)
        self.assertNotIn("world.follower_env()", native)
        for source in (rollup0, native):
            self.assertEqual(1, source.count("pub async fn start(case:"))
            self.assertIn("pub async fn restart(", source)
            self.assertIn('"--config".into()', source)
            self.assertIn('"/data/config.json".into()', source)
            self.assertIn('fs::write(directory.path().join("config.json"), "{}")?', source)
            self.assertIn('"--JsonRpc.EnginePort".into()', source)
            self.assertIn('"--JsonRpc.EngineHost".into()', source)
            self.assertIn('let engine = TcpListener::bind("127.0.0.1:0")?', source)
            self.assertIn('engine.local_addr()?.port().to_string()', source)
            self.assertIn('drop((rpc, p2p, engine))', source)
        self.assertIn('"config.json"', Path(embedded.__file__).with_name("embedded.bootstrap.rs").read_text())

    def test_native_peer_probe_is_added_only_to_native_helpers(self):
        legacy = embedded.candidate_helper("rollup0")
        native = embedded.candidate_helper("rollupx")
        self.assertNotIn("mod bootstrap;", legacy)
        self.assertIn("mod bootstrap;", native)
        self.assertNotIn("--Sync.BlockGossipEnabled", native)
        self.assertIn('"--Network.FilterPeersByRecentIp"', native)
        self.assertIn('"--Init.StaticNodesPath"', native)
        self.assertIn('"/data/static-nodes.json"', native)
        self.assertIn('"/data/trusted-nodes.json"', native)
        self.assertIn('bail!("candidate peer startup failed', native)
        self.assertNotIn("mod peer;", legacy)
        self.assertNotIn("peer::verify(", legacy)
        self.assertEqual(1, native.count("mod peer;"))
        self.assertEqual(1, native.count("peer::verify("))
        self.assertLess(native.index('bail!("candidate prefix verification failed'), native.index("peer::verify("))

    def test_wire_dependencies_only_add_direct_edges_to_already_locked_packages(self):
        packages = ["futures-util", "reth-network-peers", "reth-trie-common", "reth-eth-wire", "reth-ecies", "secp256k1"]
        for tag, secp_version, missing in (
            ("v2.7.0", "0.30.0", None),
            ("v2.11.0", "0.33.1", None),
            ("v2.11.0", "0.30.0", "secp256k1-version"),
            ("v2.11.0", "0.33.1", "reth-ecies"),
            ("v2.8.0", "0.30.0", "unreviewed-api"),
        ):
            with self.subTest(tag=tag, missing=missing), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                cargo = root / "crates/eez-node-e2e/Cargo.toml"
                cargo.parent.mkdir(parents=True)
                (root / "Cargo.toml").write_text('[workspace.dependencies]\nreth-eth-wire-types = { git = "https://github.com/paradigmxyz/reth", tag = "' + tag + '" }\n')
                original_cargo = '[package]\nname = "eez-node-e2e"\nversion = "0.1.0"\n[dev-dependencies]\ntokio = { workspace = true }\n'
                cargo.write_text(original_cargo)
                lock = root / "Cargo.lock"
                original_lock = 'version = 4\n\n[[package]]\nname = "eez-node-e2e"\nversion = "0.1.0"\ndependencies = [\n "tokio",\n]\n'
                for package in [*packages, "tokio"]:
                    if package != missing:
                        version = secp_version if package == "secp256k1" else "1.0.0"
                        original_lock += '\n[[package]]\nname = "' + package + '"\nversion = "' + version + '"\n'
                lock.write_text(original_lock)
                if missing is not None:
                    with self.assertRaisesRegex(ValueError, "absent from the pinned lockfile|native wire API changed"):
                        embedded.prepare_peer_probe(root)
                    self.assertEqual(original_cargo, cargo.read_text())
                    self.assertEqual(original_lock, lock.read_text())
                else:
                    probe = embedded.prepare_peer_probe(root)
                    entry = lock.read_text().split('name = "eez-node-e2e"', 1)[1].split("[[package]]", 1)[0]
                    self.assertIn(' "secp256k1 ' + secp_version + '",', entry)
                    self.assertIn(' "tokio",', entry)
                    for package in packages:
                        self.assertIn(package + " = ", cargo.read_text())
                    if tag == "v2.7.0":
                        self.assertIn("SecretKey::from_byte_array(&key_bytes.0)", probe)
                        self.assertIn("key.public_key(secp256k1::SECP256K1)", probe)
                    else:
                        self.assertIn("SecretKey::from_secret_bytes(key_bytes.0)", probe)
                        self.assertIn("key.public_key()", probe)
                    with self.assertRaisesRegex(ValueError, "direct dependencies changed"):
                        embedded.prepare_peer_probe(root)

    def test_live_native_verification_requires_receipts_above_l1_safe_and_canonical_roots(self):
        transaction = "0x" + "12" * 32
        for failure in (None, "settled-only", "missing-receipt", "bad-receipt", "state-root", "finalized-overclaim", "reorg"):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                def l1_call(method, tag, full):
                    if tag in ("latest", "finalized"): return {"number": "0x2", "hash": "canonical"}
                    return {"number": "0x2", "hash": "fork" if failure == "reorg" else "canonical"}
                def call(role, method, *args):
                    if method == "eth_getTransactionReceipt":
                        if role == "candidate" and failure == "missing-receipt": return None
                        return {"transactionHash": transaction, "blockHash": "head", "blockNumber": "0x1", "status": "0x1",
                                "gasUsed": "0x2" if role == "candidate" and failure == "bad-receipt" else "0x1", "logs": []}
                    tag = args[0]
                    if tag in ("safe", "0x0"): return {"number": "0x0", "hash": "genesis"}
                    if tag == "finalized": return {"number": "0x0", "hash": "wrong" if failure == "finalized-overclaim" else "genesis"}
                    return {"number": "0x1", "hash": "head"}
                reference = Mock(call=Mock(side_effect=lambda method, *args: call("reference", method, *args)))
                candidate = Mock(call=Mock(side_effect=lambda method, *args: call("candidate", method, *args)))
                l1 = Mock(call=Mock(side_effect=l1_call))
                settings = {"unsafe_transactions": [transaction], "registry": "registry", "registry_deploy_block": 1, "case": "unsafe-history-reorg", "phase": "before-reorg",
                            "image_id": "image", "candidate_revision": "revision", "database_id": "database", "container": "container"}
                prefix = Mock(return_value={"verified_blocks": 2, "height": 1})
                if failure == "state-root": prefix.side_effect = AssertionError("state root mismatch")
                def commitment(*args): return "head" if failure == "settled-only" else "genesis"
                with patch("embedded.registry", side_effect=commitment), patch("embedded.verify_prefix", prefix), \
                     patch("embedded.time.monotonic", side_effect=[0, 2]), patch("embedded.time.sleep"), contextlib.redirect_stdout(io.StringIO()):
                    if failure is None:
                        embedded.verify_unsafe(settings, root, l1, reference, candidate, "genesis", "call", 1)
                        result = json.loads((root / "unsafe-history-reorg-before-reorg.json").read_text())
                        self.assertEqual(("unsafe", 1, 0), (result["mode"], result["unsafe_height"], result["safe_height"]))
                        prefix.assert_called_once_with(reference, candidate, "head", "genesis", 8192, "rollupx")
                    else:
                        with self.assertRaises((AssertionError, TimeoutError)):
                            embedded.verify_unsafe(settings, root, l1, reference, candidate, "genesis", "call", 1)
                        self.assertFalse(list(root.glob("*.json")))

    def test_native_adaptation_retains_every_original_byte_and_observes_both_reorgs(self):
        first, second = embedded.NATIVE_CASES["queue_reorg"]
        source = "use std::time::Duration;\n" + "\n".join(
            "#[tokio::test]\nasync fn " + name + "() {\n" + body + "\n}"
            for name, body in ((first, '''    let l1 = ProviderBuilder::new().connect_http(world.l1_rpc().parse().unwrap());
    assert!(ancestor.number >= setup_tip);
    assert_eq!(after_chain.state_root, before_chain.state_root);
    assert!(settled.status());'''), (second, '''    let l1 = ProviderBuilder::new().connect_http(world.l1_rpc().parse().unwrap());
    sources.push(send(2).await.unwrap());
    wait_for_safe_prefix_convergence(&[&world.node, &follower], covered, TIMEOUT)
        .await
        .unwrap();
    assert_eq!(onchain_nonce(), nonce + 3);
    for hash in sources {
        wait_for(TIMEOUT, || async { Ok(committed(hash)) })
        .await
        .unwrap();
    }''')))
        adapted, restored = embedded.adapt_native(source)
        self.assertEqual(source, restored)
        self.assertEqual(1, adapted.count(".finalize_to("))
        self.assertEqual(1, adapted.count(".verify_snap_bootstrap("))
        self.assertLess(adapted.index("assert_eq!(onchain_nonce()"), adapted.index(".finalize_to("))
        self.assertLess(adapted.index("Ok(committed(hash))"), adapted.index(".finalize_to("))
        self.assertLess(adapted.index(".finalize_to("), adapted.index(".verify_snap_bootstrap("))
        self.assertEqual(6, adapted.count("candidate.verify_unsafe("))
        self.assertEqual(2, adapted.count("candidate.restart().await.unwrap();"))
        self.assertEqual(2, adapted.count("Candidate::start_native("))
        for marker in ("assert!(ancestor.number >= setup_tip);", "assert_eq!(after_chain.state_root, before_chain.state_root);", "assert!(settled.status());", "    for hash in sources {"):
            with self.subTest(marker=marker), self.assertRaises((ValueError, AssertionError)):
                embedded.adapt_native(source.replace(marker, "upstream boundary changed"))

    def test_native_finality_control_preserves_upstream_code_and_checks_boundaries(self):
        controller = "while True:\n        delay_path = args.control / 'delay-slot.json'\n        break\n"
        control = "struct L1ReorgControl;\n"
        for failure in (None, "changed-boundary", "upstream-finality-api"):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                driver = root / "scripts/native-l1-consensus.py"
                driver.parent.mkdir(parents=True)
                original = controller.replace("delay-slot.json", "changed.json") if failure == "changed-boundary" else controller
                driver.write_text(original)
                rust = root / "crates/eez-testkit/src/l1_reorg.rs"
                rust.parent.mkdir(parents=True)
                original_rust = control + ("pub async fn finalize_to(" if failure == "upstream-finality-api" else "")
                rust.write_text(original_rust)
                if failure:
                    with self.assertRaises(ValueError): embedded.prepare_native_finality(root)
                    self.assertEqual(original, driver.read_text())
                    self.assertEqual(original_rust, rust.read_text())
                    continue
                embedded.prepare_native_finality(root)
                changed = driver.read_text()
                start = changed.index("        finalize_path =")
                end = changed.index("        delay_path =")
                self.assertEqual(original, changed[:start] + changed[end:])
                self.assertEqual(original_rust + "\n" + Path(embedded.__file__).with_name("embedded.finality-control.rs").read_text(), rust.read_text())
                for failure in (None, "fork", "future", "backward", "negative", "boolean", "no-finalized-future", "engine-invalid"):
                    with self.subTest(request=failure):
                        checkpoint = {"number": "0x2", "hash": "canonical"}
                        number = {"future": 4, "backward": 0, "negative": -1, "boolean": True, "no-finalized-future": 4}.get(failure, 2)
                        pending = {"number": number, "hash": "fork" if failure == "fork" else "canonical"}
                        (root / "finalize.json").write_text(json.dumps(pending))
                        rpc = Mock(return_value=checkpoint)
                        fcu = Mock(side_effect=RuntimeError("invalid forkchoice") if failure == "engine-invalid" else None)
                        write = Mock()
                        env = {"args": SimpleNamespace(control=root), "json": json, "rpc": rpc, "fcu": fcu, "write": write,
                               "head": {"number": "0x3", "hash": "head"}, "final_hash": "old",
                               "finalized": None if failure == "no-finalized-future" else {"number": "0x1", "hash": "old"}}
                        if failure:
                            with self.assertRaises((ValueError, RuntimeError)): exec(changed, env)
                            write.assert_not_called()
                            self.assertNotEqual(checkpoint, env["finalized"])
                        else:
                            exec(changed, env)
                            rpc.assert_called_once_with("eth_getBlockByNumber", ["0x2", False])
                            fcu.assert_called_once_with("head")
                            write.assert_called_once_with("finalize-result.json", {"number": 2, "hash": "canonical"})
                            self.assertEqual(checkpoint, env["finalized"])
                            self.assertEqual("canonical", env["final_hash"])

    def test_native_report_rejects_settled_only_execution_and_fake_restart(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        for name, (label, phases) in embedded.NATIVE_CASES["queue_reorg"].items():
            for failure in (None, "settled-only", "missing-receipts", "missing-mode", "source", "image", "missing-phase", "database", "container", "zero-safe", "safe-regressed", "finalized-regressed", "peer-missing", "peer-empty", "peer-source", "peer-container", "peer-responses", "peer-native", "peer-pivot-ahead", "peer-pivot-zero", "bootstrap-missing", "bootstrap-same-db", "bootstrap-no-execution", "bootstrap-no-restart", "bootstrap-source", "bootstrap-image", "bootstrap-no-receipts", "bootstrap-no-native"):
                if label != "native-source-reorg" and failure in ("zero-safe", "safe-regressed", "finalized-regressed"):
                    continue
                if label != "native-source-reorg" and failure and failure.startswith("bootstrap-"):
                    continue
                with self.subTest(label=label, failure=failure), tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    inventory = root / "inventory.json"
                    inventory.write_text(json.dumps({"cases": [{"source": "crates/eez-node-e2e/tests/queue_reorg.rs",
                        "test": name, "candidate_status": "planned"}]}))
                    for index, phase in enumerate(phases):
                        observation = {"result": "pass", "case": label, "phase": phase, "verified_blocks": 5,
                            "candidate_revision": revision, "image_id": image, "database_id": "same",
                            "container": "restarted" if phase in ("after-restart", "after-settled-restart") or (label == "unsafe-history-reorg" and phase == "after-settlement") else "original", "mode": "unsafe",
                            "unsafe_height": 4, "safe_height": 2 if label == "native-source-reorg" else 0, "finalized_height": 1 if label == "native-source-reorg" else 0, "unsafe_transactions": ["0x" + "12" * 32]}
                        if phase == "after-reorg":
                            if failure == "zero-safe": observation["safe_height"] = 0
                            if failure == "settled-only": observation["safe_height"] = 4
                            if failure == "missing-receipts": observation["unsafe_transactions"] = []
                            if failure == "missing-mode": observation.pop("mode")
                            if failure == "source": observation["candidate_revision"] = "c" * 40
                            if failure == "image": observation["image_id"] = "sha256:" + "c" * 64
                            if failure == "missing-phase": continue
                        if phase in ("after-restart", "after-settled-restart"):
                            if failure == "safe-regressed": observation["safe_height"] = 1
                            if failure == "finalized-regressed": observation["finalized_height"] = 0
                            if failure == "database": observation["database_id"] = "fresh"
                            if failure == "container": observation["container"] = "original"
                        (root / (label + "-" + phase + ".json")).write_text(json.dumps(observation))
                        peer = {"result": "pass", "scope": "snap/1-state-serving", "full_node_bootstrap": False,
                                "candidate_revision": revision, "image_id": image, "case": label, "phase": phase,
                                "container": observation["container"], "transactions": 1, "transaction_types": [0x46],
                                "accounts": 5, "storage_slots": 10, "code_bytes": 20, "code_hashes": 2,
                                "wire_requests": 10, "wire_responses": 10, "wire_response_bytes": 100,
                                "hash": "0x" + "1" * 64, "state_root": "0x" + "2" * 64, "pivot": "0x4"}
                        if phase == "after-reorg":
                            if failure == "peer-empty": peer["accounts"] = 0
                            if failure == "peer-source": peer["candidate_revision"] = "c" * 40
                            if failure == "peer-container": peer["container"] = "another"
                            if failure == "peer-responses": peer["wire_responses"] = 0
                            if failure == "peer-native": peer["transaction_types"] = [2]
                            if failure == "peer-pivot-ahead": peer["pivot"] = "0x5"
                            if failure == "peer-pivot-zero": peer["pivot"] = "0x0"
                            if failure == "peer-missing": continue
                        (root / (label + "-" + phase + "-peer.json")).write_text(json.dumps(peer))
                    bootstrap = {"result": "pass", "scope": "snap-bootstrap-and-follow", "fresh_database": True,
                        "candidate_revision": revision, "image_id": image, "server_database": "same",
                        "pivot": {"number": "0x2"}, "post_pivot_height": 4, "post_pivot_transactions": 3,
                        "before_restart": {"database_id": "fresh", "container": "consumer-1", "verified_receipts": 3},
                        "after_restart": {"database_id": "fresh", "container": "consumer-2", "verified_receipts": 3}}
                    for item, phase in ((bootstrap["before_restart"], "before-reorg"), (bootstrap["after_restart"], "after-settled-restart")):
                        item.update(result="pass", case=label, phase=phase, candidate_revision=revision, image_id=image,
                                    unsafe_transactions=["0x" + "12" * 32], verified_native_transactions=1)
                    if failure == "bootstrap-source": bootstrap["after_restart"]["candidate_revision"] = "c" * 40
                    if failure == "bootstrap-image": bootstrap["after_restart"]["image_id"] = "wrong"
                    if failure == "bootstrap-no-receipts": bootstrap["after_restart"]["verified_receipts"] = 0
                    if failure == "bootstrap-no-native": bootstrap["after_restart"]["verified_native_transactions"] = 0
                    if failure == "bootstrap-same-db": bootstrap["server_database"] = "fresh"
                    if failure == "bootstrap-no-execution": bootstrap["post_pivot_height"] = 2
                    if failure == "bootstrap-no-restart": bootstrap["after_restart"]["container"] = "consumer-1"
                    if failure != "bootstrap-missing": (root / "snap-bootstrap.json").write_text(json.dumps(bootstrap))
                    args = SimpleNamespace(inventory=inventory, directory=root)
                    with patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_CANDIDATE_IMAGE": image, "EEZ_SUITE": "embedded-queue_reorg"}):
                        if failure is None:
                            embedded.report(args)
                            self.assertEqual("passed", json.loads((root / "candidate-coverage.json").read_text())["cases"][0]["candidate_status"])
                        else:
                            with self.assertRaises((ValueError, AssertionError, FileNotFoundError)): embedded.report(args)

    def test_native_unsafe_dispatch_records_inspected_container_id_for_restart_evidence(self):
        revision, image, identity = "a" * 40, "sha256:" + "b" * 64, "c" * 64
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            settings = {"result_directory": str(root), "candidate_revision": revision, "image_id": image,
                        "container": "candidate-name", "reference": "reference", "candidate": "candidate", "l1": "l1",
                        "case": "unsafe-history-reorg", "phase": "before-reorg", "rollup_id": "1", "l1_chain_id": "1",
                        "unsafe_transactions": ["0x" + "12" * 32]}
            path = root / "settings.json"
            path.write_text(json.dumps(settings))
            def inspect(command, **kwargs):
                if command[:3] == ["docker", "image", "inspect"]:
                    return json.dumps([{"Id": image, "Config": {"Labels": {"org.opencontainers.image.revision": revision}}}])
                if command[:3] == ["docker", "container", "inspect"]:
                    return json.dumps([{"Image": image, "Id": identity}])
                self.assertEqual("cast", command[0])
                return "0xcall"
            l1 = Mock(call=Mock(return_value="0x1"))
            reference = Mock(call=Mock(side_effect=lambda method, *args: "0x2" if method == "eth_chainId" else {"hash": "genesis"}))
            candidate = Mock(call=Mock(return_value="0x2"))
            with patch.dict(os.environ, {"EEZ_EMBEDDED_RESULTS": str(root), "GITHUB_SHA": revision}), \
                 patch("embedded.subprocess.check_output", side_effect=inspect), patch("embedded.Rpc", side_effect=[l1, reference, candidate]), \
                 patch("embedded.verify_unsafe") as dispatch:
                embedded.verify(path)
            dispatch.assert_called_once()
            self.assertEqual(identity, dispatch.call_args.args[0]["container"])
            self.assertEqual("candidate-name", json.loads(path.read_text())["container"], "observation inputs remain unchanged")

    def test_native_accounting_checks_genesis_and_settled_state_on_both_nodes(self):
        expected = {"system_balance": "0x7", "system_nonce": "0x2", "recipient": "recipient", "recipient_balance": "0x10"}
        system, _, _ = embedded.EXECUTION_PROFILES["rollup0"]
        values = {("eth_getBalance", system, "0x0"): "0x0",
                  ("eth_getTransactionCount", system, "0x0"): "0x0",
                  ("eth_getBalance", system, "settled"): "0x7",
                  ("eth_getTransactionCount", system, "settled"): "0x2",
                  ("eth_getBalance", "recipient", "settled"): "0x10"}
        for failed_node in (0, 1):
            for changed in (None, *values):
                with self.subTest(failed_node=failed_node, changed=changed):
                    def node(index):
                        def call(method, address, context):
                            if isinstance(context, dict):
                                self.assertEqual({"blockHash": "end", "requireCanonical": True}, context)
                                context = "settled"
                            key = method, address, context
                            return "0xff" if index == failed_node and key == changed else values[key]
                        return Mock(call=Mock(side_effect=call))
                    nodes = node(0), node(1)
                    if changed is None:
                        embedded.check_native_state(*nodes, "end", expected)
                        self.assertEqual(5, nodes[0].call.call_count)
                        self.assertEqual(5, nodes[1].call.call_count)
                    else:
                        with self.assertRaises(AssertionError):
                            embedded.check_native_state(*nodes, "end", expected)

    def test_native_report_requires_new_database_and_identical_recovered_accounting(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        for mutation in (None, "fresh-database", "advanced-database", "fresh-state", "missing-native"):
            with self.subTest(mutation=mutation), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                inventory = root / "inventory.json"
                inventory.write_text(json.dumps({"upstream": {}, "cases": [{"source": "crates/eez-node-e2e/tests/native_system.rs",
                    "test": "two_composers_two_keyless_followers", "candidate_status": "planned"}]}))
                phases = embedded.CASES["native_system"]["two_composers_two_keyless_followers"][1]
                for index, phase in enumerate(phases):
                    observation = {"result": "pass", "case": "native-system", "phase": phase,
                        "verified_blocks": 5, "verified_native_transactions": 1 if index == 0 else 2,
                        "candidate_revision": revision, "image_id": image,
                        "database_id": "fresh" if index == 2 else "existing",
                        "native_state": {"system_nonce": "0x1" if index == 0 else "0x2", "recipient_balance": "0x10"}}
                    if mutation == "fresh-database" and index == 2: observation["database_id"] = "existing"
                    if mutation == "advanced-database" and index == 1: observation["database_id"] = "wrong"
                    if mutation == "fresh-state" and index == 2: observation["native_state"]["recipient_balance"] = "0x0"
                    if mutation == "missing-native" and index == 1: observation["verified_native_transactions"] = 0
                    (root / ("native-system-" + phase + ".json")).write_text(json.dumps(observation))
                args = SimpleNamespace(inventory=inventory, directory=root)
                with patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_CANDIDATE_IMAGE": image, "EEZ_SUITE": "embedded-native_system"}):
                    if mutation is None:
                        embedded.report(args)
                        self.assertEqual("passed", json.loads((root / "candidate-coverage.json").read_text())["cases"][0]["candidate_status"])
                    else:
                        with self.assertRaises((ValueError, AssertionError)): embedded.report(args)

    def test_unsettled_tail_never_becomes_canonical_or_receipted_on_candidate(self):
        transaction = "0x" + "12" * 32
        genesis = {field: "0x0" for field in embedded.HEADER}
        genesis.update(hash="genesis", transactions=[])
        for phase in ("before-restart", "after-restart"):
            for failure in (None, "state", "latest", "safe", "finalized", "receipt", "reference-receipt", "transaction"):
                with self.subTest(phase=phase, failure=failure):
                    def call(role, method, *args):
                        if method == "eth_getBlockByNumber":
                            block = copy.deepcopy(genesis)
                            if role == "candidate" and args[0] == "0x0" and failure == "state":
                                block["stateRoot"] = "fork"
                            if role == "candidate" and args[0] == failure:
                                block["hash"] = "unsettled"
                            return block
                        self.assertEqual("eth_getTransactionReceipt", method)
                        self.assertEqual((transaction,), args)
                        exists = role == "reference" and phase == "before-restart"
                        if role == "candidate" and failure == "receipt": exists = True
                        if role == "reference" and failure == "reference-receipt": exists = not exists
                        return {"transactionHash": transaction} if exists else None
                    reference = Mock(call=Mock(side_effect=lambda method, *args: call("reference", method, *args)))
                    candidate = Mock(call=Mock(side_effect=lambda method, *args: call("candidate", method, *args)))
                    if failure is None:
                        result = embedded.check_unsettled(reference, candidate, "genesis", transaction, phase)
                        self.assertEqual((0, 1, 0), (result["height"], result["verified_blocks"], result["verified_receipts"]))
                        self.assertEqual(transaction, result["staged_transaction"])
                    else:
                        with self.assertRaises((AssertionError, ValueError)):
                            embedded.check_unsettled(reference, candidate, "genesis", "invalid" if failure == "transaction" else transaction, phase)

    def test_finalized_observation_requires_canonical_nonzero_anchor_on_both_nodes(self):
        for failure in (None, "candidate-lag", "reference-lag", "snapshot-lag", "anchor", "finalized-fork", "zero"):
            with self.subTest(failure=failure):
                def call(role, method, tag, full):
                    self.assertEqual("eth_getBlockByNumber", method)
                    if tag == "safe":
                        return {"hash": "block-3", "number": "0x3"}
                    if tag == "finalized":
                        number = 4 if failure == "snapshot-lag" else 3
                        if failure == role + "-lag": number = 0
                        return {"hash": "fork" if role == "candidate" and failure == "finalized-fork" else "block-" + str(number), "number": hex(number)}
                    number = int(tag, 16)
                    return {"hash": "fork" if role == "candidate" and number == 1 and failure == "anchor" else "block-" + str(number), "number": tag}
                nodes = [Mock(call=Mock(side_effect=lambda method, tag, full, role=role: call(role, method, tag, full)))
                         for role in ("reference", "candidate")]
                if failure in ("anchor", "finalized-fork", "zero"):
                    with self.assertRaises((AssertionError, ValueError)):
                        embedded.check_finalized(*nodes, 0 if failure == "zero" else 1, 3)
                else:
                    result = embedded.check_finalized(*nodes, 1, 3)
                    if failure is None:
                        self.assertEqual({"safe_height": 3, "safe_hash": "block-3", "finalized_height": 3, "finalized_hash": "block-3",
                                          "finalized_anchor_height": 1, "finalized_anchor_hash": "block-1"}, result)
                    else:
                        self.assertIsNone(result)

    def test_restart_finality_regression_fails_before_it_can_recover(self):
        previous = {"safe_height": 5, "finalized_height": 3, "finalized_hash": "old-finalized"}
        for advanced in (False, True):
            with self.subTest(advanced=advanced):
                reference = Mock(call=Mock(return_value={"hash": "reference", "number": "0x3"}))
                candidate = Mock(call=Mock(side_effect=[
                    {"hash": "safe", "number": "0x6" if advanced else "0x5"},
                    {"hash": "genesis", "number": "0x0"},
                    {"hash": "recovered", "number": "0x4"}]))
                if advanced:
                    with self.assertRaisesRegex(AssertionError, "finalized head regressed"):
                        embedded.check_finalized(reference, candidate, 3, 6, previous)
                    self.assertEqual(2, candidate.call.call_count)
                else:
                    self.assertIsNone(embedded.check_finalized(reference, candidate, 3, 6, previous))
                    candidate.call.assert_called_once_with("eth_getBlockByNumber", "safe", False)

    def test_frozen_l1_restart_requires_exact_restored_finality_without_a_new_safe_block(self):
        previous = {"safe_height": 5, "finalized_height": 3, "finalized_hash": "block-3"}
        for finalized in (3, 4, 5):
            with self.subTest(finalized=finalized):
                def node(finalized_height):
                    def lookup(method, tag, full):
                        self.assertEqual("eth_getBlockByNumber", method)
                        number = 5 if tag == "safe" else finalized_height if tag == "finalized" else int(tag, 16)
                        return {"hash": f"block-{number}", "number": hex(number)}
                    return Mock(call=Mock(side_effect=lookup))

                result = embedded.check_finalized(node(4), node(finalized), 4, 5, previous, "block-4")
                if finalized == 4:
                    self.assertEqual("block-4", result["finalized_hash"])
                else:
                    self.assertIsNone(result)

    def test_new_durability_cases_require_own_restart_and_exact_state_evidence(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        cases = {name: config for name, config in embedded.CASES["durability"].items() if config[0] != "durability"}
        cases["l1_only_restart_keeps_finalized"] = cases["l1_only_restart_restores_finalized"]
        for name, (label, phases) in cases.items():
            failures = (None, "database", "container", "missing-phase", "no-blocks", "source", "state")
            frozen = name == "l1_only_restart_restores_finalized"
            catchup = label == "behind-finality"
            if frozen or catchup:
                failures += ("wrong-root",)
            if frozen:
                failures += ("missing-root",)
            if catchup:
                failures += ("wrong-safe",)
            for failure in failures:
                with self.subTest(label=label, failure=failure), tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    inventory = root / "inventory.json"
                    inventory.write_text(json.dumps({"cases": [{"source": "crates/eez-node-e2e/tests/durability.rs",
                        "test": name, "candidate_status": "planned"}]}))
                    for index, phase in enumerate(phases):
                        observation = {"result": "pass", "case": label, "phase": phase,
                            "verified_blocks": 1 if label == "unsettled-restart" else 5,
                            "height": 0 if label == "unsettled-restart" else 4, "verified_receipts": 0,
                            "candidate_revision": revision, "image_id": image, "database_id": "same",
                            "container": "before" if index == 0 else "after",
                            "staged_transaction": "0x" + "12" * 32,
                            "finalized_anchor_height": 2, "finalized_anchor_hash": "0x" + "34" * 32,
                            "finalized_height": 3, "finalized_hash": "0x" + "56" * 32,
                            "safe_height": 4 if frozen else 3 + index, "safe_hash": "0x" + "78" * 32}
                        if index == 1:
                            if frozen:
                                root_hash = "0x" + "89" * 32
                                observation.update(finalized_anchor_height=4, finalized_height=4,
                                                   finalized_anchor_hash=root_hash, finalized_hash=root_hash)
                                if failure != "missing-root":
                                    observation["finalized_expected"] = ("0x" + "aa" * 32) if failure == "wrong-root" else root_hash
                            if catchup:
                                observation.update(height=6, safe_height=6, finalized_height=5,
                                                   finalized_expected=observation["finalized_hash"], endpoint=observation["safe_hash"])
                                if failure == "wrong-root": observation["finalized_expected"] = "0x" + "aa" * 32
                                if failure == "wrong-safe": observation["safe_hash"] = "0x" + "bb" * 32
                            if failure == "database": observation["database_id"] = "fresh"
                            if failure == "container": observation["container"] = "before"
                            if failure == "missing-phase": continue
                            if failure == "no-blocks": observation["verified_blocks"] = 0
                            if failure == "source": observation["candidate_revision"] = "c" * 40
                            if failure == "state":
                                if label == "unsettled-restart": observation["height"] = 1
                                else: observation["finalized_height"] = 1
                        (root / (label + "-" + phase + ".json")).write_text(json.dumps(observation))
                    args = SimpleNamespace(inventory=inventory, directory=root)
                    with patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_CANDIDATE_IMAGE": image, "EEZ_SUITE": "embedded-durability"}):
                        if failure is None:
                            embedded.report(args)
                            self.assertEqual("passed", json.loads((root / "candidate-coverage.json").read_text())["cases"][0]["candidate_status"])
                        else:
                            with self.assertRaises((ValueError, AssertionError, FileNotFoundError)):
                                embedded.report(args)
                            self.assertFalse((root / "candidate-coverage.json").exists())

    def test_new_upstream_case_is_missing_and_ignored_case_is_not_passed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "crates/eez-node-e2e/tests/durability.rs"
            path.parent.mkdir(parents=True)
            path.write_text('#[tokio::test]\nasync fn settled_safe_prefix_survives_restart_and_fresh_follower_replay() {}\n'
                            '#[test]\n#[ignore = "known upstream defect"]\nfn ignored_case() {}\n'
                            '#[tokio::test]\nasync fn new_upstream_case() {}\n')
            cases = {case["test"]: case for case in embedded.inventory(root)}
            self.assertEqual("planned", cases["settled_safe_prefix_survives_restart_and_fresh_follower_replay"]["candidate_status"])
            self.assertEqual("required_but_missing", cases["new_upstream_case"]["candidate_status"])
            self.assertTrue(cases["ignored_case"]["upstream_ignored"])
            self.assertEqual("required_but_missing", cases["ignored_case"]["candidate_status"])

    def test_partial_consumption_inventory_keeps_network_cases_and_helper_oracles_separate(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "crates/eez-node-e2e/tests/partial_consumption.rs"
            path.parent.mkdir(parents=True)
            path.write_text(''.join('#[tokio::test]\nasync fn ' + name + '() {}\n'
                                    for name in embedded.CASES["partial_consumption"])
                            + '#[test]\nfn settlement_height_oracle_rejects_a_non_sync_height() {}\n')
            cases = embedded.inventory(root)
            network = [case for case in cases if case["asynchronous"]]
            self.assertEqual(set(embedded.CASES["partial_consumption"]), {case["test"] for case in network})
            self.assertTrue(all(case["candidate_status"] == "planned" for case in network))
            self.assertEqual(["required_but_missing"], [case["candidate_status"] for case in cases if not case["asynchronous"]])

    def test_new_suites_require_exact_settlement_evidence_in_every_observation(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        for suite in ("contract_post", "partial_consumption"):
            for mutation in (None, "missing-hash", "invalid-hash", "zero-height", "future-height"):
                with self.subTest(suite=suite, mutation=mutation), tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    cases = []
                    for name, (label, phases) in embedded.CASES[suite].items():
                        cases.append({"source": "crates/eez-node-e2e/tests/" + suite + ".rs", "test": name, "candidate_status": "planned"})
                        for phase in phases:
                            observation = {"result": "pass", "case": label, "phase": phase, "verified_blocks": 3,
                                "height": 2, "settled_height": 1, "settled_hash": "0x" + "12" * 32,
                                "candidate_revision": revision, "image_id": image}
                            if mutation == "missing-hash": del observation["settled_hash"]
                            if mutation == "invalid-hash": observation["settled_hash"] = "0x12"
                            if mutation == "zero-height": observation["settled_height"] = 0
                            if mutation == "future-height": observation["settled_height"] = 3
                            (root / (label + "-" + phase + ".json")).write_text(json.dumps(observation))
                    inventory = root / "inventory.json"
                    inventory.write_text(json.dumps({"cases": cases}))
                    args = SimpleNamespace(inventory=inventory, directory=root)
                    with patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_CANDIDATE_IMAGE": image, "EEZ_SUITE": "embedded-" + suite}):
                        if mutation is not None:
                            with self.assertRaisesRegex(ValueError, "exact scenario settlement"): embedded.report(args)
                            self.assertFalse((root / "candidate-coverage.json").exists())
                        else:
                            embedded.report(args)
                            self.assertTrue(all(case["candidate_status"] == "passed" for case in json.loads((root / "candidate-coverage.json").read_text())["cases"]))

    def test_observation_insertion_rejects_missing_and_duplicate_boundaries(self):
        for source in ("changed assertion", "expected assertion\nexpected assertion"):
            with self.subTest(source=source), self.assertRaisesRegex(ValueError, "boundary changed"):
                embedded.insert(source, "expected assertion", "candidate assertion")

    def test_reports_require_every_candidate_observation_and_exact_provenance(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        valid = {"result": "pass", "case": "resumption", "phase": "before-resumption",
                 "verified_blocks": 5, "candidate_revision": revision, "image_id": image}
        mutations = ((None, None), ("result", "fail"), ("candidate_revision", "c" * 40),
                     ("image_id", "sha256:" + "d" * 64), ("verified_blocks", 1), ("phase", "other"))
        for field, value in mutations:
            with self.subTest(field=field), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                inventory = root / "inventory.json"
                inventory.write_text(json.dumps({"cases": [{"source": "crates/eez-node-e2e/tests/resumption.rs",
                    "test": "resumed_batch_settles_only_its_new_suffix", "candidate_status": "planned"}]}))
                before, after = copy.deepcopy(valid), copy.deepcopy(valid)
                after["phase"] = "after-resumption"
                if field is not None: after[field] = value
                (root / "resumption-before-resumption.json").write_text(json.dumps(before))
                (root / "resumption-after-resumption.json").write_text(json.dumps(after))
                (root / "contracts.json").write_text("{\"upstream-contract-results\": true}")
                args = SimpleNamespace(inventory=inventory, directory=root)
                with patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_CANDIDATE_IMAGE": image}):
                    if field is None:
                        embedded.report(args)
                        result = json.loads((root / "candidate-coverage.json").read_text())
                        self.assertEqual("passed", result["cases"][0]["candidate_status"])
                    else:
                        with self.assertRaises((AssertionError, ValueError)):
                            embedded.report(args)

    def test_durability_requires_same_database_after_restart_and_new_database_for_fresh_recovery(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        for mutation in (None, "restart-database", "fresh-database", "restart-container"):
            with self.subTest(mutation=mutation), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                inventory = root / "inventory.json"
                inventory.write_text(json.dumps({"cases": [{"source": "crates/eez-node-e2e/tests/durability.rs",
                    "test": "settled_safe_prefix_survives_restart_and_fresh_follower_replay", "candidate_status": "planned"}]}))
                phases = embedded.CASES["durability"]["settled_safe_prefix_survives_restart_and_fresh_follower_replay"][1]
                for index, phase in enumerate(phases):
                    observation = {"result": "pass", "case": "durability", "phase": phase,
                        "verified_blocks": 5, "candidate_revision": revision, "image_id": image,
                        "database_id": "fresh" if index == 3 else "existing",
                        "container": "before" if index == 0 else "restarted"}
                    if mutation == "restart-database" and index == 1: observation["database_id"] = "wrong"
                    if mutation == "fresh-database" and index == 3: observation["database_id"] = "existing"
                    if mutation == "restart-container" and index == 1: observation["container"] = "before"
                    (root / ("durability-" + phase + ".json")).write_text(json.dumps(observation))
                (root / "contracts.json").write_text("{\"upstream-contract-results\": true}")
                args = SimpleNamespace(inventory=inventory, directory=root)
                with patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_CANDIDATE_IMAGE": image}):
                    if mutation is None:
                        embedded.report(args)
                        result = json.loads((root / "candidate-coverage.json").read_text())
                        self.assertEqual("passed", result["cases"][0]["candidate_status"])
                    else:
                        with self.assertRaises(ValueError): embedded.report(args)

    def test_new_case_in_adapted_suite_requires_observations(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "crates/eez-node-e2e/tests/durability.rs"
            path.parent.mkdir(parents=True)
            path.write_text('#[tokio::test]\nasync fn settled_safe_prefix_survives_restart_and_fresh_follower_replay() {}\n'
                            '#[tokio::test]\nasync fn new_upstream_case() {}\n')
            manifest = root / "upstream.json"
            manifest.write_text(json.dumps({"profile": "rollup0", "revision": "a" * 40, "core_revision": "a" * 40}))
            args = SimpleNamespace(upstream=root, manifest=manifest, output=root / "inventory.json")
            with patch("embedded.subprocess.check_output", return_value="a" * 40), self.assertRaisesRegex(ValueError, "suite inventory changed"):
                embedded.prepare(args)

    def test_actual_verification_checks_running_image_source_and_canonical_prefix(self):
        revision, image = "a" * 40, "sha256:" + "b" * 64
        for case in ("resumption", "native-system", "contract-post", "partial-prefix", "anchor-only", "finalized-restart"):
            failures = (None, "image", "source", "container", "l1-reorg", "candidate-fork", "prefix")
            if case == "native-system": failures += ("native-state", "native-count")
            if case == "finalized-restart": failures += ("finality-lag", "finality-fork", "restart-finality")
            scenario = case in ("contract-post", "partial-prefix", "anchor-only")
            if scenario: failures += ("scenario-fork", "scenario-missing", "scenario-lag")
            for failure in failures:
                with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory:
                    root = Path(directory)
                    image_info = {"Id": image, "Config": {"Labels": {"org.opencontainers.image.revision": revision}}}
                    container = {"Id": "container-id", "Image": image}
                    if failure == "image": image_info["Id"] = "other-image"
                    if failure == "source": image_info["Config"]["Labels"]["org.opencontainers.image.revision"] = "c" * 40
                    if failure == "container": container["Image"] = "other-image"
                    nodes = {role: Node(role) for role in ("l1", "reference", "candidate")}
                    if failure == "l1-reorg": nodes["l1"].l1_hash = "fork"
                    if failure == "candidate-fork": nodes["candidate"].canonical_hash = "fork"
                    if failure == "restart-finality":
                        nodes["reference"].height = nodes["candidate"].height = 2
                    if failure in ("finality-fork", "restart-finality"):
                        original = nodes["candidate"].call
                        def finality_call(method, *args):
                            if method == "eth_getBlockByNumber" and args[0] == "finalized":
                                return {"hash": "genesis" if failure == "restart-finality" else "fork",
                                        "number": "0x0" if failure == "restart-finality" else "0x1"}
                            return original(method, *args)
                        nodes["candidate"].call = finality_call
                    phase = {"native-system": "after-outbound", "contract-post": "after-contract-post",
                             "partial-prefix": "after-partial-settlement", "anchor-only": "after-anchor-settlement",
                             "finalized-restart": "before-restart"}.get(case, "after-resumption")
                    settled_hash = "0x" + "12" * 32
                    if scenario:
                        for role in ("reference", "candidate"):
                            node = nodes[role]
                            node.height = 3
                            original = node.call
                            def call(method, *arguments, role=role, original=original):
                                if method == "eth_getBlockByHash" and arguments[0] == settled_hash:
                                    if failure == "scenario-missing" and role == "reference": return None
                                    return {"hash": settled_hash, "number": "0x2"}
                                if method == "eth_getBlockByHash" and arguments[0] == "behind":
                                    return {"hash": "behind", "number": "0x1"}
                                if method == "eth_getBlockByNumber" and arguments[0] == "0x2":
                                    return {"hash": "fork" if failure == "scenario-fork" and role == "candidate" else settled_hash, "number": "0x2"}
                                return original(method, *arguments)
                            node.call = call
                    settings = {"case": case, "phase": phase, "native_state": {"system_nonce": "0x2"}, "candidate_revision": revision,
                        "image_id": image, "container": "container-name", "database_id": "database",
                        "result_directory": directory, "rollup_id": "1", "l1_chain_id": "1",
                        "registry": "registry", "minimum_height": 1, **{role: role for role in nodes}}
                    if scenario: settings["settled_hash"] = settled_hash
                    if case == "finalized-restart": settings["finalized_minimum"] = 1
                    if failure == "restart-finality":
                        phase = settings["phase"] = "after-restart"
                        before = {"result": "pass", "case": case, "phase": "before-restart",
                            "candidate_revision": revision, "image_id": image, "database_id": "database",
                            "container": "previous-container", "safe_height": 1,
                            "finalized_height": 1, "finalized_hash": "old-finalized"}
                        (root / "finalized-restart-before-restart.json").write_text(json.dumps(before))
                    settings_path = root / "settings.json"
                    settings_path.write_text(json.dumps(settings))
                    result = {"height": 3 if scenario else 1, "endpoint": "end", "verified_blocks": 4 if scenario else 2, "verified_receipts": 1, "verified_native_transactions": 2 if case == "native-system" and failure != "native-count" else 1}
                    with contextlib.ExitStack() as stack:
                        stack.enter_context(patch.dict(os.environ, {"GITHUB_SHA": revision, "EEZ_EMBEDDED_RESULTS": directory}))
                        stack.enter_context(patch("embedded.subprocess.check_output", side_effect=[json.dumps([image_info]), json.dumps([container]), "calldata"]))
                        stack.enter_context(patch("embedded.Rpc", side_effect=lambda role, deadline: nodes[role]))
                        stack.enter_context(patch("embedded.registry", side_effect=["behind", "end"] if failure == "scenario-lag" else None, return_value="end"))
                        sleep = stack.enter_context(patch("embedded.time.sleep"))
                        if failure == "restart-finality":
                            stack.enter_context(patch("embedded.time.monotonic", side_effect=[0, 0, 181]))
                        if failure == "finality-lag":
                            stack.enter_context(patch("embedded.check_finalized", side_effect=[None,
                                {"finalized_height": 1, "finalized_hash": "end", "finalized_anchor_height": 1,
                                 "finalized_anchor_hash": "end"}]))
                        prefix = stack.enter_context(patch("embedded.verify_prefix", return_value=dict(result)))
                        native_state = stack.enter_context(patch("embedded.check_native_state"))
                        if failure == "native-state": native_state.side_effect = AssertionError("native state differs")
                        stack.enter_context(contextlib.redirect_stdout(io.StringIO()))
                        if failure == "prefix": prefix.side_effect = AssertionError("actual prefix differs")
                        output = root / (case + "-" + phase + ".json")
                        if failure in (None, "scenario-lag", "finality-lag"):
                            embedded.verify(settings_path)
                            prefix.assert_called_once_with(nodes["reference"], nodes["candidate"], "end", "genesis", 8192, "rollup0")
                            observation = json.loads(output.read_text())
                            self.assertEqual("container-id", observation["container"])
                            if scenario:
                                self.assertEqual((settled_hash, 2), (observation["settled_hash"], observation["settled_height"]))
                            if failure in ("scenario-lag", "finality-lag"): sleep.assert_called_once_with(1)
                            if case == "finalized-restart": self.assertEqual(1, observation["finalized_height"])
                            if case == "native-system":
                                native_state.assert_called_once_with(nodes["reference"], nodes["candidate"], "end",
                                    settings["native_state"], embedded.EXECUTION_PROFILES["rollup0"][0])
                            else:
                                native_state.assert_not_called()
                        else:
                            expected = {"image": "candidate image", "source": "candidate image source",
                                "container": "running candidate image", "l1-reorg": "canonical L1 recheck",
                                "candidate-fork": "canonical settled endpoint", "prefix": "actual prefix differs",
                                "native-state": "native state differs", "native-count": "native scenario did not execute", "scenario-fork": "canonical scenario settlement",
                                "scenario-missing": "reference is missing the scenario settlement",
                                "finality-fork": "canonical finalized block",
                                "restart-finality": "candidate finalized head regressed"}[failure]
                            if case == "finalized-restart" and failure == "candidate-fork": expected = "finalized anchor"
                            with self.assertRaisesRegex(ValueError if failure in ("native-count", "scenario-missing") else AssertionError, expected): embedded.verify(settings_path)
                            self.assertFalse(output.exists())

    def test_native_system_observes_the_withdrawal_height_before_the_upstream_receipt_assertion(self):
        source = '\n'.join((
            'use serde_json::{Value, json};',
            '#[tokio::test]',
            'async fn two_composers_two_keyless_followers() {',
            '    let withdrawal_before = l2_balance(&l1_rpc, world.withdrawal_recipient).await?;',
            '    // Drain any already accepted Composer 1 bundle before switching producers.',
            '    // Joining after both native directions settled exercises reconstruction from L1 history.',
            '    let receipt = rpc(&primary_rpc, "eth_getTransactionReceipt", json!([outbound])).await?;',
            '    ensure!(!receipt.is_null(), "outbound did not become canonical on Composer 1");',
            '    world.node.assert_no_divergence_failure_logs();',
            '}',
        ))
        changed, original = embedded.adapt("native_system", source)
        self.assertEqual(original, source, "every upstream request and assertion remains unchanged")
        gate = 'candidate.verify_native(&primary_rpc, native_height, "after-outbound", &native_expected).await?;'
        self.assertEqual(changed.count(gate), 1)
        self.assertIn('let native_receipt = rpc(&mirror_rpc, "eth_getTransactionReceipt", json!([outbound])).await?;', changed)
        self.assertIn('native_receipt["blockNumber"]', changed)
        self.assertLess(changed.index(gate), changed.index('    let receipt = rpc(&primary_rpc,'))
        self.assertLess(changed.index(gate), changed.index('"outbound did not become canonical on Composer 1"'))
        self.assertLess(changed.index('"after-deposit"'), changed.index(gate))
        self.assertLess(changed.index(gate), changed.index('"fresh-follower"'))

    def test_adaptation_cannot_remove_an_upstream_assertion(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "crates/eez-node-e2e/tests/durability.rs"
            path.parent.mkdir(parents=True)
            path.write_text(''.join('#[tokio::test]\nasync fn ' + name + '() { assert!(original_condition); }\n'
                                    for name in embedded.CASES["durability"]))
            manifest = root / "upstream.json"
            manifest.write_text(json.dumps({"profile": "rollup0", "revision": "a" * 40, "core_revision": "a" * 40}))
            args = SimpleNamespace(upstream=root, manifest=manifest, output=root / "inventory.json")
            with patch("embedded.subprocess.check_output", return_value="a" * 40), patch("embedded.adapt", return_value=("rewritten", "assertion removed")), self.assertRaisesRegex(AssertionError, "all original upstream bytes"):
                embedded.prepare(args)
            self.assertIn("assert!(original_condition)", path.read_text())

    def test_missing_candidate_phase_cannot_pass(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            inventory = root / "inventory.json"
            inventory.write_text(json.dumps({"cases": [{"source": "crates/eez-node-e2e/tests/resumption.rs",
                "test": "resumed_batch_settles_only_its_new_suffix", "candidate_status": "planned"}]}))
            args = SimpleNamespace(inventory=inventory, directory=root)
            with self.assertRaises(FileNotFoundError): embedded.report(args)
