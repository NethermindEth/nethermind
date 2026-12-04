#!/usr/bin/env python3
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import time
import tomllib

from verify import EXECUTION_PROFILES, HEADER, Rpc, equal, registry, verify_prefix


CASES = {
    "durability": {
        "restart_with_datadir_ahead_of_l1_retreats_before_production":
            ("unsettled-restart", ("before-restart", "after-restart")),
        "l1_only_restart_restores_finalized":
            ("finalized-restart", ("before-restart", "after-restart")),
        "l1_only_restart_behind_finality_seeds_at_the_checkpoint":
            ("behind-finality", ("before-restart", "after-restart")),
        "settled_safe_prefix_survives_restart_and_fresh_follower_replay":
            ("durability", ("before-restart", "after-restart", "after-new-traffic", "fresh-follower")),
    },
    "resumption": {
        "resumed_batch_settles_only_its_new_suffix":
            ("resumption", ("before-resumption", "after-resumption")),
    },
    "resumption_append": {
        "a_resumed_batch_appends_the_l2_content_of_the_entries_it_settled":
            ("resumption-append", ("before-resumption", "after-resumption")),
    },
    "contract_post": {
        "a_contract_post_derives_identically_and_an_untraced_node_stops":
            ("contract-post", ("after-contract-post", "after-subsequent-settlement")),
    },
    "partial_consumption": {
        "inclusion_revert_settles_a_mixed_prefix_and_follower_converges":
            ("partial-prefix", ("after-partial-settlement",)),
        "inclusion_revert_can_settle_only_the_anchor":
            ("anchor-only", ("after-anchor-settlement",)),
    },
    "native_system": {
        "two_composers_two_keyless_followers":
            ("native-system", ("after-deposit", "after-outbound", "fresh-follower")),
    },
}


NATIVE_CASES = {
    "queue_reorg": {
        "imported_history_reorg_recovers_twenty_ordinary_transactions_without_settlement":
            ("unsafe-history-reorg", ("before-reorg", "after-reorg", "after-restart", "after-settlement")),
        "native_l1_reorg_recovers_confirmed_and_unresolved_source_generations_in_nonce_order":
            ("native-source-reorg", ("before-reorg", "after-reorg", "after-settlement", "after-settled-restart")),
    },
}


def selected_cases(profile):
    if profile == "rollup0":
        return CASES
    if profile == "rollupx":
        return NATIVE_CASES
    raise ValueError("unexpected embedded profile")


def observation_case(suite, name):
    if suite == "durability" and name == "l1_only_restart_keeps_finalized":
        return "l1_only_restart_restores_finalized"
    return name


def adapt_native(source):
    additions = []

    def after(name, marker, addition):
        nonlocal source
        start = source.index("async fn " + name + "(")
        end = source.find("#[tokio::test", start + 1)
        end = len(source) if end < 0 else end
        body = source[start:end]
        if body.count(marker) != 1:
            raise ValueError("upstream native observation boundary changed: " + name)
        source = source[:start] + body.replace(marker, marker + addition) + source[end:]
        additions.append(addition)

    module = '\n\n#[path = "nethermind/mod.rs"]\nmod nethermind;'
    source = insert(source, "use std::time::Duration;", module)
    additions.append(module)
    first, second = NATIVE_CASES["queue_reorg"]
    marker = "    let l1 = ProviderBuilder::new().connect_http(world.l1_rpc().parse().unwrap());"
    for name in (first, second):
        label = NATIVE_CASES["queue_reorg"][name][0]
        binding = "mut "
        after(name, marker, '\n    let ' + binding + 'candidate = nethermind::Candidate::start_native("' + label + '", &world).await.unwrap();')
    after(first, "    assert!(ancestor.number >= setup_tip);",
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(hashes), "before-reorg").await.unwrap();')
    after(first, "    assert_eq!(after_chain.state_root, before_chain.state_root);",
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(hashes), "after-reorg").await.unwrap();\n'
          '    candidate.restart().await.unwrap();\n'
          '    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(hashes), "after-restart").await.unwrap();')
    after(first, "    assert!(settled.status());",
          '\n    candidate.verify(&world.l2_rpc(), settled.block_number.unwrap(), "after-settlement").await.unwrap();')
    after(second, "    sources.push(send(2).await.unwrap());",
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!([sources[0], sources[1]]), "before-reorg").await.unwrap();')
    marker = "    wait_for_safe_prefix_convergence(&[&world.node, &follower], covered, TIMEOUT)\n        .await\n        .unwrap();"
    after(second, marker,
          '\n    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(sources), "after-reorg").await.unwrap();\n'
          '    candidate.verify(&world.l2_rpc(), covered, "after-settlement").await.unwrap();\n'
          '    candidate.restart().await.unwrap();\n'
          '    candidate.verify_unsafe(&world.l2_rpc(), &serde_json::json!(sources), "after-settled-restart").await.unwrap();')
    marker = "    for hash in sources {"
    start = source.index("async fn " + second + "(")
    stop = source.find("#[tokio::test", start + 1)
    stop = len(source) if stop < 0 else stop
    if source[start:stop].count(marker) != 1:
        raise ValueError("upstream native source completion boundary changed")
    position = source.index(marker, start, stop)
    capture = "    let snap_sources = sources.clone();\n"
    source = source[:position] + capture + source[position:]
    additions.append(capture)
    marker = '\n        .await\n        .unwrap();\n    }\n}'
    end = source.index(marker, position, stop + len(capture)) + len(marker) - 1
    finalization = ('    let finalized = l1.get_block_by_number(alloy_rpc_types_eth::BlockNumberOrTag::Latest).await.unwrap().unwrap();\n'
                    '    world.l1_reorg_control.as_mut().unwrap().finalize_to(finalized.header.number, finalized.header.hash).await.unwrap();\n'
                    '    candidate.verify_snap_bootstrap(&world.l2_rpc(), &serde_json::json!(snap_sources)).await.unwrap();\n')
    source = source[:end] + finalization + source[end:]
    additions.append(finalization)
    restored = source
    for addition in reversed(additions):
        if restored.count(addition) != 1:
            raise ValueError("native candidate observation is not unique")
        restored = restored.replace(addition, "", 1)
    return source, restored


def verify_unsafe(settings, directory, l1, reference, candidate, genesis, call, deadline):
    transactions = settings["unsafe_transactions"]
    if not isinstance(transactions, list) or not transactions or any(not re.fullmatch(r"0x[a-fA-F0-9]{64}", item) for item in transactions):
        raise ValueError("unsafe scenario requires exact transaction hashes")
    while time.monotonic() < deadline:
        snapshot = l1.call("eth_getBlockByNumber", "latest", False)
        commitment = registry(l1, settings["registry"], call, snapshot)
        endpoint = reference.call("eth_getBlockByNumber", "latest", False)
        height = int(endpoint["number"], 16)
        own = candidate.call("eth_getBlockByNumber", endpoint["number"], False)
        safe = candidate.call("eth_getBlockByNumber", "safe", False)
        if own is None or own["hash"] != endpoint["hash"] or safe["hash"] != commitment or height <= int(safe["number"], 16):
            time.sleep(0.25)
            continue
        expected = [reference.call("eth_getTransactionReceipt", transaction) for transaction in transactions]
        actual = [candidate.call("eth_getTransactionReceipt", transaction) for transaction in transactions]
        if any(left is None for left in expected):
            raise AssertionError("upstream unsafe fixture did not execute its required transactions")
        if any(right is None or left["blockHash"] != right["blockHash"] for left, right in zip(expected, actual)):
            time.sleep(0.25)
            continue
        result = verify_prefix(reference, candidate, endpoint["hash"], genesis, 8192, "rollupx")
        for transaction, left, right in zip(transactions, expected, actual):
            for field in ("transactionHash", "blockHash", "blockNumber", "status", "gasUsed", "logs"):
                equal(left[field], right[field], "unsafe receipt " + transaction + " " + field)
        equal(l1.call("eth_getBlockByNumber", snapshot["number"], False)["hash"], snapshot["hash"], "unsafe canonical L1 recheck")
        for node in (reference, candidate):
            equal(node.call("eth_getBlockByNumber", endpoint["number"], False)["hash"], endpoint["hash"], "unsafe canonical L2 recheck")
        finality = {}
        finalized_l1 = l1.call("eth_getBlockByNumber", "finalized", False)
        finalized_commitment = (genesis if int(finalized_l1["number"], 16) < settings["registry_deploy_block"]
                                else registry(l1, settings["registry"], call, finalized_l1))
        finalized = candidate.call("eth_getBlockByNumber", "finalized", False)
        if finalized["hash"] != finalized_commitment:
            time.sleep(0.25)
            continue
        for tag, right in (("safe", safe), ("finalized", finalized)):
            equal(candidate.call("eth_getBlockByNumber", right["number"], False)["hash"], right["hash"], "candidate canonical " + tag)
            equal(reference.call("eth_getBlockByNumber", right["number"], False)["hash"], right["hash"], "reference canonical " + tag)
            finality[tag + "_height"] = int(right["number"], 16)
            finality[tag + "_hash"] = right["hash"]
        equal(l1.call("eth_getBlockByNumber", finalized_l1["number"], False)["hash"], finalized_l1["hash"], "canonical finalized L1")
        if finality["safe_height"] >= height:
            time.sleep(0.25)
            continue
        if settings["case"] == "unsafe-history-reorg":
            equal(finality["safe_height"], 0, "upstream no-settlement case must remain unsettled")
        result.update(finality, unsafe_height=height, unsafe_transactions=transactions, mode="unsafe", result="pass", case=settings["case"], phase=settings["phase"],
                      image_id=settings["image_id"], candidate_revision=settings["candidate_revision"], canonical_l1_hash=snapshot["hash"],
                      database_id=settings["database_id"], container=settings["container"])
        (directory / (settings["case"] + "-" + settings["phase"] + ".json")).write_text(json.dumps(result, indent=2) + "\n")
        print(json.dumps(result))
        return
    raise TimeoutError("candidate did not execute the live unsafe chain and required receipts")


def digest(text):
    return hashlib.sha256(text.encode()).hexdigest()


def inventory(upstream, profile="rollup0"):
    cases = []
    for path in sorted(upstream.glob("crates/*/tests/**/*.rs")):
        source = path.read_text()
        pattern = r"(?m)((?:^[ \t]*#\[[^\n]+\][ \t]*\n)+)[ \t]*(?:async )?fn ([a-zA-Z0-9_]+)\s*\("
        for match in re.finditer(pattern, source):
            attributes, name = match.groups()
            if not re.search(r"#\[(?:tokio::)?test(?:\(|\])", attributes):
                continue
            ignored = "#[ignore" in attributes
            selected = path.parent == upstream / "crates/eez-node-e2e/tests" and observation_case(path.stem, name) in selected_cases(profile).get(path.stem, {})
            cases.append({"source": str(path.relative_to(upstream)), "test": name,
                          "source_sha256": digest(source), "upstream_ignored": ignored,
                          "asynchronous": "async fn " in match[0],
                          "candidate_status": "planned" if selected else "required_but_missing"})
            if selected and name == "l1_only_restart_restores_finalized" and "the L1 reorg moved finalized off L1's finalized root" in source:
                cases[-1]["candidate_after_reorg"] = True
    if not cases:
        raise ValueError("no upstream integration test inventory")
    return cases


def insert(source, marker, addition):
    if source.count(marker) != 1:
        raise ValueError("upstream candidate observation boundary changed: " + marker[:100])
    return source.replace(marker, marker + addition)


def adapt(suite, source):
    additions = []

    def after(marker, addition):
        nonlocal source
        source = insert(source, marker, addition)
        additions.append(addition)

    module_marker = {
        "native_system": "use serde_json::{Value, json};",
        "contract_post": "use std::time::{Duration, Instant};",
        "partial_consumption": "const TIMEOUT: Duration = Duration::from_mins(6);",
    }.get(suite, "use std::time::Duration;")
    after(module_marker, '\n\n#[path = "nethermind/mod.rs"]\nmod nethermind;')
    if suite == "native_system":
        after("    let withdrawal_before = l2_balance(&l1_rpc, world.withdrawal_recipient).await?;", '\n    let candidate = nethermind::Candidate::start_cross_chain("native-system", &world).await?;\n    let mut native_expected = json!({\n        "system_balance": "0x0", "system_nonce": candidate.system_nonce(1),\n        "recipient": world.recipient, "recipient_balance": format!("{:#x}", recipient_before + deposit),\n    });')
        after("    // Drain any already accepted Composer 1 bundle before switching producers.",
              '\n    candidate.verify_native(&primary_rpc, 1, "after-deposit", &native_expected).await?;')
        after("    // Joining after both native directions settled exercises reconstruction from L1 history.",
              '\n    let native_receipt = rpc(&mirror_rpc, "eth_getTransactionReceipt", json!([outbound])).await?;\n    let native_height = u64::from_str_radix(\n        native_receipt["blockNumber"].as_str().ok_or_else(|| anyhow::anyhow!("producing Composer is missing the outbound receipt"))?.trim_start_matches("0x"),\n        16,\n    )?;\n    native_expected["system_balance"] = json!(format!("{withdrawal:#x}"));\n    native_expected["system_nonce"] = json!(candidate.system_nonce(2));\n    candidate.verify_native(&primary_rpc, native_height, "after-outbound", &native_expected).await?;')
        after("    world.node.assert_no_divergence_failure_logs();", '\n    drop(candidate);\n    let fresh = nethermind::Candidate::start_cross_chain("native-system", &world).await?;\n    fresh.verify_native(&primary_rpc, final_height, "fresh-follower", &native_expected).await?;')
    elif suite == "contract_post":
        after("    let w = setup_cross_chain_with_env(&[external]).await.unwrap();",
              '\n    let candidate = nethermind::Candidate::start_cross_chain("contract-post", &w).await.unwrap();')
        after("    let first = commitment_at(&w, copied).await.unwrap();",
              '\n    candidate.verify_settled(&w.l2_rpc(), &first.to_string(), "after-contract-post").await.unwrap();')
        after("    assert_safe_holds_commitment(&w, &[&w.node, &traced], later).await;",
              '\n    let committed = commitment_at(&w, later).await.unwrap();\n    candidate.verify_settled(&w.l2_rpc(), &committed.to_string(), "after-subsequent-settlement").await.unwrap();')
    elif suite == "partial_consumption":
        for name, label in (("inclusion_revert_settles_a_mixed_prefix_and_follower_converges", "partial-prefix"),
                            ("inclusion_revert_can_settle_only_the_anchor", "anchor-only")):
            after("async fn " + name + "() {\n    let w = setup_cross_chain().await.unwrap();",
                  '\n    let candidate = nethermind::Candidate::start_cross_chain("' + label + '", &w).await.unwrap();')
        after("    assert_follower_reaches(&w, settled).await;",
              '\n    candidate.verify_settled(&l2_rpc, &settled.1.to_string(), "after-partial-settlement").await.unwrap();')
        after("    assert_follower_reaches(&w, (settled.0, settled.1)).await;",
              '\n    candidate.verify_settled(&l2_rpc, &settled.1.to_string(), "after-anchor-settlement").await.unwrap();')
    elif suite == "durability":
        after('    let env = harness.env_for(STAGING_USER_KEY, true).await.unwrap();',
              '\n    let mut candidate = nethermind::Candidate::start("unsettled-restart", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();')
        after('            "the precondition requires every staged L2 block to be absent from L1"\n        );',
              '\n        candidate.verify_unsettled(&node.l2_rpc_url(), &format!("{staged_tx:#x}"), "before-restart").await.unwrap();\n        candidate.restart().await.unwrap();')
        after('        "the unfunded poster must not accidentally make the staged suffix L1-canonical"\n    );',
              '\n    candidate.verify_unsettled(&restarted.l2_rpc_url(), &format!("{staged_tx:#x}"), "after-restart").await.unwrap();')
        start = '\n    let mut candidate = nethermind::Candidate::start("finalized-restart", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();'
        if "async fn l1_only_restart_restores_finalized()" in source:
            after("async fn l1_only_restart_restores_finalized() {\n"
                  "    // L1 finalizes 16 blocks behind its head.\n"
                  "    let harness = Harness::fresh_with_slots_in_an_epoch(8).await.unwrap();", start)
            after('        .expect("composer never finalized an L1-settled batch");',
                  '\n        let finalized = tag_number(&rpc, BlockNumberOrTag::Finalized).await.unwrap().unwrap();\n        candidate.verify_finalized(&rpc, finalized, "before-restart").await.unwrap();\n        candidate.stop();')
            after('        panic!("boot did not raise finalized to L1\'s finalized root {root}: {err:#}")\n    });',
                  '\n    candidate.restart().await.unwrap();\n    let restored = tag_number(&rpc, BlockNumberOrTag::Finalized).await.unwrap().unwrap();\n    candidate.verify_restored_finality(&rpc, restored, &format!("{root:#x}")).await.unwrap();')
            if "the L1 reorg moved finalized off L1's finalized root" in source:
                after('    .expect("safe is not the block L1 stores after the reorg");',
                      '\n    candidate.verify_exact_finality(&rpc, restored, &format!("{root:#x}"), "after-reorg").await.unwrap();')
            if "async fn l1_only_restart_behind_finality_seeds_at_the_checkpoint()" in source:
                after('    .expect("composer A saved no boot checkpoint");',
                      '\n    let mut candidate = nethermind::Candidate::start("behind-finality", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();\n    candidate.verify(&composer_a.l2_rpc_url(), 1, "before-restart").await.unwrap();\n    candidate.stop();')
                after('        "safe is not L1\'s commitment"\n    );',
                      '\n    candidate.restart().await.unwrap();\n    let restored = tag_number(&rpc_a, BlockNumberOrTag::Finalized).await.unwrap().unwrap();\n    candidate.verify_restored_finality(&rpc_a, restored, &format!("{root:#x}")).await.unwrap();')
        else:
            marker = "    let (finalized, safe) = {"
            addition = start.lstrip("\n") + "\n"
            if source.count(marker) != 1:
                raise ValueError("upstream finality restart boundary changed")
            source = source.replace(marker, addition + marker)
            additions.append(addition)
            marker = '        node.assert_no_process_death();\n        (finalized, safe)'
            addition = '        candidate.verify_finalized(&rpc, finalized, "before-restart").await.unwrap();\n        candidate.restart().await.unwrap();\n'
            if source.count(marker) != 1:
                raise ValueError("upstream finalized observation boundary changed")
            source = source.replace(marker, addition + marker)
            additions.append(addition)
            after('        "finalized fell from #{finalized} to #{after} after the restart"\n    );',
                  '\n    candidate.verify_finalized(&rpc, finalized, "after-restart").await.unwrap();')
        after("    let states_before = chain.executed_states().await.unwrap();", "\n    let mut candidate = nethermind::Candidate::start(\"durability\", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();")
        after('        .expect("composer did not retain its newly settled safe block");', '\n        candidate.verify(&node.l2_rpc_url(), settled_before_restart.0, "before-restart").await.unwrap();\n        candidate.restart().await.unwrap();')
        after('    .expect("restarted composer did not restore the exact pre-crash safe prefix");', '\n    candidate.verify(&restarted.l2_rpc_url(), settled_before_restart.0, "after-restart").await.unwrap();')
        after("    follower.assert_no_process_death();", '\n    candidate.verify(&restarted.l2_rpc_url(), settled_after_restart.0, "after-new-traffic").await.unwrap();\n    drop(candidate);\n    let fresh = nethermind::Candidate::start("durability", harness.l2_genesis_path(), &follower_env).await.unwrap();\n    fresh.verify(&restarted.l2_rpc_url(), settled_after_restart.0, "fresh-follower").await.unwrap();')
    elif suite == "resumption":
        after('    let node = NodeHandle::start("resume-composer", &NodeConfig::default(), &env)\n        .await\n        .unwrap();', '\n    let candidate = nethermind::Candidate::start("resumption", harness.l2_genesis_path(), &harness.follower_env().await.unwrap()).await.unwrap();')
        marker = "    chain.set_interval_mining(0).await.unwrap();"
        addition = '    candidate.verify(&node.l2_rpc_url(), 1, "before-resumption").await.unwrap();\n'
        if source.count(marker) != 1:
            raise ValueError("upstream resumption mining boundary changed")
        source = source.replace(marker, addition + marker)
        additions.append(addition)
        after("    node.assert_no_process_death();", '\n    candidate.verify(&node.l2_rpc_url(), 1, "after-resumption").await.unwrap();')
    elif suite == "resumption_append":
        after("    let w = setup_cross_chain().await.unwrap();", '\n    let candidate = nethermind::Candidate::start_cross_chain("resumption-append", &w).await.unwrap();')
        after("    let eez = w.cfg.eez_address;", '\n    candidate.verify(&l2, 1, "before-resumption").await.unwrap();')
        marker = '    .expect(\n        "no batch settled after the resumed append: the L1 commitment never \\\n         caught up to a new L2 safe block",\n    );'
        after(marker, '\n    candidate.verify(&l2, 1, "after-resumption").await.unwrap();')
    else:
        raise ValueError("unknown candidate integration suite")
    original = source
    for addition in reversed(additions):
        if addition:
            if original.count(addition) != 1:
                raise ValueError("candidate observation is not unique")
            original = original.replace(addition, "", 1)
    return source, original


def candidate_helper(profile):
    selected_cases(profile)
    source = Path(__file__).with_name("embedded.rs").read_text()
    unused, following = ("start_native(", "start(case:") if profile == "rollup0" else ("start_cross_chain(", "start_native(")
    start = source.index("    pub async fn " + unused)
    end = source.index("    pub async fn " + following, start)
    source = source[:start] + source[end:]
    if profile == "rollupx":
        source = "mod peer;\nmod bootstrap;\n\n" + source
        marker = '            bail!("candidate prefix verification failed: {status}");\n        }\n'
        source = insert(source, marker,
                        '        peer::verify(&self.url(), reference, &self.directory.path().join("genesis.json"), &settings).await?;\n')
        source += '\n' + Path(__file__).with_name("embedded.finality.rs").read_text()
    return source


def prepare_native_finality(upstream):
    controller = upstream / "scripts/native-l1-consensus.py"
    source = controller.read_text()
    marker = "        delay_path = args.control / 'delay-slot.json'\n"
    if source.count(marker) != 1 or "finalize-result.json" in source:
        raise ValueError("native finality controller boundary changed")
    extra = """        finalize_path = args.control / 'finalize.json'
        if finalize_path.exists():
            pending = json.loads(finalize_path.read_text())
            finalize_path.rename(args.control / 'finalize.used.json')
            number = pending['number']
            if (type(number) is not int or number < 0 or number > int(head['number'], 16)
                    or (finalized is not None and number < int(finalized['number'], 16))):
                raise ValueError('invalid finalized fixture height')
            canonical = rpc('eth_getBlockByNumber', [hex(number), False])
            if canonical is None or canonical['hash'] != pending['hash']:
                raise ValueError('finalized fixture block is not canonical')
            final_hash = canonical['hash']
            fcu(head['hash'])
            finalized = canonical
            write('finalize-result.json', {'number': number, 'hash': final_hash})
"""
    changed = source.replace(marker, extra + marker)
    if changed.replace(extra, "", 1) != source:
        raise ValueError("native finality adapter changed existing controller code")
    control = upstream / "crates/eez-testkit/src/l1_reorg.rs"
    original = control.read_text()
    if "pub async fn finalize_to(" in original:
        raise ValueError("upstream now provides finality control; use its API")
    method = Path(__file__).with_name("embedded.finality-control.rs").read_text()
    controller.write_text(changed)
    control.write_text(original + "\n" + method)


def prepare_peer_probe(upstream):
    cargo = upstream / "crates/eez-node-e2e/Cargo.toml"
    source = cargo.read_text()
    # All packages already belong to the selected source's lockfile. Add direct test edges only.
    workspace = tomllib.loads((upstream / "Cargo.toml").read_text())["workspace"]["dependencies"]
    wire = workspace["reth-eth-wire-types"]
    tag = wire.get("tag")
    secp_version = {"v2.7.0": "0.30.0", "v2.11.0": "0.33.1"}.get(tag)
    if wire.get("git") != "https://github.com/paradigmxyz/reth" or secp_version is None:
        raise ValueError("native wire API changed; review the probe before adapting")
    transport = "{ git = " + json.dumps(wire["git"]) + ", tag = " + json.dumps(tag) + " }"
    dependencies = {
        "futures-util": "{ workspace = true }",
        "reth-network-peers": "{ workspace = true }",
        "reth-trie-common": "{ workspace = true }",
        "reth-eth-wire": transport,
        "reth-ecies": transport,
        "secp256k1": json.dumps("=" + secp_version),
    }
    if source.count("[dev-dependencies]\n") != 1:
        raise ValueError("native test dependency boundary changed")
    lines = "".join(name + " = " + value + "\n" for name, value in dependencies.items())
    updated_cargo = source.replace("[dev-dependencies]\n", "[dev-dependencies]\n" + lines)
    lock = upstream / "Cargo.lock"
    source = lock.read_text()
    start = source.index('name = "eez-node-e2e"\n')
    end = source.index("\n[[package]]", start)
    entry = source[start:end]
    names = list(dependencies)
    names[names.index("secp256k1")] = "secp256k1 " + secp_version
    for name in names:
        package, _, version = name.partition(" ")
        marker = '\nname = "' + package + '"\n'
        if version:
            marker += 'version = "' + version + '"\n'
        if marker not in source:
            raise ValueError("wire test package is absent from the pinned lockfile: " + package)
    original = entry[entry.index("dependencies = [\n") + len("dependencies = [\n"):entry.index("\n]")]
    existing = [line.strip().strip(',').strip('"') for line in original.splitlines()]
    if set(existing) & set(names):
        raise ValueError("native direct dependencies changed; review before adapting")
    replacement = "\n".join(' "' + name + '",' for name in sorted(existing + names))
    updated = entry.replace(original, replacement)
    cargo.write_text(updated_cargo)
    lock.write_text(source[:start] + updated + source[end:])
    probe = Path(__file__).with_name("embedded.peer.rs").read_text()
    if tag == "v2.7.0":
        probe = probe.replace("from_secret_bytes(key_bytes.0)", "from_byte_array(&key_bytes.0)")
        probe = probe.replace("key.public_key()", "key.public_key(secp256k1::SECP256K1)")
    return probe


def prepare(args):
    manifest = json.loads(args.manifest.read_text())
    upstream = args.upstream.resolve()
    profile = manifest.get("profile", "rollup0")
    selected = selected_cases(profile)
    for root, expected in ((upstream, manifest["revision"]), (upstream / "eez-core-protocol", manifest["core_revision"])):
        actual = subprocess.check_output(["git", "-C", str(root), "rev-parse", "HEAD"], text=True).strip()
        equal(actual, expected, "embedded source revision")
    cases = inventory(upstream, profile)
    directory = upstream / "crates/eez-node-e2e/tests"
    changes = []
    for suite, expected in selected.items():
        path = directory / (suite + ".rs")
        source = path.read_text()
        found = [case for case in cases if case["source"] == str(path.relative_to(upstream)) and not case["upstream_ignored"] and case["asynchronous"]]
        names = {observation_case(suite, case["test"]) for case in found}
        if len(found) != len(expected) or names != set(expected):
            raise ValueError("upstream suite inventory changed; candidate observations required: " + suite)
        changed, restored = adapt_native(source) if profile == "rollupx" else adapt(suite, source)
        equal(restored, source, "all original upstream bytes and assertions must remain")
        changes.append((path, changed))
    helper = directory / "nethermind/mod.rs"
    if helper.exists():
        raise ValueError("candidate module already exists")
    helper.parent.mkdir()
    helper.write_text(candidate_helper(profile))
    if profile == "rollupx":
        helper.with_name("peer.rs").write_text(prepare_peer_probe(upstream))
        helper.with_name("bootstrap.rs").write_text(Path(__file__).with_name("embedded.bootstrap.rs").read_text())
        prepare_native_finality(upstream)
    for path, changed in changes:
        path.write_text(changed)
    args.output.write_text(json.dumps({"upstream": manifest, "cases": cases}, indent=2) + "\n")


def verify(settings_path):
    settings = json.loads(settings_path.read_text())
    directory = Path(os.environ["EEZ_EMBEDDED_RESULTS"]).resolve()
    equal(str(directory), str(Path(settings["result_directory"]).resolve()), "candidate result directory")
    equal(settings["candidate_revision"], os.environ["GITHUB_SHA"], "candidate source")
    if not re.fullmatch(r"sha256:[a-f0-9]{64}", settings["image_id"]):
        raise ValueError("candidate must use immutable image identity")
    image = json.loads(subprocess.check_output(["docker", "image", "inspect", settings["image_id"]], text=True))[0]
    equal(image["Id"], settings["image_id"], "candidate image")
    container = json.loads(subprocess.check_output(["docker", "container", "inspect", settings["container"]], text=True))[0]
    equal(container["Image"], settings["image_id"], "running candidate image")
    if settings["reference"] == settings["candidate"]:
        raise ValueError("candidate must be an independent node")
    equal(image["Config"]["Labels"]["org.opencontainers.image.revision"], settings["candidate_revision"], "candidate image source")
    case, phase = settings["case"], settings["phase"]
    allowed = [phases for selected in {**CASES, **NATIVE_CASES}.values() for label, phases in selected.values() if label == case]
    if len(allowed) != 1 or (phase not in allowed[0] and (case, phase) != ("finalized-restart", "after-reorg")):
        raise ValueError("untracked candidate observation")
    call = subprocess.check_output(["cast", "calldata", "rollups(uint64)", settings["rollup_id"]], text=True).strip()
    deadline = time.monotonic() + 180
    l1, reference, candidate = [Rpc(settings[name], deadline) for name in ("l1", "reference", "candidate")]
    equal(l1.call("eth_chainId"), hex(int(settings["l1_chain_id"])), "L1 chain identity")
    equal(reference.call("eth_chainId"), candidate.call("eth_chainId"), "L2 chain identity")
    genesis = reference.call("eth_getBlockByNumber", "0x0", False)["hash"]
    if "unsafe_transactions" in settings:
        settings["container"] = container["Id"]
        return verify_unsafe(settings, directory, l1, reference, candidate, genesis, call, deadline)
    expected_hash = settings.get("settled_hash")
    expected_height = 0
    if expected_hash is not None:
        if not re.fullmatch(r"0x[a-fA-F0-9]{64}", expected_hash):
            raise ValueError("invalid scenario settlement hash")
        expected = reference.call("eth_getBlockByHash", expected_hash, False)
        if expected is None or expected["hash"] != expected_hash or int(expected["number"], 16) == 0:
            raise ValueError("reference is missing the scenario settlement")
        expected_height = int(expected["number"], 16)
    previous = None
    if case == "finalized-restart" and phase == "after-restart":
        previous = json.loads((directory / "finalized-restart-before-restart.json").read_text())
        equal((previous["result"], previous["case"], previous["phase"]),
              ("pass", case, "before-restart"), "finality restart baseline")
        for field in ("candidate_revision", "image_id", "database_id"):
            equal(previous[field], settings[field], "finality restart " + field)
        if previous["container"] == container["Id"]:
            raise ValueError("finality check requires an actual candidate restart")
    while time.monotonic() < deadline:
        snapshot = l1.call("eth_getBlockByNumber", "latest", False)
        commitment = registry(l1, settings["registry"], call, snapshot)
        endpoint = reference.call("eth_getBlockByHash", commitment, False)
        own = candidate.call("eth_getBlockByHash", commitment, False)
        if endpoint is None or own is None or int(endpoint["number"], 16) < max(settings["minimum_height"], expected_height):
            time.sleep(1)
            continue
        finality = None
        if case == "finalized-restart" or (case, phase) == ("behind-finality", "after-restart"):
            finality = check_finalized(reference, candidate, settings["finalized_minimum"], int(endpoint["number"], 16),
                                       previous, settings.get("finalized_expected"))
            if finality is None or (case == "behind-finality" or phase == "after-reorg") and finality["safe_hash"] != commitment:
                time.sleep(1)
                continue
        if case == "unsettled-restart":
            equal(commitment, genesis, "unsettled scenario must remain at the registered genesis")
            result = check_unsettled(reference, candidate, genesis, settings["staged_transaction"], phase)
        else:
            result = verify_prefix(reference, candidate, commitment, genesis, 8192, settings.get("profile", "rollup0"))
        if finality is not None:
            result.update(finality)
            if settings.get("finalized_expected") is not None:
                result["finalized_expected"] = settings["finalized_expected"]
        if case == "native-system":
            profile = settings.get("profile", "rollup0")
            state = settings["native_state"]
            minimum = 1 if phase == "after-deposit" else 2
            if result["verified_native_transactions"] < minimum:
                raise ValueError("native scenario did not execute the required system transactions")
            equal(state["system_nonce"], "0x0" if profile == "rollup0-native" else hex(minimum), "native scenario nonce")
            check_native_state(reference, candidate, commitment, state, EXECUTION_PROFILES[profile][0])
            result["native_state"] = state
        equal(l1.call("eth_getBlockByNumber", snapshot["number"], False)["hash"], snapshot["hash"], "canonical L1 recheck")
        for node in (reference, candidate):
            equal(node.call("eth_getBlockByNumber", hex(result["height"]), False)["hash"], commitment, "canonical settled endpoint")
            if expected_hash is not None:
                equal(node.call("eth_getBlockByNumber", hex(expected_height), False)["hash"], expected_hash,
                      "canonical scenario settlement")
        if expected_hash is not None:
            result.update(settled_hash=expected_hash, settled_height=expected_height)
        if case == "resumption-append" and phase == "after-resumption" and result["verified_native_transactions"] == 0:
            raise AssertionError("append scenario has no verified native transactions")
        result.update({"result": "pass", "case": case, "phase": phase, "image_id": settings["image_id"],
                       "candidate_revision": settings["candidate_revision"], "canonical_l1_hash": snapshot["hash"],
                       "database_id": settings["database_id"], "container": container["Id"]})
        (directory / (case + "-" + phase + ".json")).write_text(json.dumps(result, indent=2) + "\n")
        print(json.dumps(result))
        return
    raise TimeoutError("candidate did not derive the required settled prefix")



def check_unsettled(reference, candidate, genesis, transaction, phase):
    if not re.fullmatch(r"0x[a-fA-F0-9]{64}", transaction):
        raise ValueError("invalid staged transaction hash")
    left = reference.call("eth_getBlockByNumber", "0x0", True)
    right = candidate.call("eth_getBlockByNumber", "0x0", True)
    for field in (*HEADER, "transactions"):
        equal(left[field], right[field], "unsettled genesis " + field)
    for node in (reference, candidate):
        for tag in ("safe", "finalized"):
            equal(node.call("eth_getBlockByNumber", tag, False)["hash"], genesis, "unsettled " + tag)
    equal(candidate.call("eth_getBlockByNumber", "latest", False)["hash"], genesis, "candidate imported unsettled tail")
    equal(candidate.call("eth_getTransactionReceipt", transaction), None, "candidate imported unsettled receipt")
    receipt = reference.call("eth_getTransactionReceipt", transaction)
    equal(receipt is not None, phase == "before-restart", "upstream staged receipt lifecycle")
    if receipt is not None:
        equal(receipt["transactionHash"], transaction, "staged receipt identity")
    return {"height": 0, "endpoint": genesis, "verified_blocks": 1, "verified_receipts": 0,
            "verified_native_transactions": 0, "staged_transaction": transaction}


def check_finalized(reference, candidate, minimum, height, previous=None, expected=None):
    if not isinstance(minimum, int) or minimum <= 0:
        raise ValueError("finalized scenario needs a non-genesis anchor")
    safe = candidate.call("eth_getBlockByNumber", "safe", False)
    if safe is None or int(safe["number"], 16) > height:
        return None
    safe_height = int(safe["number"], 16)
    if previous is not None:
        previous_safe = previous["safe_height"]
        if safe_height < previous_safe or (safe_height == previous_safe and expected is None):
            return None
    blocks = [node.call("eth_getBlockByNumber", "finalized", False) for node in (reference, candidate)]
    if expected is not None and any(block is None or block["hash"] != expected for block in blocks):
        return None
    if previous is not None:
        if blocks[1] is None or int(blocks[1]["number"], 16) < previous["finalized_height"]:
            raise AssertionError("candidate finalized head regressed after safe advanced")
        for node in (reference, candidate):
            equal(node.call("eth_getBlockByNumber", hex(previous["finalized_height"]), False)["hash"],
                  previous["finalized_hash"], "pre-restart finalized block")
    if any(block is None or not minimum <= int(block["number"], 16) <= height for block in blocks):
        return None
    if int(blocks[1]["number"], 16) > safe_height:
        return None
    anchor = reference.call("eth_getBlockByNumber", hex(minimum), False)
    equal(candidate.call("eth_getBlockByNumber", hex(minimum), False)["hash"], anchor["hash"], "finalized anchor")
    for node, block in zip((reference, candidate), blocks):
        equal(node.call("eth_getBlockByNumber", block["number"], False)["hash"], block["hash"], "canonical finalized block")
    equal(candidate.call("eth_getBlockByNumber", safe["number"], False)["hash"], safe["hash"], "canonical safe block")
    return {"safe_height": safe_height, "safe_hash": safe["hash"],
            "finalized_height": int(blocks[1]["number"], 16), "finalized_hash": blocks[1]["hash"],
            "finalized_anchor_height": minimum, "finalized_anchor_hash": anchor["hash"]}


def check_native_state(reference, candidate, commitment, expected, system=EXECUTION_PROFILES["rollup0"][0]):
    context = {"blockHash": commitment, "requireCanonical": True}
    for node in (reference, candidate):
        equal(node.call("eth_getBalance", system, "0x0"), "0x0", "native genesis balance")
        equal(node.call("eth_getTransactionCount", system, "0x0"), "0x0", "native genesis nonce")
        equal(node.call("eth_getBalance", system, context), expected["system_balance"], "native system balance")
        equal(node.call("eth_getTransactionCount", system, context), expected["system_nonce"], "native system nonce")
        equal(node.call("eth_getBalance", expected["recipient"], context), expected["recipient_balance"], "native recipient balance")


def report(args):
    result = json.loads(args.inventory.read_text())
    for case in result["cases"]:
        if case["candidate_status"] != "planned":
            continue
        suite = Path(case["source"]).stem
        partition = os.environ.get("EEZ_SUITE")
        if partition and partition != "embedded-" + suite:
            continue
        label, phases = {**CASES, **NATIVE_CASES}[suite][observation_case(suite, case["test"])]
        if case.get("candidate_after_reorg"):
            phases += ("after-reorg",)
        observations = []
        for phase in phases:
            observation = json.loads((args.directory / (label + "-" + phase + ".json")).read_text())
            if observation["result"] != "pass" or observation["case"] != label or observation["phase"] != phase or observation["verified_blocks"] < (1 if label == "unsettled-restart" else 2):
                raise ValueError("missing actual candidate execution")
            equal(observation["candidate_revision"], os.environ["GITHUB_SHA"], "candidate test source")
            equal(observation["image_id"], os.environ["EEZ_CANDIDATE_IMAGE"], "candidate test image")
            observations.append(observation)
        if suite == "queue_reorg":
            if label == "native-source-reorg":
                bootstrap = json.loads((args.directory / "snap-bootstrap.json").read_text())
                equal((bootstrap["result"], bootstrap["scope"], bootstrap["fresh_database"]),
                      ("pass", "snap-bootstrap-and-follow", True), "fresh SNAP consumer")
                equal(bootstrap["candidate_revision"], os.environ["GITHUB_SHA"], "bootstrap source")
                equal(bootstrap["image_id"], os.environ["EEZ_CANDIDATE_IMAGE"], "bootstrap image")
                if bootstrap["post_pivot_height"] <= int(bootstrap["pivot"]["number"], 16) or bootstrap["post_pivot_transactions"] <= 0:
                    raise ValueError("bootstrap must execute native blocks after the pivot")
                before, after = bootstrap["before_restart"], bootstrap["after_restart"]
                for item, phase in ((before, "before-reorg"), (after, "after-settled-restart")):
                    equal((item["result"], item["case"], item["phase"]), ("pass", label, phase), "bootstrap observation")
                    equal(item["candidate_revision"], os.environ["GITHUB_SHA"], "bootstrap observation source")
                    equal(item["image_id"], os.environ["EEZ_CANDIDATE_IMAGE"], "bootstrap observation image")
                    if not item["unsafe_transactions"] or item["verified_native_transactions"] <= 0:
                        raise ValueError("SNAP follower must execute and verify native traffic")
                if before["database_id"] != after["database_id"] or before["database_id"] == bootstrap["server_database"]:
                    raise ValueError("SNAP consumer must restart its own fresh database")
                if before["container"] == after["container"] or min(before["verified_receipts"], after["verified_receipts"]) <= 0:
                    raise ValueError("SNAP consumer must verify real receipts across process restart")
            for observation in observations:
                phase = observation["phase"]
                peer = json.loads((args.directory / (label + "-" + phase + "-peer.json")).read_text())
                equal((peer["result"], peer["scope"], peer["full_node_bootstrap"]),
                      ("pass", "snap/1-state-serving", False), "peer serving scope")
                for field in ("candidate_revision", "image_id", "case", "phase", "container"):
                    equal(peer[field], observation[field], "peer execution " + field)
                if any(not isinstance(peer.get(field), int) or peer[field] <= 0 for field in
                       ("transactions", "accounts", "storage_slots", "code_bytes", "code_hashes", "wire_requests", "wire_response_bytes")):
                    raise ValueError("missing nonempty peer state transfer")
                equal(peer["wire_requests"], peer["wire_responses"], "peer response accounting")
                if not set(peer["transaction_types"]) & {0x45, 0x46}:
                    raise ValueError("missing native wire transactions")
                for field in ("hash", "state_root"):
                    if not re.fullmatch(r"0x[a-fA-F0-9]{64}", peer.get(field, "")):
                        raise ValueError("missing peer commitment")
                height = observation.get("unsafe_height", observation.get("height"))
                if not 0 < int(peer["pivot"], 16) <= height:
                    raise ValueError("peer pivot is outside the observed candidate chain")
                observation["peer_serving"] = peer
            for observation in observations:
                if observation["phase"] != "after-settlement":
                    if observation.get("mode") != "unsafe" or not observation.get("unsafe_transactions") or observation.get("unsafe_height", 0) <= observation.get("safe_height", 0):
                        raise ValueError("missing live candidate execution before settlement")
            if label == "unsafe-history-reorg":
                before, repaired, restarted, _ = observations
                equal(before["unsafe_transactions"], repaired["unsafe_transactions"], "same recovered unsafe transactions")
                equal(repaired["unsafe_transactions"], restarted["unsafe_transactions"], "same restarted unsafe transactions")
                equal(repaired["database_id"], restarted["database_id"], "unsafe restart retains database")
                if repaired["container"] == restarted["container"]:
                    raise ValueError("unsafe recovery requires an actual candidate restart")
        if label == "native-source-reorg":
            before, settled, restarted = observations[1:]
            equal(before["unsafe_transactions"], restarted["unsafe_transactions"], "same settled restart transactions")
            equal(settled["database_id"], restarted["database_id"], "settled restart retains database")
            if settled["container"] == restarted["container"]:
                raise ValueError("settled recovery requires an actual candidate restart")
            if not 0 < before["safe_height"] <= restarted["safe_height"] or before["finalized_height"] > restarted["finalized_height"]:
                raise ValueError("settled or finalized head regressed during native restart")
        if suite in ("contract_post", "partial_consumption"):
            for observation in observations:
                if not re.fullmatch(r"0x[a-fA-F0-9]{64}", observation.get("settled_hash", "")) or not 0 < observation.get("settled_height", 0) <= observation["height"]:
                    raise ValueError("missing exact scenario settlement evidence")
        if label in ("unsettled-restart", "finalized-restart"):
            before, restarted = observations[:2]
            if before["database_id"] != restarted["database_id"] or before["container"] == restarted["container"]:
                raise ValueError("candidate restart must retain its database and replace its container")
            if label == "unsettled-restart":
                equal(before["staged_transaction"], restarted["staged_transaction"], "same unsettled transaction")
                for observation in observations:
                    equal((observation["height"], observation["verified_blocks"], observation["verified_receipts"]),
                          (0, 1, 0), "candidate must retain only genesis")
            else:
                if not 0 < before["finalized_anchor_height"] <= before["finalized_height"] <= restarted["finalized_height"]:
                    raise ValueError("candidate finalized head regressed across restart")
                if not before["finalized_height"] <= before["safe_height"] <= restarted["safe_height"] <= restarted["height"]:
                    raise ValueError("candidate safe head regressed across restart")
                if case["test"] == "l1_only_restart_restores_finalized":
                    expected = restarted.get("finalized_expected", "")
                    if not re.fullmatch(r"0x[a-fA-F0-9]{64}", expected) or before["finalized_height"] >= restarted["finalized_height"]:
                        raise ValueError("candidate did not restore a later finalized block while L1 was frozen")
                    equal(restarted["finalized_hash"], expected, "restored L1 finalized root")
                    equal(restarted["finalized_anchor_hash"], expected, "restored L1 finalized anchor")
                    equal(restarted["finalized_anchor_height"], restarted["finalized_height"], "restored L1 finalized height")
                else:
                    if before["safe_height"] == restarted["safe_height"]:
                        raise ValueError("candidate safe head did not advance after restart")
                    equal(before["finalized_anchor_height"], restarted["finalized_anchor_height"], "same finalized anchor height")
                    equal(before["finalized_anchor_hash"], restarted["finalized_anchor_hash"], "same finalized anchor hash")
            if len(observations) == 3:
                _, _, after_reorg = observations
                equal(after_reorg["database_id"], restarted["database_id"], "reorg retains restarted database")
                equal(after_reorg["container"], restarted["container"], "reorg uses restarted process")
                equal(after_reorg["finalized_hash"], restarted["finalized_hash"], "reorg preserves the finalized root")
                equal(after_reorg["safe_hash"], after_reorg["endpoint"], "reorg safe matches L1")
        if label == "behind-finality":
            before, restarted = observations
            if before["database_id"] != restarted["database_id"] or before["container"] == restarted["container"]:
                raise ValueError("catch-up must restart the same candidate database")
            if not before["height"] < restarted["finalized_height"] <= restarted["safe_height"]:
                raise ValueError("restart did not catch up past the previously observed state")
            equal(restarted["finalized_hash"], restarted["finalized_expected"], "catch-up finalized matches L1")
            equal(restarted["safe_hash"], restarted["endpoint"], "catch-up safe matches L1")
        if label == "durability":
            before, restarted, advanced, fresh = observations
            if before["database_id"] != restarted["database_id"] or restarted["database_id"] != advanced["database_id"] or fresh["database_id"] == before["database_id"]:
                raise ValueError("restart must retain its database; fresh recovery must use a different database")
            if before["container"] == restarted["container"]:
                raise ValueError("candidate did not restart")
        if suite == "native_system":
            before, advanced, fresh = observations
            if before["database_id"] != advanced["database_id"] or fresh["database_id"] == before["database_id"]:
                raise ValueError("native recovery must use a new database after normal follower execution")
            equal(advanced["native_state"], fresh["native_state"], "native fresh recovery state")
            for index, observation in enumerate(observations):
                minimum = 1 if index == 0 else 2
                if observation["verified_native_transactions"] < minimum:
                    raise ValueError("missing native scenario execution")
                native_rollup0 = result["upstream"].get("streaming", {}).get("native_system_transactions", False)
                equal(observation["native_state"]["system_nonce"], "0x0" if native_rollup0 else hex(minimum), "native scenario nonce")
        case["candidate_status"] = "passed"
        case["observations"] = observations
    if not os.environ.get("EEZ_SUITE"):
        if not (args.directory / "contracts.json").stat().st_size:
            raise ValueError("upstream contract test results are missing")
        result["contracts"] = {"result": "pass", "command": "forge test --root contracts --json",
                               "candidate_role": None, "note": "upstream contract tests; separate from candidate execution evidence"}
    result["scope"] = "candidate follower; upstream composer and prover"
    result["coverage_complete"] = all(case["candidate_status"] == "passed" for case in result["cases"])
    (args.directory / "candidate-coverage.json").write_text(json.dumps(result, indent=2) + "\n")


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="mode", required=True)
    start = commands.add_parser("prepare")
    for field in ("upstream", "manifest", "output"):
        start.add_argument("--" + field, type=Path, required=True)
    check = commands.add_parser("verify")
    check.add_argument("settings", type=Path)
    finish = commands.add_parser("report")
    for field in ("inventory", "directory"):
        finish.add_argument("--" + field, type=Path, required=True)
    args = parser.parse_args()
    if args.mode == "prepare": prepare(args)
    elif args.mode == "verify": verify(args.settings)
    else: report(args)


if __name__ == "__main__":
    main()
